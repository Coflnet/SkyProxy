using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Limit for all requests sent with the api key, read from the REQUEST_LIMIT config section
/// </summary>
public class RequestLimitOptions
{
    public int RequestsPerSecond { get; set; } = 3;
    public int HintMaxWaitMs { get; set; } = 3000;
    public int OtherMaxWaitMs { get; set; } = 4000;
    public int FollowUpMaxWaitMs { get; set; } = 2000;
    /// <summary>0 (default): a recheck only takes a slot that is free right now</summary>
    public int RecheckMaxWaitMs { get; set; } = 0;
    /// <summary>slots per second only the hint classes may use, everything below keeps this many free</summary>
    public int ReservedForHints { get; set; } = 1;

    public TimeSpan HintMaxWait => TimeSpan.FromMilliseconds(HintMaxWaitMs);
    public TimeSpan OtherMaxWait => TimeSpan.FromMilliseconds(OtherMaxWaitMs);
    public TimeSpan RecheckMaxWait => TimeSpan.FromMilliseconds(RecheckMaxWaitMs);
    public TimeSpan FollowUpMaxWait => TimeSpan.FromMilliseconds(FollowUpMaxWaitMs);

    /// <summary>
    /// Reads the section, invalid values fall back to the defaults (one warning in total)
    /// </summary>
    public static RequestLimitOptions Load(IConfiguration config, ILogger logger)
    {
        var section = config.GetSection("REQUEST_LIMIT");
        var options = new RequestLimitOptions();
        var invalid = new List<string>();
        options.RequestsPerSecond = ReadPositive(section, "REQUESTS_PER_SECOND", options.RequestsPerSecond, invalid);
        options.HintMaxWaitMs = ReadPositive(section, "HINT_MAX_WAIT_MS", options.HintMaxWaitMs, invalid);
        options.OtherMaxWaitMs = ReadPositive(section, "OTHER_MAX_WAIT_MS", options.OtherMaxWaitMs, invalid);
        options.FollowUpMaxWaitMs = ReadPositive(section, "FOLLOW_UP_MAX_WAIT_MS", options.FollowUpMaxWaitMs, invalid);
        options.RecheckMaxWaitMs = ReadNonNegative(section, "RECHECK_MAX_WAIT_MS", options.RecheckMaxWaitMs, invalid);
        options.ReservedForHints = ReadReserve(section, options.RequestsPerSecond, invalid);
        if (invalid.Count > 0)
            logger.LogWarning("invalid REQUEST_LIMIT settings {settings}, using defaults for them", string.Join(", ", invalid));
        return options;
    }

    private static int ReadReserve(IConfigurationSection section, int limit, List<string> invalid)
    {
        var fallback = Math.Min(1, limit - 1);
        var raw = section["RESERVED_FOR_HINTS"];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (int.TryParse(raw, out var value) && value >= 0 && value < limit)
            return value;
        invalid.Add("RESERVED_FOR_HINTS");
        return fallback;
    }

    private static int ReadNonNegative(IConfigurationSection section, string key, int fallback, List<string> invalid)
    {
        var raw = section[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (int.TryParse(raw, out var value) && value >= 0)
            return value;
        invalid.Add(key);
        return fallback;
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
}
