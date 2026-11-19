using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Proxy.Services;

public class ListingFollowUpTests
{
    private ManualTimeProvider time;
    private List<(DateTime at, string source)> calls;
    private List<(string[] uuids, string source)> produced;
    private List<Exception> errors;
    private Queue<IReadOnlyCollection<SaveAuction>> answers;
    private bool alwaysListing;
    private Exception failWith;
    private TaskCompletionSource<IReadOnlyCollection<SaveAuction>> gate;
    private TaskCompletionSource errorGate;
    private bool hintErrorFlag;

    [SetUp]
    public void Setup()
    {
        time = new ManualTimeProvider();
        calls = new();
        produced = new();
        errors = new();
        answers = new();
        alwaysListing = false;
        failWith = null;
        gate = null;
        errorGate = null;
        hintErrorFlag = false;
    }

    private ListingFollowUp Build(Action<FollowUpOptions> configure = null, RequestBudget budget = null)
    {
        var options = new FollowUpOptions { IntervalSeconds = 20 };
        configure?.Invoke(options);
        budget ??= new RequestBudget(time, 3);
        return new ListingFollowUp(options, budget, time, NullLogger<ListingFollowUp>.Instance);
    }

    private static int counter;

    private SaveAuction Auction(double secondsAgo, string uuid = null)
        => new() { Uuid = uuid ?? "u" + Interlocked.Increment(ref counter), Start = time.UtcNow - TimeSpan.FromSeconds(secondsAgo) };

    private IReadOnlyCollection<SaveAuction> Started(params double[] secondsAgo)
        => secondsAgo.Select(s => Auction(s)).ToList();

    private readonly object sync = new();

    private Task<IReadOnlyCollection<SaveAuction>> Check(string player, string source)
    {
        lock (sync)
        {
            calls.Add((time.UtcNow, source));
            if (gate != null && calls.Count == 1)
                return gate.Task;
            if (failWith != null)
                throw failWith;
            if (answers.Count > 0)
                return Task.FromResult(answers.Dequeue());
            return Task.FromResult(alwaysListing ? Started(0) : Started());
        }
    }

    private FollowUpHandlers Handlers() => new(Check,
        (list, source) => { lock (sync) produced.Add((list.Select(a => a.Uuid).ToArray(), source)); },
        e => { lock (sync) errors.Add(e); return errorGate?.Task ?? Task.CompletedTask; });

    private Task Observe(ListingFollowUp followUp, IReadOnlyCollection<SaveAuction> first, string player = "p", CancellationToken stop = default, string source = "hint")
        => followUp.Observe(player, first, time.UtcNow, source, Handlers(), stop);

    private async Task RunAll(ListingFollowUp followUp, IReadOnlyCollection<SaveAuction> first, CancellationToken stop = default, string source = "hint")
        => await time.RunToEnd(Observe(followUp, first, "p", stop, source));

