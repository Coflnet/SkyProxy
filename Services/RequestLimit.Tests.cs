using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Proxy.Services;

public class RequestLimitOptionsTests
{
    private static RequestLimitOptions Load(ILogger logger, params (string, string)[] values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string>(Array.ConvertAll(values, v => new KeyValuePair<string, string>("REQUEST_LIMIT:" + v.Item1, v.Item2)))).Build();
        return RequestLimitOptions.Load(config, logger);
    }

    [Test]
    public void Defaults()
    {
        var options = Load(NullLogger.Instance);
        Assert.That((options.RequestsPerSecond, options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((3, 3000, 4000, 2000)));
        Assert.That(options.ReservedForHints, Is.EqualTo(1));
        Assert.That(options.HintMaxWait, Is.EqualTo(TimeSpan.FromSeconds(3)));
        Assert.That(options.OtherMaxWait, Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(options.FollowUpMaxWait, Is.EqualTo(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public void ValuesAreRead()
    {
        var options = Load(NullLogger.Instance, ("REQUESTS_PER_SECOND", "5"), ("HINT_MAX_WAIT_MS", "300"), ("OTHER_MAX_WAIT_MS", "400"), ("FOLLOW_UP_MAX_WAIT_MS", "500"));
        Assert.That((options.RequestsPerSecond, options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((5, 300, 400, 500)));
    }

    [Test]
    public void InvalidValuesFallBackWithOneWarning()
    {
        var logger = new WarningCounter();
        var options = Load(logger, ("REQUESTS_PER_SECOND", "0"), ("HINT_MAX_WAIT_MS", "abc"), ("OTHER_MAX_WAIT_MS", "-5"), ("FOLLOW_UP_MAX_WAIT_MS", "700"));
        Assert.That((options.RequestsPerSecond, options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((3, 3000, 4000, 700)));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    [Test]
    public void RecheckWaitDefaultsToZeroAndAcceptsZero()
    {
        Assert.That(Load(NullLogger.Instance).RecheckMaxWaitMs, Is.EqualTo(0));
        Assert.That(Load(NullLogger.Instance).RecheckMaxWait, Is.EqualTo(TimeSpan.Zero));
        var logger = new WarningCounter();
        Assert.That(Load(logger, ("RECHECK_MAX_WAIT_MS", "0")).RecheckMaxWaitMs, Is.EqualTo(0));
        Assert.That(Load(logger, ("RECHECK_MAX_WAIT_MS", "250")).RecheckMaxWaitMs, Is.EqualTo(250));
        Assert.That(logger.Warnings, Is.EqualTo(0));
    }

    [Test]
    public void InvalidRecheckWaitFallsBackWithOneWarning()
    {
        var logger = new WarningCounter();
        Assert.That(Load(logger, ("RECHECK_MAX_WAIT_MS", "-1")).RecheckMaxWaitMs, Is.EqualTo(0));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    [TestCase("HINT_MAX_WAIT_MS")]
    [TestCase("OTHER_MAX_WAIT_MS")]
    [TestCase("FOLLOW_UP_MAX_WAIT_MS")]
    public void ZeroIsStillRejectedForTheOtherWaits(string key)
    {
        var logger = new WarningCounter();
        var options = Load(logger, (key, "0"));
        Assert.That((options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((3000, 4000, 2000)));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    [Test]
    public void ReservationConfig()
    {
        Assert.That(Load(NullLogger.Instance, ("RESERVED_FOR_HINTS", "0")).ReservedForHints, Is.EqualTo(0), "0 disables the reservation");
        Assert.That(Load(NullLogger.Instance, ("RESERVED_FOR_HINTS", "2")).ReservedForHints, Is.EqualTo(2));
        Assert.That(Load(NullLogger.Instance, ("RESERVED_FOR_HINTS", "3")).ReservedForHints, Is.EqualTo(1), ">= limit falls back to the default");
        Assert.That(Load(NullLogger.Instance, ("RESERVED_FOR_HINTS", "-1")).ReservedForHints, Is.EqualTo(1));
        Assert.That(Load(NullLogger.Instance, ("RESERVED_FOR_HINTS", "abc")).ReservedForHints, Is.EqualTo(1));
        Assert.That(Load(NullLogger.Instance, ("REQUESTS_PER_SECOND", "1")).ReservedForHints, Is.EqualTo(0), "a limit of one cannot reserve anything");
        Assert.That(Load(NullLogger.Instance, ("REQUESTS_PER_SECOND", "5"), ("RESERVED_FOR_HINTS", "4")).ReservedForHints, Is.EqualTo(4));
    }

    [Test]
    public void ReservationFallbackWarnsOnce()
    {
        var logger = new WarningCounter();
        Load(logger, ("RESERVED_FOR_HINTS", "9"));
        Assert.That(logger.Warnings, Is.EqualTo(1));
    }

    private class WarningCounter : ILogger
    {
        public int Warnings;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings++;
        }
    }
}

public class RequestClassTests
{
    private static readonly FollowUpOptions Options = new();

    [TestCase("lateFlip", RequestClass.PriorityHint)]
    [TestCase("quickSale", RequestClass.PriorityHint)]
    [TestCase("LATEFLIP", RequestClass.PriorityHint)]
    [TestCase("recheck", RequestClass.Recheck)]
    [TestCase("xrecheckAuction", RequestClass.Recheck)]
    [TestCase("sky-api-auction-view", RequestClass.Hint)]
    [TestCase("player: someone", RequestClass.Hint)]
    [TestCase("missing auction", RequestClass.Hint)]
    [TestCase("#cofl", RequestClass.Hint)]
    [TestCase("checkLister", RequestClass.Hint)]
    [TestCase("xReborn", RequestClass.Hint)]
    [TestCase("", RequestClass.Hint)]
    [TestCase(null, RequestClass.Hint)]
    public void HintSourceDecidesTheClass(string source, RequestClass expected)
        => Assert.That(RequestClasses.ForHint(source, Options), Is.EqualTo(expected));

    [Test]
    public void ConfiguredWatchSourcesArePriority()
    {
        var options = new FollowUpOptions();
        options.WatchSeconds["custom"] = 30;
        Assert.That(RequestClasses.ForHint("custom", options), Is.EqualTo(RequestClass.PriorityHint));
    }
}

public class HintBudgetGateTests
{
    private ManualTimeProvider time;

    [SetUp]
    public void Setup() => time = new ManualTimeProvider();

    private HintBudgetGate Gate(ScriptedBudget budget, int hintWaitMs = 3000)
        => new(budget, new RequestLimitOptions { HintMaxWaitMs = hintWaitMs }, new FollowUpOptions());

    [Test]
    public async Task GrantedSlotLetsTheHintThrough()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        Assert.That(await Gate(budget).TryEnter("lateFlip", default), Is.EqualTo(HintAdmission.Granted));
        Assert.That(budget.Classes, Is.EqualTo(new[] { RequestClass.PriorityHint }));
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromSeconds(3) }));
    }

    [Test]
    public async Task OtherHintsUseTheHintClassAndConfiguredWait()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        await Gate(budget, 500).TryEnter("xReborn", default);
        Assert.That(budget.Classes, Is.EqualTo(new[] { RequestClass.Hint }));
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(500) }));
    }

    [Test]
    public async Task NoSlotWithinTheWaitMeansSkip()
    {
        var budget = new ScriptedBudget(time, (_, _) => null);
        var entering = Gate(budget).TryEnter("xReborn", default);
        await time.RunToEnd(entering);
        Assert.That(await entering, Is.EqualTo(HintAdmission.Refused));
    }

    [Test]
    public async Task CancellationIsReportedAsCancelledWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        var budget = new ScriptedBudget(time, (_, _) => null);
        var entering = Gate(budget).TryEnter("xReborn", cts.Token);
        await time.WaitForTimer();
        cts.Cancel();
        Assert.That(await entering.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(HintAdmission.Cancelled));
    }

    [Test]
    public async Task RealBudgetRefusesAHintAfterTheWaitWhenFull()
    {
        var budget = new RequestBudget(time, 1);
        budget.TryTake(RequestClass.PriorityHint);
        var gate = new HintBudgetGate(budget, new RequestLimitOptions { HintMaxWaitMs = 500 }, new FollowUpOptions());
        var entering = gate.TryEnter("xReborn", default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.That(await entering.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(HintAdmission.Refused));
    }

    private HintBudgetGate RealGate(RequestBudget budget, int hintWaitMs = 3000, int recheckWaitMs = 0)
        => new(budget, new RequestLimitOptions { HintMaxWaitMs = hintWaitMs, RecheckMaxWaitMs = recheckWaitMs }, new FollowUpOptions());

    [Test]
    public async Task RecheckUsesTheRecheckWaitAndClass()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        var gate = new HintBudgetGate(budget, new RequestLimitOptions { RecheckMaxWaitMs = 250 }, new FollowUpOptions());
        await gate.TryEnter("recheck", default);
        Assert.That(budget.Classes, Is.EqualTo(new[] { RequestClass.Recheck }));
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(250) }));
    }

    [Test]
    public async Task RecheckDefaultsToNoWait()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        await new HintBudgetGate(budget, new RequestLimitOptions(), new FollowUpOptions()).TryEnter("recheck", default);
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.Zero }));
    }

    [Test]
    public async Task WatchedSourcesAndNormalHintsKeepTheHintWait()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        var gate = RealGateWith(budget);
        await gate.TryEnter("lateFlip", default);
        await gate.TryEnter("sky-api-auction-view", default);
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3) }));
    }

    private static HintBudgetGate RealGateWith(RequestBudget budget)
        => new(budget, new RequestLimitOptions(), new FollowUpOptions());

    [Test]
    public async Task RecheckIsSkippedWhenTheSecondIsFullWhileANormalHintWaitsAndIsServed()
    {
        var budget = new RequestBudget(time, 1);
        budget.TryTake(RequestClass.PriorityHint);
        var gate = RealGate(budget);
        Assert.That(await gate.TryEnter("recheck", default), Is.EqualTo(HintAdmission.Refused), "no wait, no slot");
        var hint = gate.TryEnter("sky-api-auction-view", default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await hint.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(HintAdmission.Granted));
    }

    [Test]
    public async Task RecheckTakesAFreeSlotImmediately()
    {
        var budget = new RequestBudget(time, 3, 1);
        Assert.That(await RealGate(budget).TryEnter("recheck", default), Is.EqualTo(HintAdmission.Granted));
        Assert.That(time.PendingTimers, Is.EqualTo(0));
    }

    [Test]
    public async Task RecheckNeverTakesTheReservedSlot()
    {
        var budget = new RequestBudget(time, 3, 1);
        budget.TryTake(RequestClass.Hint);
        budget.TryTake(RequestClass.Hint);
        var gate = RealGate(budget);
        Assert.That(await gate.TryEnter("recheck", default), Is.EqualTo(HintAdmission.Refused), "the last slot is for hints");
        Assert.That(await gate.TryEnter("sky-api-auction-view", default), Is.EqualTo(HintAdmission.Granted));
    }

    [Test]
    public async Task RecheckDoesNotJumpAheadOfAWaitingHint()
    {
        var budget = new RequestBudget(time, 1);
        budget.TryTake(RequestClass.PriorityHint);
        var gate = RealGate(budget);
        var hint = gate.TryEnter("checkLister", default);
        await time.WaitForTimer();
        time.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(1));
        Assert.That(await gate.TryEnter("recheck", default), Is.EqualTo(HintAdmission.Refused));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await hint.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(HintAdmission.Granted));
    }
}

