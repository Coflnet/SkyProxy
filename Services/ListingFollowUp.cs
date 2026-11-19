using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Settings of the follow up checks, read from the FOLLOW_UP config section
/// </summary>
public class FollowUpOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 19;
    public int ActiveWindowSeconds { get; set; } = 60;
    /// <summary>
    /// Longest life of a chain, measured from the chain's start. A watched hint that arrives late in a chain
    /// therefore gets a shortened watch; the next watched hint after the chain ended starts a full one.
    /// </summary>
    public int MaxWatchSeconds { get; set; } = 1800;
    public int MaxPlayers { get; set; } = 200;
    public string HintSource { get; set; } = "listing";
    /// <summary>
    /// Seconds a player stays watched after a check with the given hint source, regardless of new listings
    /// </summary>
    public Dictionary<string, int> WatchSeconds { get; set; } = DefaultWatch();

    private static Dictionary<string, int> DefaultWatch() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["lateFlip"] = 900,
        ["quickSale"] = 900,
    };

    /// <summary>
    /// Reads the section, invalid values fall back to the defaults (one warning in total)
    /// </summary>
    public static FollowUpOptions Load(IConfiguration config, ILogger logger)
    {
        var section = config.GetSection("FOLLOW_UP");
        var options = new FollowUpOptions();
        var invalid = new List<string>();
        options.Enabled = ReadBool(section, "ENABLED", options.Enabled, invalid);
        options.IntervalSeconds = ReadPositive(section, "INTERVAL_SECONDS", options.IntervalSeconds, invalid);
        options.ActiveWindowSeconds = ReadPositive(section, "ACTIVE_WINDOW_SECONDS", options.ActiveWindowSeconds, invalid);
        options.MaxWatchSeconds = ReadPositive(section, "MAX_WATCH_SECONDS", options.MaxWatchSeconds, invalid);
        CheckWatchCap(options, invalid);
        ReadWatchSeconds(section, options.WatchSeconds, invalid);
        options.MaxPlayers = ReadPositive(section, "MAX_PLAYERS", options.MaxPlayers, invalid);
        var source = section["HINT_SOURCE"];
        if (!string.IsNullOrWhiteSpace(source))
            options.HintSource = source;
        if (invalid.Count > 0)
            logger.LogWarning("invalid FOLLOW_UP settings {settings}, using defaults for them", string.Join(", ", invalid));
        return options;
    }

    /// <summary>
    /// A cap below one interval would end every chain before its first follow up
    /// </summary>
    private static void CheckWatchCap(FollowUpOptions options, List<string> invalid)
    {
        if (options.MaxWatchSeconds >= options.IntervalSeconds)
            return;
        invalid.Add("MAX_WATCH_SECONDS");
        options.MaxWatchSeconds = new FollowUpOptions().MaxWatchSeconds;
    }

    /// <summary>
    /// Overrides or adds entries of the default map, 0 removes a source, anything else invalid is ignored
    /// </summary>
    private static void ReadWatchSeconds(IConfigurationSection section, Dictionary<string, int> map, List<string> invalid)
    {
        var watch = section.GetSection("WATCH_SECONDS");
        if (!string.IsNullOrWhiteSpace(watch.Value))
            invalid.Add("WATCH_SECONDS");
        foreach (var entry in watch.GetChildren())
        {
            if (!int.TryParse(entry.Value, out var seconds) || seconds < 0)
                invalid.Add("WATCH_SECONDS:" + entry.Key);
            else if (seconds == 0)
                map.Remove(entry.Key);
            else
                map[entry.Key] = seconds;
        }
    }

    private static int ReadPositive(IConfigurationSection section, string key, int fallback, List<string> invalid)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (int.TryParse(raw, out var value) && value > 0)
            return value;
        invalid.Add(key);
        return fallback;
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool fallback, List<string> invalid)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (bool.TryParse(raw, out var value))
            return value;
        invalid.Add(key);
        return fallback;
    }
}