    [Test]
    public async Task DefaultIntervalIsNineteenSeconds()
    {
        var begin = time.UtcNow;
        var followUp = new ListingFollowUp(new FollowUpOptions(), new RequestBudget(time, 3), time, NullLogger<ListingFollowUp>.Instance);
        await time.RunToEnd(Observe(followUp, Started(50)));
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { TimeSpan.FromSeconds(19) }));
    }

    [Test]
    public async Task NoRecentStartMeansNoChain()
    {
        var followUp = Build();
        await RunAll(followUp, Started(300));
        Assert.That(calls, Is.Empty);
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task EmptyResultMeansNoChain()
    {
        await RunAll(Build(), Started());
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task RecentStartGivesOneCheckAfterTheInterval()
    {
        var begin = time.UtcNow;
        var sentBefore = ListingFollowUp.sentCount.WithLabels("ordinary").Value;
        // start is 50s old: at +20s it is 70s old, outside the 60s window
        await RunAll(Build(), Started(50));
        Assert.That(calls.Count, Is.EqualTo(1));
        Assert.That(calls[0].at, Is.EqualTo(begin + TimeSpan.FromSeconds(20)));
        Assert.That(calls[0].source, Is.EqualTo("listing"));
        Assert.That(ListingFollowUp.sentCount.WithLabels("ordinary").Value - sentBefore, Is.EqualTo(1));
    }

    [Test]
    public async Task KeepsGoingWhileNewListingsAppear()
    {
        var begin = time.UtcNow;
        alwaysListing = true;
        await RunAll(Build(o => o.MaxWatchSeconds = 80), Started(1));
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { 20, 40, 60, 80 }.Select(s => TimeSpan.FromSeconds(s))));
    }

    [Test]
    public async Task StopsWhenNewestStartLeavesTheWindow()
    {
        answers.Enqueue(Started(1));
        answers.Enqueue(Started(1));
        answers.Enqueue(Started(70));
        await RunAll(Build(), Started(1));
        Assert.That(calls.Count, Is.EqualTo(3));
    }

    [Test]
    public async Task TimeCapEndsAChainThatKeepsFindingListings()
    {
        var begin = time.UtcNow;
        alwaysListing = true;
        await RunAll(Build(o => o.MaxWatchSeconds = 100), Started(0));
        Assert.That(calls.Select(c => c.at - begin).Last(), Is.EqualTo(TimeSpan.FromSeconds(100)));
        Assert.That(calls.Count, Is.EqualTo(5));
    }

    [Test]
    public async Task ExhaustedBudgetSendsNothingCountsSkipsAndEnds()
    {
        var followUp = Build(budget: new ScriptedBudget(time, (_, _) => null));
        var skippedBefore = ListingFollowUp.skippedCount.WithLabels("ordinary").Value;
        await RunAll(followUp, Started(0));
        Assert.That(calls, Is.Empty);
        Assert.That(ListingFollowUp.skippedCount.WithLabels("ordinary").Value - skippedBefore, Is.EqualTo(4), "slots at 20, 40, 60 and 80 seconds");
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task SlotGrantedAfterAWaitIsUsed()
    {
        var begin = time.UtcNow;
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.FromMilliseconds(300));
        var skippedBefore = ListingFollowUp.skippedCount.WithLabels("ordinary").Value;
        await RunAll(Build(budget: budget), Started(50));
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { TimeSpan.FromSeconds(20.3) }));
        Assert.That(ListingFollowUp.skippedCount.WithLabels("ordinary").Value, Is.EqualTo(skippedBefore));
    }

    [Test]
    public async Task BudgetThatStaysFullForTheWaitSkipsTheSlot()
    {
        var begin = time.UtcNow;
        var budget = new ScriptedBudget(time, (call, _) => call == 1 ? null : TimeSpan.Zero);
        var skippedBefore = ListingFollowUp.skippedCount.WithLabels("ordinary").Value;
        await RunAll(Build(budget: budget), Started(0));
        Assert.That(ListingFollowUp.skippedCount.WithLabels("ordinary").Value - skippedBefore, Is.EqualTo(1));
        Assert.That(budget.MaxWaits.First(), Is.EqualTo(TimeSpan.FromSeconds(2)), "follow ups wait up to the configured follow up wait");
        Assert.That(calls[0].at - begin, Is.EqualTo(TimeSpan.FromSeconds(40)), "next slot is one interval after the skipped one");
    }

    [Test]
    public async Task DisabledDoesNothing()
    {
        var followUp = Build(o => o.Enabled = false);
        await RunAll(followUp, Started(0));
        Assert.That(calls, Is.Empty);
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
        Assert.That(time.PendingTimers, Is.EqualTo(0));
    }

    [Test]
    public async Task SecondObserveHandsOverInsteadOfStartingAnotherChain()
    {
        var begin = time.UtcNow;
        var followUp = Build(o => o.MaxWatchSeconds = 40);
        var chain = Observe(followUp, Started(0));
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(10));
        var second = followUp.Observe("p", Started(0), time.UtcNow, "hint", Handlers(), default);
        Assert.That(followUp.ActiveChains, Is.EqualTo(1));
        await time.RunToEnd(chain);
        Assert.That(second.IsCompleted, Is.True);
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { TimeSpan.FromSeconds(30) }), "20 seconds after the newer check");
    }

    [Test]
    public async Task ObserveOfAnotherPlayerStartsItsOwnChain()
    {
        var followUp = Build(o => o.MaxWatchSeconds = 20);
        var one = Observe(followUp, Started(0), "a");
        var two = Observe(followUp, Started(0), "b");
        Assert.That(followUp.ActiveChains, Is.EqualTo(2));
        await time.RunToEnd(Task.WhenAll(one, two));
        Assert.That(calls.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task RegistryEntryIsRemovedWhenTheChainEnds()
    {
        var followUp = Build();
        await RunAll(followUp, Started(50));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task RegistryEntryIsRemovedAfterAnException()
    {
        var followUp = Build();
        failWith = new InvalidOperationException("boom");
        await RunAll(followUp, Started(0));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task RegistryEntryIsRemovedAfterCancellation()
    {
        using var cts = new CancellationTokenSource();
        var followUp = Build();
        var chain = Observe(followUp, Started(0), "p", cts.Token);
        await time.WaitForTimer();
        cts.Cancel();
        await chain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public async Task CancellationDuringBudgetRetryEndsPromptly()
    {
        using var cts = new CancellationTokenSource();
        var followUp = Build(budget: new ScriptedBudget(time, (_, _) => null));
        var chain = Observe(followUp, Started(0), "p", cts.Token);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(20));
        await time.WaitForTimer();
        cts.Cancel();
        await chain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task MaxPlayersCapsTheChains()
    {
        var rejectedBefore = ListingFollowUp.rejectedCount.Value;
        var followUp = Build(o => { o.MaxPlayers = 2; o.MaxWatchSeconds = 20; });
        var tasks = new[] { "a", "b", "c" }.Select(id => Observe(followUp, Started(0), id)).ToArray();
        Assert.That(followUp.ActiveChains, Is.EqualTo(2));
        Assert.That(ListingFollowUp.rejectedCount.Value - rejectedBefore, Is.EqualTo(1));
        await time.RunToEnd(Task.WhenAll(tasks));
        Assert.That(calls.Count, Is.EqualTo(2));
        // room again
        var again = Observe(followUp, Started(0), "c");
        Assert.That(followUp.ActiveChains, Is.EqualTo(1));
        await time.RunToEnd(again);
    }

    [Test]
    public async Task OnlyAuctionsNotInThePreviousResultAreProduced()
    {
        var known = Auction(1, "known");
        answers.Enqueue(new[] { known, Auction(0, "fresh") });
        answers.Enqueue(new[] { known, Auction(70, "fresh") });
        await RunAll(Build(), new[] { known });
        Assert.That(produced.Take(2).Select(p => p.uuids).ToArray(), Is.EqualTo(new[] { new[] { "fresh" }, Array.Empty<string>() }));
        Assert.That(produced.All(p => p.source == "listing"));
    }

    [Test]
    public async Task FailingCheckCallsTheErrorHandlerOnceAndEnds()
    {
        failWith = new InvalidOperationException("boom");
        var followUp = Build();
        await RunAll(followUp, Started(0));
        Assert.That(calls.Count, Is.EqualTo(1));
        Assert.That(errors.Count, Is.EqualTo(1));
        Assert.That(errors[0], Is.SameAs(failWith));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task FailingErrorHandlerDoesNotFaultTheChain()
    {
        failWith = new InvalidOperationException("boom");
        var handlers = Handlers() with { OnError = _ => throw new InvalidOperationException("handler") };
        var task = Build().Observe("p", Started(0), time.UtcNow, "hint", handlers, default);
        await time.RunToEnd(task);
        Assert.That(task.IsCompletedSuccessfully);
    }

    [Test]
    public async Task HandOverWhileACheckIsInFlightKeepsTheNewerCheckAndProducesNothingTwice()
    {
        var begin = time.UtcNow;
        gate = new();
        var followUp = Build(o => o.MaxWatchSeconds = 60);
        var chain = Observe(followUp, Started(0));
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(20));
        await ManualTimeProvider.WaitFor(() => calls.Count == 1);
        time.Advance(TimeSpan.FromSeconds(5));
        var hintAuction = Auction(0, "hint");
        followUp.Observe("p", new[] { hintAuction }, time.UtcNow, "hint", Handlers(), default);
        gate.SetResult(new[] { hintAuction, Auction(0, "new") });
        await time.RunToEnd(chain);
        Assert.That(produced.First().uuids, Is.EqualTo(new[] { "new" }));
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(45) }), "20 seconds after the newer check");
    }

    [Test]
    public async Task ObserveWhileTheErrorHandlerIsPendingStartsANewChain()
    {
        errorGate = new();
        failWith = new InvalidOperationException("boom");
        var followUp = Build(o => o.MaxWatchSeconds = 20);
        var failing = Observe(followUp, Started(0));
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(20));
        await ManualTimeProvider.WaitFor(() => errors.Count == 1);
        Assert.That(followUp.ActiveChains, Is.EqualTo(0), "left the registry before the handler finished");
        failWith = null;
        var fresh = Observe(followUp, Started(0));
        Assert.That(followUp.ActiveChains, Is.EqualTo(1));
        errorGate.SetResult();
        await time.RunToEnd(Task.WhenAll(failing, fresh));
        Assert.That(calls.Count, Is.EqualTo(2), "the new chain sent its own check");
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task HintCheckSentJustBeforeASkippedSlotIsStillAccepted()
    {
        var begin = time.UtcNow;
        var skippedBefore = ListingFollowUp.skippedCount.WithLabels("ordinary").Value;
        var followUp = Build(o => o.MaxWatchSeconds = 50, new ScriptedBudget(time, (call, _) => call == 1 ? null : TimeSpan.Zero));
        var chain = Observe(followUp, Started(0));
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(19.5));
        var hintSentAt = time.UtcNow;
        time.Advance(TimeSpan.FromSeconds(0.5));
        await time.RunUntil(() => ListingFollowUp.skippedCount.WithLabels("ordinary").Value > skippedBefore);
        var hintAuction = Auction(0, "hint");
        followUp.Observe("p", new[] { hintAuction }, hintSentAt, "hint", Handlers(), default);
        answers.Enqueue(new[] { hintAuction, Auction(0, "new") });
        await time.RunToEnd(chain);
        Assert.That(produced.First().uuids, Is.EqualTo(new[] { "new" }));
        Assert.That(calls.First().at - begin, Is.EqualTo(TimeSpan.FromSeconds(40)), "the pending wait of the skipped slot still ends first");
    }

    [Test]
    public async Task HandOverDuringTheBudgetWaitCancelsThatSend()
    {
        var begin = time.UtcNow;
        var followUp = Build(o => o.MaxWatchSeconds = 50, new ScriptedBudget(time, (_, _) => TimeSpan.FromMilliseconds(300)));
        var chain = Observe(followUp, Started(0));
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(20));
        await time.WaitForTimer();
        followUp.Observe("p", Started(0), time.UtcNow, "hint", Handlers(), default);
        await time.RunToEnd(chain);
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { TimeSpan.FromSeconds(40.3) }), "nothing was sent when the slot arrived, the next slot is 20 s after the newer check");
    }

    [Test]
    public async Task ManyConcurrentObservesStartExactlyOneChain()
    {
        var followUp = Build(o => o.MaxWatchSeconds = 20);
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 64).Select(_ => Task.Factory.StartNew(() =>
        {
            start.Wait();
            return Observe(followUp, Started(0));
        }, TaskCreationOptions.LongRunning)).ToArray();
        start.Set();
        var chains = await Task.WhenAll(tasks);
        Assert.That(followUp.ActiveChains, Is.EqualTo(1));
        Assert.That(chains.Count(t => !t.IsCompleted), Is.EqualTo(1));
        await time.RunToEnd(Task.WhenAll(chains));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
        Assert.That(calls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task FollowUpFailureOnlyCallsTheFollowUpErrorHandler()
    {
        failWith = new InvalidOperationException("boom");
        var keyProblems = 0;
        var handlers = Handlers() with { OnError = _ => { keyProblems++; return Task.CompletedTask; } };
        var task = Build().Observe("p", Started(0), time.UtcNow, "hint", handlers, default);
        await time.RunToEnd(task);
        Assert.That(keyProblems, Is.EqualTo(1));
        Assert.That(hintErrorFlag, Is.False, "the flag that pauses the hint consumer belongs to the hint path only");
    }

    [Test]
    public async Task CounterCountsOnlyAuctionsThatWereProduced()
    {
        var known = Auction(1, "known");
        answers.Enqueue(new[] { known, Auction(0, "fresh"), Auction(0, "fresh2") });
        answers.Enqueue(new[] { known, Auction(70, "fresh") });
        var before = ListingFollowUp.foundCount.WithLabels("ordinary").Value;
        await RunAll(Build(o => o.MaxWatchSeconds = 40), new[] { known });
        Assert.That(ListingFollowUp.foundCount.WithLabels("ordinary").Value - before, Is.EqualTo(2));
    }

    [Test]
    public async Task WatchedSourceWithoutListingKeepsCheckingUntilTheWatchEnds()
    {
        var begin = time.UtcNow;
        var followUp = Build();
        await time.RunToEnd(Observe(followUp, Started(300), "p", default, "lateFlip"));
        Assert.That(calls.Count, Is.EqualTo(45));
        Assert.That(calls.First().at - begin, Is.EqualTo(TimeSpan.FromSeconds(20)));
        Assert.That(calls.Last().at - begin, Is.EqualTo(TimeSpan.FromSeconds(900)));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task SourceWithoutWatchPeriodBehavesAsBefore()
    {
        var followUp = Build();
        await time.RunToEnd(Observe(followUp, Started(300), "p", default, "somethingElse"));
        Assert.That(calls, Is.Empty);
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task ListingsKeepAWatchedChainAliveAfterTheWatchPeriod()
    {
        var begin = time.UtcNow;
        var followUp = Build(o => o.WatchSeconds["lateFlip"] = 30);
        var chain = Observe(followUp, Started(0), "p", default, "lateFlip");
        // both answers carry a start of time 0
        answers.Enqueue(Started(0));
        answers.Enqueue(Started(0));
        await time.RunToEnd(chain);
        // 20 and 40 are inside the watch period (30 s from the first check). At 60 the watch is over, the
        // start of time 0 is exactly at the edge of the 60 s window and keeps the chain alive for that check.
        // Its result has no listing, so the chain ends. Without the listing the chain would end after 40.
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { 20, 40, 60 }.Select(s => TimeSpan.FromSeconds(s))));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task LaterWatchedHintExtendsTheWatchPeriod()
    {
        var begin = time.UtcNow;
        var followUp = Build();
        var chain = Observe(followUp, Started(300), "p", default, "lateFlip");
        await time.RunUntil(() => calls.Count == 25);
        Assert.That(time.UtcNow - begin, Is.EqualTo(TimeSpan.FromSeconds(500)));
        followUp.Observe("p", Started(300), time.UtcNow, "quickSale", Handlers(), default);
        await time.RunToEnd(chain);
        Assert.That(calls.Last().at - begin, Is.EqualTo(TimeSpan.FromSeconds(1400)));
    }

    [Test]
    public async Task HintWithoutWatchPeriodDoesNotShortenIt()
    {
        var begin = time.UtcNow;
        var followUp = Build();
        var chain = Observe(followUp, Started(300), "p", default, "lateFlip");
        await time.RunUntil(() => calls.Count == 5);
        followUp.Observe("p", Started(300), time.UtcNow, "hint", Handlers(), default);
        await time.RunToEnd(chain);
        Assert.That(calls.Last().at - begin, Is.EqualTo(TimeSpan.FromSeconds(900)));
    }

    [Test]
    public async Task TimeCapEndsAWatchedChainAndExtensionsCannotPassIt()
    {
        var begin = time.UtcNow;
        var followUp = Build(o => o.MaxWatchSeconds = 100);
        var chain = Observe(followUp, Started(300), "p", default, "lateFlip");
        await time.RunUntil(() => calls.Count == 2);
        followUp.Observe("p", Started(0), time.UtcNow, "quickSale", Handlers(), default);
        alwaysListing = true;
        await time.RunToEnd(chain);
        Assert.That(calls.Select(c => c.at - begin), Is.EqualTo(new[] { 20, 40, 60, 80, 100 }.Select(s => TimeSpan.FromSeconds(s))));
        Assert.That(followUp.ActiveChains, Is.EqualTo(0));
    }

    [Test]
    public async Task ChainsAskForTheirOwnRequestClass()
    {
        var budget = new ScriptedBudget(time, (_, cls) => cls == RequestClass.OrdinaryFollowUp ? null : TimeSpan.Zero);
        var followUp = Build(budget: budget);
        var perPlayer = new Dictionary<string, int>();
        FollowUpHandlers For(string id) => new((_, _) => { lock (perPlayer) perPlayer[id] = perPlayer.GetValueOrDefault(id) + 1; return Task.FromResult(Started(0)); },
            (_, _) => { }, _ => Task.CompletedTask);
        var ordinary = followUp.Observe("ordinary", Started(0), time.UtcNow, "hint", For("ordinary"), default);
        var watched = followUp.Observe("watched", Started(300), time.UtcNow, "lateFlip", For("watched"), default);
        await time.RunToEnd(Task.WhenAll(ordinary, watched));
        Assert.That(perPlayer.ContainsKey("ordinary"), Is.False);
        Assert.That(perPlayer["watched"], Is.GreaterThan(0));
        Assert.That(budget.Classes.Distinct().OrderBy(c => c), Is.EqualTo(new[] { RequestClass.WatchedFollowUp, RequestClass.OrdinaryFollowUp }));
    }

    [Test]
    public async Task FollowUpWaitComesFromTheRequestLimitOptions()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        var followUp = new ListingFollowUp(new FollowUpOptions { IntervalSeconds = 20 }, budget, time, NullLogger<ListingFollowUp>.Instance,
            new RequestLimitOptions { FollowUpMaxWaitMs = 1500 });
        await time.RunToEnd(Observe(followUp, Started(50)));
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(1500) }));
    }

    [Test]
    public async Task WatchedChainsAreCountedSeparately()
    {
        var sentBefore = ListingFollowUp.sentCount.WithLabels("watched").Value;
        var ordinaryBefore = ListingFollowUp.sentCount.WithLabels("ordinary").Value;
        var foundBefore = ListingFollowUp.foundCount.WithLabels("watched").Value;
        var skippedBefore = ListingFollowUp.skippedCount.WithLabels("watched").Value;
        var followUp = Build(o => o.WatchSeconds["lateFlip"] = 40, new ScriptedBudget(time, (call, _) => call == 1 ? null : TimeSpan.Zero));
        answers.Enqueue(new[] { Auction(300, "old") });
        await RunAll(followUp, Started(300), source: "lateFlip");
        Assert.That(ListingFollowUp.skippedCount.WithLabels("watched").Value - skippedBefore, Is.EqualTo(1));
        Assert.That(ListingFollowUp.sentCount.WithLabels("watched").Value - sentBefore, Is.EqualTo(1));
        Assert.That(ListingFollowUp.foundCount.WithLabels("watched").Value - foundBefore, Is.EqualTo(1));
        Assert.That(ListingFollowUp.sentCount.WithLabels("ordinary").Value, Is.EqualTo(ordinaryBefore));
    }

    [Test]
    public async Task GaugesCountRunningAndWatchedChainsAndReturnToZero()
    {
        var followUp = Build();
        var watched = Observe(followUp, Started(300), "w", default, "lateFlip");
        var ordinary = Observe(followUp, Started(50), "o");
        await time.WaitForTimer();
        Assert.That(ListingFollowUp.runningChains.Value, Is.EqualTo(2));
        Assert.That(ListingFollowUp.watchedChains.Value, Is.EqualTo(1));
        await time.RunToEnd(Task.WhenAll(watched, ordinary));
        Assert.That(ListingFollowUp.runningChains.Value, Is.EqualTo(0));
        Assert.That(ListingFollowUp.watchedChains.Value, Is.EqualTo(0));
    }

    [Test]
    public void WatchSecondsDefaultToTheTwoSources()
    {
        var options = FollowUpOptions.Load(new ConfigurationBuilder().Build(), NullLogger.Instance);
        Assert.That(options.WatchSeconds, Is.EquivalentTo(new Dictionary<string, int> { ["lateFlip"] = 900, ["quickSale"] = 900 }));
    }

    [Test]
    public void WatchSecondsCanBeOverriddenAddedAndRemoved()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:WATCH_SECONDS:lateFlip"] = "60",
            ["FOLLOW_UP:WATCH_SECONDS:custom"] = "30",
            ["FOLLOW_UP:WATCH_SECONDS:quickSale"] = "0",
        }).Build();
        var logger = new CountingLogger();
        var options = FollowUpOptions.Load(config, logger);
        Assert.That(options.WatchSeconds, Is.EquivalentTo(new Dictionary<string, int> { ["lateFlip"] = 60, ["custom"] = 30 }));
        Assert.That(logger.Warnings, Is.EqualTo(0));
    }

    [Test]
    public void InvalidWatchEntriesAreIgnoredWithOneWarning()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:WATCH_SECONDS:lateFlip"] = "abc",
            ["FOLLOW_UP:WATCH_SECONDS:custom"] = "-5",
            ["FOLLOW_UP:WATCH_SECONDS:other"] = "45",
        }).Build();
        var logger = new CountingLogger();
        var options = FollowUpOptions.Load(config, logger);
        Assert.That(options.WatchSeconds, Is.EquivalentTo(new Dictionary<string, int> { ["lateFlip"] = 900, ["quickSale"] = 900, ["other"] = 45 }));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    [Test]
    public void WatchCapBelowTheIntervalFallsBackWithOneWarning()
    {
        var logger = new CountingLogger();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:INTERVAL_SECONDS"] = "30",
            ["FOLLOW_UP:MAX_WATCH_SECONDS"] = "10",
        }).Build();
        var options = FollowUpOptions.Load(config, logger);
        Assert.That(options.MaxWatchSeconds, Is.EqualTo(1800));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    [Test]
    public void WatchCapEqualToTheIntervalIsAccepted()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:INTERVAL_SECONDS"] = "30",
            ["FOLLOW_UP:MAX_WATCH_SECONDS"] = "30",
        }).Build();
        Assert.That(FollowUpOptions.Load(config, new CountingLogger()).MaxWatchSeconds, Is.EqualTo(30));
    }

    [Test]
    public void ScalarWatchSecondsIsReportedInTheSingleWarning()
    {
        var logger = new CountingLogger();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:WATCH_SECONDS"] = "900",
            ["FOLLOW_UP:MAX_WATCH_SECONDS"] = "5",
        }).Build();
        var options = FollowUpOptions.Load(config, logger);
        Assert.That(logger.Warnings, Is.EqualTo(1));
        Assert.That(logger.LastMessage, Does.Contain("WATCH_SECONDS").And.Contain("MAX_WATCH_SECONDS"));
        Assert.That(options.WatchSeconds, Is.EquivalentTo(new Dictionary<string, int> { ["lateFlip"] = 900, ["quickSale"] = 900 }));
    }

    [Test]
    public async Task RealBudgetGivesTheContestedSlotToTheWatchedChain()
    {
        using var cts = new CancellationTokenSource();
        var budget = new CountingBudget(time, 1, 0);
        var granted = new List<RequestClass>();
        budget.Granted = (cls, _) => { lock (granted) granted.Add(cls); };
        var followUp = Build(budget: budget);
        var ordinary = followUp.Observe("ordinary", Started(0), time.UtcNow, "hint", Handlers(), cts.Token);
        var watched = followUp.Observe("watched", Started(300), time.UtcNow, "lateFlip", Handlers(), cts.Token);
        await time.WaitForTimer();
        // another request was sent just before the slots at +20 s, so both chains have to wait for the only slot
        time.Advance(TimeSpan.FromSeconds(20) - TimeSpan.FromMilliseconds(1));
        budget.TryTake(RequestClass.Other);
        granted.Clear();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await ManualTimeProvider.WaitFor(() => budget.WaitingCount == 2);
        await time.RunUntil(() => { lock (granted) return granted.Count >= 1; });
        lock (granted)
            Assert.That(granted.First(), Is.EqualTo(RequestClass.WatchedFollowUp), "the freed slot goes to the watched chain");
        cts.Cancel();
        await Task.WhenAll(ordinary, watched).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void IsListingBoundaries()
    {
        var followUp = Build();
        var now = time.UtcNow;
        Assert.That(followUp.IsListing(new[] { new SaveAuction { Start = now - TimeSpan.FromSeconds(60) } }, now), Is.True);
        Assert.That(followUp.IsListing(new[] { new SaveAuction { Start = now - TimeSpan.FromSeconds(61) } }, now), Is.False);
        Assert.That(followUp.IsListing(new[] { new SaveAuction { Start = now + TimeSpan.FromSeconds(5) } }, now), Is.True);
        Assert.That(followUp.IsListing(new[] { new SaveAuction { Start = now + TimeSpan.FromSeconds(6) } }, now), Is.False);
        Assert.That(followUp.IsListing(Array.Empty<SaveAuction>(), now), Is.False);
    }

    [Test]
    public void DefaultsWhenSectionMissing()
    {
        var options = FollowUpOptions.Load(new ConfigurationBuilder().Build(), NullLogger.Instance);
        Assert.That((options.Enabled, options.IntervalSeconds, options.ActiveWindowSeconds, options.MaxWatchSeconds, options.MaxPlayers, options.HintSource),
            Is.EqualTo((true, 19, 60, 1800, 200, "listing")));
    }

    [Test]
    public void InvalidValuesFallBackWithOneWarning()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FOLLOW_UP:INTERVAL_SECONDS"] = "0",
            ["FOLLOW_UP:MAX_WATCH_SECONDS"] = "-2",
            ["FOLLOW_UP:MAX_PLAYERS"] = "0",
            ["FOLLOW_UP:ENABLED"] = "maybe",
            ["FOLLOW_UP:ACTIVE_WINDOW_SECONDS"] = "30",
            ["FOLLOW_UP:HINT_SOURCE"] = "custom",
        }).Build();
        var logger = new CountingLogger();
        var options = FollowUpOptions.Load(config, logger);
        Assert.That((options.Enabled, options.IntervalSeconds, options.ActiveWindowSeconds, options.MaxWatchSeconds, options.MaxPlayers, options.HintSource),
            Is.EqualTo((true, 19, 30, 1800, 200, "custom")));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    private class CountingLogger : ILogger
    {
        public int Warnings;
        public string LastMessage;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;
            Warnings++;
            LastMessage = formatter(state, exception);
        }
    }
}
