using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Coflnet.Sky.Proxy.Services;

public class RequestBudgetTests
{
    private const long OneSecond = 1_000_000_000;
    private ManualTimeProvider time;

    [SetUp]
    public void Setup() => time = new ManualTimeProvider();

    private RequestBudget Build(int limit = 3, int reserve = 0, List<(RequestClass cls, long at)> log = null)
    {
        var budget = new RequestBudget(time, limit, reserve);
        if (log != null)
            budget.Granted = (cls, at) => { lock (log) log.Add((cls, at)); };
        return budget;
    }

    [Test]
    public void LimitsRequestsPerSecond()
    {
        var budget = Build();
        Assert.That(Enumerable.Range(0, 5).Select(_ => budget.TryTake(RequestClass.Hint)), Is.EqualTo(new[] { true, true, true, false, false }));
    }

    [Test]
    public void WindowSlides()
    {
        var budget = Build(2);
        Assert.That(budget.TryTake(RequestClass.Hint));
        time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.That(budget.TryTake(RequestClass.Hint));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False);
        time.Advance(TimeSpan.FromMilliseconds(399));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False, "the first request is 0.999 s old");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True, "the first request left the window");
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False);
    }

    [Test]
    public void LowerClassesProceedWhenNobodyHigherWaits()
    {
        var budget = Build();
        Assert.That(budget.TryTake(RequestClass.OrdinaryFollowUp));
        Assert.That(budget.TryTake(RequestClass.Other));
        Assert.That(budget.TryTake(RequestClass.PriorityHint));
    }

    [Test]
    public void LowerClassesLeaveTheReservedSlotsFreeForHints()
    {
        var budget = Build(3, 1);
        Assert.That(budget.TryTake(RequestClass.OrdinaryFollowUp), Is.True);
        Assert.That(budget.TryTake(RequestClass.WatchedFollowUp), Is.True);
        Assert.That(budget.TryTake(RequestClass.Other), Is.False, "the last slot is reserved for hints");
        Assert.That(budget.TryTake(RequestClass.OrdinaryFollowUp), Is.False);
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True);
        Assert.That(budget.TryTake(RequestClass.PriorityHint), Is.False, "the limit holds for hints too");
    }

    [Test]
    public void HintClassesCanUseTheFullLimit()
    {
        var budget = Build(3, 2);
        Assert.That(budget.TryTake(RequestClass.Other), Is.True);
        Assert.That(budget.TryTake(RequestClass.Other), Is.False);
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True);
        Assert.That(budget.TryTake(RequestClass.PriorityHint), Is.True);
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False);
    }

    [Test]
    public async Task CappedWaiterDoesNotBlockAHintThatArrivesLater()
    {
        var budget = Build(3, 1);
        budget.TryTake(RequestClass.Hint);
        budget.TryTake(RequestClass.Hint);
        var other = budget.Acquire(RequestClass.Other, TimeSpan.FromSeconds(10), default);
        await time.WaitForTimer();
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True, "the reserved slot belongs to hints");
        Assert.That(other.IsCompleted, Is.False);
        var viaAcquire = budget.Acquire(RequestClass.PriorityHint, TimeSpan.Zero, default);
        Assert.That(await viaAcquire, Is.False, "the limit itself is full");
        await time.RunToEnd(other);
        Assert.That(await other, Is.True);
    }

    [Test]
    public async Task WaitingHintIsNeverCappedByTheReserve()
    {
        var budget = Build(3, 2);
        budget.TryTake(RequestClass.Hint);
        budget.TryTake(RequestClass.Hint);
        budget.TryTake(RequestClass.Hint);
        var hint = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        var other = budget.Acquire(RequestClass.Other, TimeSpan.FromSeconds(10), default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await hint.WaitAsync(TimeSpan.FromSeconds(5)), Is.True, "all three slots left the window, the hint takes one at once");
        await time.RunToEnd(other);
    }

    [Test]
    public async Task OtherRanksAboveBothFollowUpClasses()
    {
        var log = new List<(RequestClass, long)>();
        var budget = Build(1, 0, log);
        budget.TryTake(RequestClass.Hint);
        var tasks = new[]
        {
            budget.Acquire(RequestClass.OrdinaryFollowUp, TimeSpan.FromSeconds(30), default),
            budget.Acquire(RequestClass.WatchedFollowUp, TimeSpan.FromSeconds(30), default),
            budget.Acquire(RequestClass.Other, TimeSpan.FromSeconds(30), default),
        };
        await time.RunToEnd(Task.WhenAll(tasks));
        Assert.That(log.Skip(1).Select(l => l.Item1), Is.EqualTo(new[] { RequestClass.Other, RequestClass.WatchedFollowUp, RequestClass.OrdinaryFollowUp }));
    }

    [Test]
    public void ClassOrderIsHintsThenOtherThenFollowUps()
    {
        Assert.That(new[] { RequestClass.OrdinaryFollowUp, RequestClass.Other, RequestClass.PriorityHint, RequestClass.Recheck, RequestClass.WatchedFollowUp, RequestClass.Hint }.OrderBy(c => c),
            Is.EqualTo(new[] { RequestClass.PriorityHint, RequestClass.Hint, RequestClass.Recheck, RequestClass.Other, RequestClass.WatchedFollowUp, RequestClass.OrdinaryFollowUp }));
    }

    [Test]
    public void ReserveOfZeroLetsOrdinaryFollowUpsUseEverySlot()
    {
        var budget = Build(3, 0);
        Assert.That(Enumerable.Range(0, 3).All(_ => budget.TryTake(RequestClass.OrdinaryFollowUp)));
        Assert.That(budget.TryTake(RequestClass.OrdinaryFollowUp), Is.False);
    }

    [Test]
    public async Task ReservedSlotIsOnlyGivenToOrdinaryWaitersWhenEnoughRequestsLeftTheWindow()
    {
        var budget = Build(3, 1);
        budget.TryTake(RequestClass.Hint);
        time.Advance(TimeSpan.FromMilliseconds(100));
        budget.TryTake(RequestClass.Hint);
        var ordinary = budget.Acquire(RequestClass.OrdinaryFollowUp, TimeSpan.FromSeconds(5), default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromMilliseconds(899));
        Assert.That(ordinary.IsCompleted, Is.False, "two requests are still inside the window");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await ordinary.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public async Task WaitingHigherClassIsServedBeforeALowerOneThatArrivedEarlier()
    {
        var log = new List<(RequestClass, long)>();
        var budget = Build(1, 0, log);
        budget.TryTake(RequestClass.Hint);
        var other = budget.Acquire(RequestClass.Other, TimeSpan.FromSeconds(10), default);
        var priority = budget.Acquire(RequestClass.PriorityHint, TimeSpan.FromSeconds(10), default);
        await time.RunToEnd(Task.WhenAll(other, priority));
        Assert.That(log.Select(l => l.Item1), Is.EqualTo(new[] { RequestClass.Hint, RequestClass.PriorityHint, RequestClass.Other }));
    }

    [Test]
    public async Task SameClassIsServedInArrivalOrder()
    {
        var log = new List<(RequestClass, long)>();
        var budget = Build(1, 0, log);
        budget.TryTake(RequestClass.Hint);
        var tasks = Enumerable.Range(0, 3).Select(_ => budget.Acquire(RequestClass.Other, TimeSpan.FromSeconds(10), default)).ToArray();
        await time.RunToEnd(Task.WhenAll(tasks));
        Assert.That(tasks.All(t => t.Result));
        Assert.That(log.Skip(1).Select(l => l.Item2).ToArray(), Is.Ordered);
    }

    [Test]
    public async Task ImmediateTakeIsNotAllowedWhileAHigherClassWaits()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(budget.TryTake(RequestClass.Other), Is.False, "the waiter got the freed slot");
    }

    [Test]
    public async Task ArrivalOfASameClassCallerDoesNotOvertakeAWaiter()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Hint);
        var first = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public async Task TimeoutReturnsFalseAndLeavesNoGhostWaiter()
    {
        var refusedBefore = Outcome(RequestClass.Hint, "refused");
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromMilliseconds(500), default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(Outcome(RequestClass.Hint, "refused") - refusedBefore, Is.EqualTo(1));
        Assert.That(time.PendingTimers, Is.EqualTo(0), "timer is disarmed without waiters");
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(budget.TryTake(RequestClass.Other), Is.True, "the expired waiter does not block lower classes");
    }

    [Test]
    public async Task WaiterIsServedWhenTheSlotFreesExactlyAtItsDeadline()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(1), default);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public async Task CancellationWhileWaitingThrowsAndLeavesNoGhostWaiter()
    {
        using var cts = new CancellationTokenSource();
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), cts.Token);
        await time.WaitForTimer();
        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(budget.TryTake(RequestClass.Other), Is.True);
        Assert.That(time.PendingTimers, Is.EqualTo(0));
    }

    [Test]
    public void AlreadyCancelledTokenThrowsWithoutTakingASlot()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var budget = Build(1);
        Assert.CatchAsync<OperationCanceledException>(async () => await budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(1), cts.Token));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True);
    }

    [Test]
    public async Task ZeroWaitBehavesLikeTryTake()
    {
        var budget = Build(1);
        Assert.That(await budget.Acquire(RequestClass.Hint, TimeSpan.Zero, default), Is.True);
        Assert.That(await budget.Acquire(RequestClass.Hint, TimeSpan.Zero, default), Is.False);
        Assert.That(time.PendingTimers, Is.EqualTo(0));
    }

    [Test]
    public async Task TimerIsArmedAtTheNextWholeMillisecond()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        time.Advance(TimeSpan.FromTicks(4_004_000));
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        await time.WaitForTimer();
        Assert.That(time.ArmedDueTimes.Last(), Is.EqualTo(TimeSpan.FromMilliseconds(600)), "599.6 ms rounded up");
        time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public async Task ShortRemainderIsNeverArmedAsZeroWhileTheHeadStillWaits()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        time.Advance(TimeSpan.FromTicks(9_999_000));
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        await time.WaitForTimer();
        Assert.That(time.ArmedDueTimes.Where(d => d <= TimeSpan.Zero), Is.Empty, "0.1 ms left must not become a zero timer");
        Assert.That(time.ArmedDueTimes.Last(), Is.EqualTo(TimeSpan.FromMilliseconds(1)));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
    }

    [Test]
    public void WholeMillisecondDueTimesAreNotChanged()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        time.Advance(TimeSpan.FromMilliseconds(250));
        _ = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), default);
        Assert.That(time.ArmedDueTimes.Last(), Is.EqualTo(TimeSpan.FromMilliseconds(750)));
    }

    [TestCase(0, 0)]
    [TestCase(-1, 0)]
    public void LimitBelowOneIsRejected(int limit, int reserve)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RequestBudget(time, limit, reserve));

    [Test]
    public void NegativeReserveIsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RequestBudget(time, 3, -1));

    [TestCase(3, 3)]
    [TestCase(3, 4)]
    [TestCase(1, 1)]
    public void ReserveNotBelowTheLimitIsRejected(int limit, int reserve)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RequestBudget(time, limit, reserve));

    [TestCase(1, 0)]
    [TestCase(3, 2)]
    [TestCase(3, 0)]
    public void ValidCombinationsAreAccepted(int limit, int reserve)
        => Assert.DoesNotThrow(() => new RequestBudget(time, limit, reserve));

    [Test]
    public async Task NeverMoreThanTheLimitInAnySlidingSecondAcrossClasses()
    {
        var log = new List<(RequestClass cls, long at)>();
        var budget = Build(3, 1, log);
        var random = new Random(7);
        var classes = Enum.GetValues<RequestClass>();
        var tasks = new List<Task<bool>>();
        for (int i = 0; i < 300; i++)
        {
            var cls = classes[random.Next(classes.Length)];
            tasks.Add(budget.Acquire(cls, TimeSpan.FromSeconds(random.Next(1, 30)), default));
            if (random.Next(3) == 0)
                time.Advance(TimeSpan.FromMilliseconds(random.Next(1, 700)));
        }
        await time.RunToEnd(Task.WhenAll(tasks));
        var granted = log.Select(l => l.at).OrderBy(t => t).ToList();
        Assert.That(granted.Count, Is.EqualTo(tasks.Count(t => t.Result)));
        Assert.That(granted.Count, Is.GreaterThan(30));
        foreach (var start in granted)
            Assert.That(granted.Count(t => t >= start && t < start + OneSecond), Is.LessThanOrEqualTo(3));
        AssertLowClassesRespectTheReserve(log, 3, 1);
    }

    /// <summary>
    /// At the moment a class below Hint got its slot, fewer than limit minus reserve slots were used in the second before
    /// </summary>
    private static void AssertLowClassesRespectTheReserve(List<(RequestClass cls, long at)> log, int limit, int reserve)
    {
        for (int i = 0; i < log.Count; i++)
        {
            if (log[i].cls <= RequestClass.Hint)
                continue;
            var before = log.Take(i).Count(l => log[i].at - l.at < OneSecond);
            Assert.That(before, Is.LessThan(limit - reserve), $"grant {i} of {log[i].cls}");
        }
    }

    [Test]
    public async Task WallClockJumpBackwardsDoesNotBlockRequests()
    {
        var budget = Build(1);
        Assert.That(budget.TryTake(RequestClass.Hint));
        time.JumpWallClock(TimeSpan.FromMinutes(-30));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False, "still inside the second");
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await budget.Acquire(RequestClass.Hint, TimeSpan.Zero, default), Is.True, "the request is a second old on the monotonic clock");
    }

    [Test]
    public void WallClockJumpForwardsDoesNotAllowMoreThanTheLimit()
    {
        var budget = Build(2);
        Assert.That(budget.TryTake(RequestClass.Hint));
        Assert.That(budget.TryTake(RequestClass.Hint));
        time.JumpWallClock(TimeSpan.FromHours(3));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.False);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(budget.TryTake(RequestClass.Hint), Is.True);
    }

    [Test]
    public async Task WaiterDeadlinesAreNotAffectedByWallClockJumps()
    {
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromMilliseconds(500), default);
        await time.WaitForTimer();
        time.JumpWallClock(TimeSpan.FromHours(-5));
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
    }

    [Test]
    public async Task CancelledAcquireIsCountedAsItsOwnOutcome()
    {
        var cancelledBefore = Outcome(RequestClass.Hint, "cancelled");
        var refusedBefore = Outcome(RequestClass.Hint, "refused");
        using var cts = new CancellationTokenSource();
        var budget = Build(1);
        budget.TryTake(RequestClass.Other);
        var waiting = budget.Acquire(RequestClass.Hint, TimeSpan.FromSeconds(10), cts.Token);
        await time.WaitForTimer();
        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        Assert.That(Outcome(RequestClass.Hint, "cancelled") - cancelledBefore, Is.EqualTo(1));
        Assert.That(Outcome(RequestClass.Hint, "refused"), Is.EqualTo(refusedBefore));
    }

    [Test]
    public void AlreadyCancelledAcquireIsCountedAsCancelled()
    {
        var before = Outcome(RequestClass.Other, "cancelled");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await Build(1).Acquire(RequestClass.Other, TimeSpan.FromSeconds(1), cts.Token));
        Assert.That(Outcome(RequestClass.Other, "cancelled") - before, Is.EqualTo(1));
    }

    [Test]
    public async Task ConcurrentTakesNeverExceedTheLimit()
    {
        var budget = Build(3);
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => budget.TryTake((RequestClass)(i % 6)))));
        Assert.That(results.Count(r => r), Is.EqualTo(3));
    }

    [Test]
    public async Task ConcurrentAcquiresNeverExceedTheLimit()
    {
        var log = new List<(RequestClass cls, long at)>();
        var budget = Build(3, 0, log);
        var tasks = Enumerable.Range(0, 100).Select(i => Task.Run(() => budget.Acquire((RequestClass)(i % 6), TimeSpan.FromSeconds(60), default))).ToArray();
        await time.RunToEnd(Task.WhenAll(tasks));
        Assert.That(tasks.All(t => t.Result));
        foreach (var start in log.Select(l => l.at))
            Assert.That(log.Count(l => l.at >= start && l.at < start + OneSecond), Is.LessThanOrEqualTo(3));
    }

    private static double Outcome(RequestClass cls, string outcome)
        => Prometheus.Metrics.CreateCounter("sky_proxy_request_limit_requests", "Requests by outcome of waiting for a slot", "class", "outcome").WithLabels(cls.ToString(), outcome).Value;
}