/// <summary>
/// The steps a follow up chain performs for its player
/// </summary>
/// <param name="Check">loads the auctions of the player (no cancel detection)</param>
/// <param name="Produce">forwards auctions that were not seen in the previous result</param>
/// <param name="OnError">called once when a check failed, the chain ends afterwards</param>
public record FollowUpHandlers(
    Func<string, string, Task<IReadOnlyCollection<SaveAuction>>> Check,
    Action<IReadOnlyCollection<SaveAuction>, string> Produce,
    Func<Exception, Task> OnError);

/// <summary>
/// Checks a player again while new auctions keep showing up. At most one chain runs per player.
/// </summary>
public class ListingFollowUp
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(5);
    // kind is "watched" for chains inside a watch period and "ordinary" otherwise
    internal static readonly Prometheus.Counter sentCount = Prometheus.Metrics.CreateCounter("sky_proxy_follow_up_sent", "How many follow up player checks were sent", "kind");
    internal static readonly Prometheus.Counter skippedCount = Prometheus.Metrics.CreateCounter("sky_proxy_follow_up_skipped", "How many follow up checks were skipped because of the request budget", "kind");
    internal static readonly Prometheus.Counter foundCount = Prometheus.Metrics.CreateCounter("sky_proxy_follow_up_new_auctions", "How many auctions were first seen by a follow up check", "kind");
    internal static readonly Prometheus.Gauge runningChains = Prometheus.Metrics.CreateGauge("sky_proxy_follow_up_chains", "How many follow up chains are running");
    internal static readonly Prometheus.Gauge watchedChains = Prometheus.Metrics.CreateGauge("sky_proxy_follow_up_chains_watched", "How many follow up chains are inside a watch period");
    internal static readonly Prometheus.Counter rejectedCount = Prometheus.Metrics.CreateCounter("sky_proxy_follow_up_rejected", "How many follow up chains were not started because the maximum number of players is reached");

    private readonly FollowUpOptions options;
    private readonly RequestBudget budget;
    private readonly TimeProvider time;
    private readonly ILogger<ListingFollowUp> logger;
    private readonly RequestLimitOptions limits;
    private readonly Dictionary<string, Chain> chains = new();
    private readonly object sync = new();

    public ListingFollowUp(FollowUpOptions options, RequestBudget budget, TimeProvider time, ILogger<ListingFollowUp> logger, RequestLimitOptions limits = null)
    {
        this.limits = limits ?? new RequestLimitOptions();
        this.options = options;
        this.budget = budget;
        this.time = time;
        this.logger = logger;
    }

    public int ActiveChains { get { lock (sync) return chains.Count; } }

    private class Chain
    {
        public IReadOnlyCollection<SaveAuction> Result;
        /// <summary>send time of the newest check, hand overs older than this are ignored</summary>
        public DateTime Reference;
        /// <summary>when the next follow up is due, moves on by itself when a slot is skipped</summary>
        public DateTime NextSlot;
        public FollowUpHandlers Handlers;
        public int Version;
        public HashSet<string> Produced = new();
        public DateTime Start;
        /// <summary>the chain stays alive until then regardless of listings</summary>
        public DateTime WatchUntil;
    }

    private record Snapshot(IReadOnlyCollection<SaveAuction> Result, DateTime NextSlot, FollowUpHandlers Handlers, int Version, bool Priority);

    private static string Kind(bool priority) => priority ? "watched" : "ordinary";

    /// <summary>
    /// Whether any auction started recently enough to expect more listings
    /// </summary>
    public bool IsListing(IEnumerable<SaveAuction> auctions, DateTime now)
    {
        var oldest = now - TimeSpan.FromSeconds(options.ActiveWindowSeconds);
        var newest = now + ClockSkew;
        return auctions.Any(a => a.Start >= oldest && a.Start <= newest);
    }

    /// <summary>
    /// Reports the result of a check that was sent at <paramref name="checkSentAt"/>.
    /// Starts a chain for the player when the result shows listings (or the hint source has a watch period) and none runs yet,
    /// otherwise hands the newer result to the running chain.
    /// </summary>
    /// <param name="hintSource">source of the check, sources with a watch period keep the chain alive without listings</param>
    /// <returns>the chain task (completes when the chain ended, never faults), completed if nothing runs</returns>
    public Task Observe(string playerId, IReadOnlyCollection<SaveAuction> result, DateTime checkSentAt, string hintSource, FollowUpHandlers handlers, CancellationToken stop)
    {
        if (!options.Enabled)
            return Task.CompletedTask;
        lock (sync)
        {
            if (chains.TryGetValue(playerId, out var running))
                return HandOver(running, result, checkSentAt, hintSource, handlers);
            if (!IsListing(result, checkSentAt) && WatchFor(hintSource) == TimeSpan.Zero)
                return Task.CompletedTask;
            if (chains.Count >= options.MaxPlayers)
            {
                rejectedCount.Inc();
                return Task.CompletedTask;
            }
            var chain = NewChain(result, checkSentAt, hintSource, handlers);
            chains[playerId] = chain;
            UpdateGauges();
            return Task.Run(() => RunChain(playerId, chain, stop));
        }
    }

    private Chain NewChain(IReadOnlyCollection<SaveAuction> result, DateTime checkSentAt, string hintSource, FollowUpHandlers handlers) => new()
    {
        Result = result,
        Reference = checkSentAt,
        NextSlot = checkSentAt + Interval,
        Handlers = handlers,
        Produced = result.Select(a => a.Uuid).ToHashSet(),
        Start = checkSentAt,
        WatchUntil = checkSentAt + WatchFor(hintSource)
    };

    private TimeSpan WatchFor(string hintSource)
        => hintSource != null && options.WatchSeconds.TryGetValue(hintSource, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;

    private TimeSpan Interval => TimeSpan.FromSeconds(options.IntervalSeconds);

    private Task HandOver(Chain chain, IReadOnlyCollection<SaveAuction> result, DateTime checkSentAt, string hintSource, FollowUpHandlers handlers)
    {
        // the hint path produced everything of this result already
        chain.Produced.UnionWith(result.Select(a => a.Uuid));
        var watchEnd = checkSentAt + WatchFor(hintSource);
        if (watchEnd > chain.WatchUntil)
            chain.WatchUntil = watchEnd;
        if (checkSentAt < chain.Reference)
            return Task.CompletedTask;
        chain.Result = result;
        chain.Reference = checkSentAt;
        chain.NextSlot = checkSentAt + Interval;
        chain.Handlers = handlers;
        chain.Version++;
        UpdateGauges();
        return Task.CompletedTask;
    }

    private async Task RunChain(string playerId, Chain chain, CancellationToken stop)
    {
        try
        {
            await Loop(playerId, chain, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "follow up failed for {player}", playerId);
        }
        finally
        {
            Remove(playerId, chain);
        }
    }

    private async Task Loop(string playerId, Chain chain, CancellationToken stop)
    {
        while (true)
        {
            var snap = SnapshotOrEnd(playerId, chain);
            if (snap == null)
                return;
            await WaitUntil(snap.NextSlot, stop);
            if (IsMoved(chain, snap))
                continue;
            var taken = await TryTakeBudget(snap.Priority, stop);
            // a newer check may have arrived while waiting for budget, the slot is then not used
            if (taken && IsMoved(chain, snap))
                continue;
            if (!taken)
                SkipSlot(chain, snap);
            else if (!await SendCheck(playerId, chain, snap))
                return;
        }
    }

    /// <summary>
    /// Takes the state to work with, or ends the chain (removing it atomically with the decision)
    /// </summary>
    private Snapshot SnapshotOrEnd(string playerId, Chain chain)
    {
        lock (sync)
        {
            // the indication is judged at the time of the previous slot
            var basis = chain.NextSlot - Interval;
            var watched = basis < chain.WatchUntil;
            var withinCap = chain.NextSlot <= chain.Start + TimeSpan.FromSeconds(options.MaxWatchSeconds);
            if (withinCap && (watched || IsListing(chain.Result, basis)))
            {
                UpdateGauges();
                return new Snapshot(chain.Result, chain.NextSlot, chain.Handlers, chain.Version, watched);
            }
            chains.Remove(playerId);
            UpdateGauges();
            return null;
        }
    }

    private void UpdateGauges()
    {
        var now = Now();
        runningChains.Set(chains.Count);
        watchedChains.Set(chains.Values.Count(c => c.WatchUntil > now));
    }

    private void Remove(string playerId, Chain chain)
    {
        lock (sync)
        {
            if (chains.TryGetValue(playerId, out var current) && current == chain)
                chains.Remove(playerId);
            UpdateGauges();
        }
    }

    private bool IsMoved(Chain chain, Snapshot snap)
    {
        lock (sync)
            return chain.Version != snap.Version;
    }

    private void SkipSlot(Chain chain, Snapshot snap)
    {
        skippedCount.WithLabels(Kind(snap.Priority)).Inc();
        lock (sync)
        {
            if (chain.Version == snap.Version)
                chain.NextSlot = snap.NextSlot + Interval;
        }
    }

    /// <returns>false when the chain has to end</returns>
    private async Task<bool> SendCheck(string playerId, Chain chain, Snapshot snap)
    {
        var sentAt = Now();
        try
        {
            var result = await snap.Handlers.Check(playerId, options.HintSource);
            sentCount.WithLabels(Kind(snap.Priority)).Inc();
            var fresh = TakeNewAuctions(chain, result);
            foundCount.WithLabels(Kind(snap.Priority)).Inc(fresh.Count);
            snap.Handlers.Produce(fresh, options.HintSource);
            Update(chain, result, sentAt);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // leave the registry first so a hint arriving during the handler starts a new chain
            Remove(playerId, chain);
            await ReportFailure(snap.Handlers, playerId, e);
            return false;
        }
    }

    private async Task ReportFailure(FollowUpHandlers handlers, string playerId, Exception e)
    {
        logger.LogWarning(e, "follow up check failed for {player}", playerId);
        try
        {
            await handlers.OnError(e);
        }
        catch (Exception handlerError)
        {
            logger.LogWarning(handlerError, "handling the follow up failure of {player} failed", playerId);
        }
    }

    /// <summary>
    /// Auctions this chain has not produced yet, they are remembered as produced
    /// </summary>
    private List<SaveAuction> TakeNewAuctions(Chain chain, IReadOnlyCollection<SaveAuction> result)
    {
        lock (sync)
            return result.Where(a => chain.Produced.Add(a.Uuid)).ToList();
    }

    private void Update(Chain chain, IReadOnlyCollection<SaveAuction> result, DateTime sentAt)
    {
        lock (sync)
        {
            // a hint check that was sent later wins
            if (sentAt < chain.Reference)
                return;
            chain.Result = result;
            chain.Reference = sentAt;
            chain.NextSlot = sentAt + Interval;
        }
    }

    /// <summary>
    /// Waits for a slot in the shared request budget, watched chains rank above ordinary ones
    /// </summary>
    private Task<bool> TryTakeBudget(bool priority, CancellationToken stop)
        => budget.Acquire(priority ? RequestClass.WatchedFollowUp : RequestClass.OrdinaryFollowUp, limits.FollowUpMaxWait, stop);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private async Task WaitUntil(DateTime target, CancellationToken stop)
    {
        var delay = target - Now();
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, time, stop);
        stop.ThrowIfCancellationRequested();
    }
}
