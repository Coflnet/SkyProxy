using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Time provider that only moves when told to and fires timers on advance
/// </summary>
public class ManualTimeProvider : TimeProvider
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private TimeSpan wallOffset;

    /// <summary>nanosecond timestamps</summary>
    public override long TimestampFrequency => 1_000_000_000;

    private readonly object sync = new();
    private readonly List<ManualTimer> timers = new();
    private DateTimeOffset now = Epoch;

    /// <summary>every due time a timer was armed with, in order</summary>
    public List<TimeSpan> ArmedDueTimes { get; } = new();

    /// <summary>the wall clock, can be moved independently of the monotonic time</summary>
    public override DateTimeOffset GetUtcNow() { lock (sync) return now + wallOffset; }

    /// <summary>monotonic, unaffected by <see cref="JumpWallClock"/></summary>
    public override long GetTimestamp() { lock (sync) return (now - Epoch).Ticks * 100; }

    private DateTimeOffset Monotonic { get { lock (sync) return now; } }

    /// <summary>
    /// Moves only the wall clock, like a system clock adjustment
    /// </summary>
    public void JumpWallClock(TimeSpan by) { lock (sync) wallOffset += by; }

    public DateTime UtcNow => GetUtcNow().UtcDateTime;

    public int PendingTimers { get { lock (sync) return timers.Count(t => t.Due != null); } }

    public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (sync) timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var target = Monotonic + by;
        while (true)
        {
            ManualTimer next;
            lock (sync)
            {
                next = timers.Where(t => t.Due != null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                now = next == null ? target : (next.Due > now ? next.Due.Value : now);
            }
            if (next == null)
                return;
            next.Fire();
        }
    }

    /// <summary>
    /// Waits (in real time, briefly) until a timer is pending, fails the test otherwise
    /// </summary>
    public async Task WaitForTimer()
    {
        await WaitFor(() => PendingTimers > 0);
    }

    /// <summary>
    /// Waits (in real time, briefly) until the condition holds, fails the test otherwise
    /// </summary>
    public static async Task WaitFor(Func<bool> condition)
    {
        var guard = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > guard)
                throw new TimeoutException("condition not reached");
            await Task.Yield();
        }
    }

    /// <summary>
    /// Jumps from timer to timer until the condition holds, fails the test when it never does
    /// </summary>
    public async Task RunUntil(Func<bool> condition)
    {
        var guard = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > guard)
                throw new TimeoutException("condition not reached");
            DateTimeOffset? due;
            lock (sync) due = timers.Where(t => t.Due != null).Select(t => t.Due).OrderBy(d => d).FirstOrDefault();
            if (due == null)
                await Task.Yield();
            else
                Advance(due.Value - Monotonic);
        }
    }

    /// <summary>
    /// Runs the task to completion by always jumping to the next timer, no real waiting.
    /// Fails when the task does not finish.
    /// </summary>
    public async Task RunToEnd(Task task)
    {
        var guard = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > guard)
                throw new TimeoutException("task did not finish");
            DateTimeOffset? due;
            lock (sync) due = timers.Where(t => t.Due != null).Select(t => t.Due).OrderBy(d => d).FirstOrDefault();
            if (due == null)
                await Task.Yield();
            else
                Advance(due.Value - Monotonic);
        }
        await task;
    }

    private class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider owner;
        private readonly TimerCallback callback;
        private readonly object state;
        public DateTimeOffset? Due { get; private set; }

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object state)
        {
            this.owner = owner;
            this.callback = callback;
            this.state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.sync)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                if (dueTime != Timeout.InfiniteTimeSpan)
                    owner.ArmedDueTimes.Add(dueTime);
            }
            return true;
        }

        public void Fire()
        {
            lock (owner.sync) Due = null;
            callback(state);
        }

        public void Dispose() { lock (owner.sync) Due = null; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