public class HintMetricsTests
{
    private static readonly FollowUpOptions Options = new();

    [TestCase("sky-api-auction-view", "api-view")]
    [TestCase("player: someone", "api-player")]
    [TestCase("player:other", "api-player")]
    [TestCase("checkLister", "lister")]
    [TestCase("#cofl", "cofl")]
    [TestCase("missing auction", "missing")]
    [TestCase("recheck", "recheck")]
    [TestCase("xrecheckAuction", "recheck")]
    [TestCase("lateFlip", "lateFlip")]
    [TestCase("LATEFLIP", "lateFlip")]
    [TestCase("quickSale", "quickSale")]
    [TestCase("", "none")]
    [TestCase(null, "none")]
    [TestCase("something else", "other")]
    [TestCase("Player: x", "other")]
    public void SourceIsMappedToABoundedKind(string source, string expected)
        => Assert.That(HintMetrics.Kind(source, Options), Is.EqualTo(expected));

    [Test]
    public void ConfiguredWatchKeysKeepTheirName()
    {
        var options = new FollowUpOptions();
        options.WatchSeconds["customSource"] = 30;
        Assert.That(HintMetrics.Kind("customsource", options), Is.EqualTo("customSource"));
    }

    [Test]
    public void ManyDifferentRawSourcesStayBounded()
    {
        var kinds = Enumerable.Range(0, 500).Select(i => HintMetrics.Kind("random-" + i, Options)).Distinct();
        Assert.That(kinds, Is.EqualTo(new[] { "other" }));
    }

    [TestCase(HintAdmission.Granted, "checked")]
    [TestCase(HintAdmission.Refused, "limit")]
    [TestCase(HintAdmission.Cancelled, "cancelled")]
    public void AdmissionMapsToAnOutcome(HintAdmission admission, string expected)
        => Assert.That(HintMetrics.OutcomeFor(admission), Is.EqualTo(expected));

    [Test]
    public void CountIncrementsTheLabelledSeries()
    {
        var series = Prometheus.Metrics.CreateCounter("sky_proxy_ah_update_hints", "Consumed hints by kind of source and what happened to them", "source", "outcome")
            .WithLabels("api-view", "busy");
        var before = series.Value;
        HintMetrics.Count("sky-api-auction-view", Options, "busy");
        Assert.That(series.Value - before, Is.EqualTo(1));
    }
}
