using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// The single gate for requests sent with the api key: at most <c>limit</c> requests start in any
/// sliding one second window (half open, a request exactly one second old no longer counts), all classes together.
/// The window is measured with the monotonic clock of the <see cref="TimeProvider"/> (timestamps), so system clock
/// changes have no effect.
/// <para>
/// Classes are served by priority, then in arrival order. A caller never takes a slot while a waiter of the same or a
/// higher class is queued. Every class below <see cref="RequestClass.Hint"/> only takes a slot while fewer than
/// limit minus reserve requests were used in the last second, so hint checks always find that many slots free.
/// A waiter that is capped by the reserve never blocks a higher class, because higher classes rank first.
/// </para>
/// <para>
/// Wake-up strategy: no polling. While anything waits, one timer is armed for the earlier of the moment the head
/// waiter can be served (when enough of the oldest requests leave the window) and the nearest waiter deadline.
/// It is re-armed after every state change and disarmed when nobody waits.
/// </para>
/// </summary>
public class RequestBudget
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);
    private static readonly Prometheus.Counter requestCount = Prometheus.Metrics.CreateCounter("sky_proxy_request_limit_requests", "Requests by outcome of waiting for a slot", "class", "outcome");
    private static readonly Prometheus.Histogram waitSeconds = Prometheus.Metrics.CreateHistogram("sky_proxy_request_limit_wait_seconds", "Time spent waiting for a slot", new Prometheus.HistogramConfiguration
    {
        LabelNames = new[] { "class", "outcome" },
        Buckets = new[] { 0.001, 0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10 }
    });

    private readonly List<long> sent = new();
    private readonly List<Waiter> waiters = new();
    private readonly object sync = new();
    private readonly TimeProvider time;
    private readonly int limit;
    private readonly int reserve;
    private ITimer timer;
    private long nextSequence;

    private class Waiter
    {
        public RequestClass Class;
        public long Sequence;
        public long Since;
        public TimeSpan MaxWait;
        public TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <exception cref="ArgumentOutOfRangeException">for a limit below 1 or a reserve that is negative or not below the limit</exception>
    public RequestBudget(TimeProvider time, int limitPerSecond, int reservedForHints = 0)
    {
        if (limitPerSecond < 1)
            throw new ArgumentOutOfRangeException(nameof(limitPerSecond), limitPerSecond, "the limit must be at least 1");
        if (reservedForHints < 0 || reservedForHints >= limitPerSecond)
            throw new ArgumentOutOfRangeException(nameof(reservedForHints), reservedForHints, "the reserve must be at least 0 and below the limit");
        this.time = time;
        limit = limitPerSecond;
        reserve = reservedForHints;
    }

    /// <summary>
    /// Takes a slot when one is free right now and no waiter of the same or a higher class is queued
    /// </summary>
    public virtual bool TryTake(RequestClass cls)
    {
        var taken = TryTakeNow(cls);
        Count(cls, taken ? "granted" : "refused", TimeSpan.Zero);
        return taken;
    }

    /// <summary>
    /// Waits up to <paramref name="maxWait"/> for a slot
    /// </summary>
    /// <returns>true when a slot was taken and the request has to be sent now, false when none became free in time</returns>
    /// <exception cref="OperationCanceledException">when <paramref name="stop"/> is cancelled while waiting</exception>
    public virtual async Task<bool> Acquire(RequestClass cls, TimeSpan maxWait, CancellationToken stop)
    {
        if (stop.IsCancellationRequested)
        {
            Count(cls, "cancelled", TimeSpan.Zero);
            stop.ThrowIfCancellationRequested();
        }
        var waiter = TakeOrEnqueue(cls, maxWait, out var immediate);
        if (waiter == null)
        {
            Count(cls, immediate ? "granted" : "refused", TimeSpan.Zero);
            return immediate;
        }
        return await WaitFor(waiter, stop).ConfigureAwait(false);
    }

    private async Task<bool> WaitFor(Waiter waiter, CancellationToken stop)
    {
        using var registration = stop.Register(() => Cancel(waiter));
        try
        {
            var granted = await waiter.Done.Task.ConfigureAwait(false);
            Count(waiter.Class, granted ? "granted" : "refused", time.GetElapsedTime(waiter.Since));
            return granted;
        }
        catch (OperationCanceledException)
        {
            Count(waiter.Class, "cancelled", time.GetElapsedTime(waiter.Since));
            throw;
        }
    }

    /// <summary>
    /// Test hook: number of queued waiters
    /// </summary>
    internal int WaitingCount { get { lock (sync) return waiters.Count; } }

    private bool TryTakeNow(RequestClass cls)
    {
        lock (sync)
        {
            var now = time.GetTimestamp();
            Prune(now);
            if (!CanTake(cls))
                return false;
            Take(cls, now);
            return true;
        }
    }

    private bool CanTake(RequestClass cls)
        => !waiters.Any(w => w.Class <= cls) && HasRoom(cls);

    private bool HasRoom(RequestClass cls)
        => sent.Count < Allowed(cls);

    /// <summary>
    /// Requests that may be used in the window before this class is capped
    /// </summary>
    private int Allowed(RequestClass cls)
        => cls > RequestClass.Hint ? limit - reserve : limit;

    private Waiter TakeOrEnqueue(RequestClass cls, TimeSpan maxWait, out bool immediate)
    {
        lock (sync)
        {
            var now = time.GetTimestamp();
            Prune(now);
            immediate = CanTake(cls);
            if (immediate)
                Take(cls, now);
            if (immediate || maxWait <= TimeSpan.Zero)
                return null;
            var waiter = new Waiter { Class = cls, Sequence = nextSequence++, Since = now, MaxWait = maxWait };
            waiters.Add(waiter);
            Rearm(now);
            return waiter;
        }
    }

    private void Cancel(Waiter waiter)
    {
        lock (sync)
        {
            waiters.Remove(waiter);
            Rearm(time.GetTimestamp());
        }
        waiter.Done.TrySetCanceled();
    }

    private void OnTimer()
    {
        lock (sync)
        {
            var now = time.GetTimestamp();
            Prune(now);
            Serve(now);
            Expire(now);
            Rearm(now);
        }
    }

    /// <summary>
    /// Test hook, called under the lock for every granted slot with the monotonic timestamp
    /// </summary>
    internal Action<RequestClass, long> Granted;

    private void Take(RequestClass cls, long now)
    {
        sent.Add(now);
        Granted?.Invoke(cls, now);
    }

    private Waiter Head() => waiters.OrderBy(w => w.Class).ThenBy(w => w.Sequence).First();

    /// <summary>
    /// Serves waiters from the head. Stops at the first one that cannot be served: it ranks highest, so every
    /// other waiter has the same or a lower class and is capped at least as much.
    /// </summary>
    private void Serve(long now)
    {
        while (waiters.Count > 0)
        {
            var head = Head();
            if (!HasRoom(head.Class))
                return;
            waiters.Remove(head);
            Take(head.Class, now);
            head.Done.TrySetResult(true);
        }
    }

    private void Expire(long now)
    {
        foreach (var late in waiters.Where(w => time.GetElapsedTime(w.Since, now) >= w.MaxWait).ToList())
        {
            waiters.Remove(late);
            late.Done.TrySetResult(false);
        }
    }

    private void Prune(long now)
    {
        var expired = sent.TakeWhile(t => time.GetElapsedTime(t, now) >= Window).Count();
        if (expired > 0)
            sent.RemoveRange(0, expired);
    }

    /// <summary>
    /// Arms the single timer for the next moment something can change, disarms it when nobody waits
    /// </summary>
    private void Rearm(long now)
    {
        if (waiters.Count == 0)
        {
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var due = waiters.Min(w => w.MaxWait - time.GetElapsedTime(w.Since, now));
        var capacity = CapacityIn(Head().Class, now);
        if (capacity != null && capacity < due)
            due = capacity.Value;
        EnsureTimer();
        timer.Change(RoundUpToMillisecond(due), Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Timers work in whole milliseconds and truncate, a shorter due time would fire again at once until it has passed
    /// </summary>
    private static TimeSpan RoundUpToMillisecond(TimeSpan due)
        => TimeSpan.FromMilliseconds(Math.Ceiling(Math.Max(0, due.TotalMilliseconds)));

    /// <summary>
    /// The timer must not capture the execution context of whoever happened to wait first
    /// </summary>
    private void EnsureTimer()
    {
        if (timer != null)
            return;
        using (ExecutionContext.SuppressFlow())
            timer = time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// How long until enough of the oldest requests have left the window for the class to get a slot, null if it never can
    /// </summary>
    private TimeSpan? CapacityIn(RequestClass cls, long now)
    {
        var allowed = Allowed(cls);
        if (allowed <= 0)
            return null;
        var mustLeave = sent.Count - allowed + 1;
        return mustLeave <= 0 ? TimeSpan.Zero : Window - time.GetElapsedTime(sent[mustLeave - 1], now);
    }

    private static void Count(RequestClass cls, string outcome, TimeSpan waited)
    {
        var name = cls.ToString();
        requestCount.WithLabels(name, outcome).Inc();
        waitSeconds.WithLabels(name, outcome).Observe(waited.TotalSeconds);
    }
}
