using System;
using System.Collections.Generic;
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
        Assert.That((options.RequestsPerSecond, options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((3, 500, 4000, 1000)));
        Assert.That(options.ReservedForHints, Is.EqualTo(1));
        Assert.That(options.HintMaxWait, Is.EqualTo(TimeSpan.FromMilliseconds(500)));
        Assert.That(options.OtherMaxWait, Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(options.FollowUpMaxWait, Is.EqualTo(TimeSpan.FromSeconds(1)));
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
        Assert.That((options.RequestsPerSecond, options.HintMaxWaitMs, options.OtherMaxWaitMs, options.FollowUpMaxWaitMs), Is.EqualTo((3, 500, 4000, 700)));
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
    [TestCase("recheck", RequestClass.PriorityHint)]
    [TestCase("xrecheckAuction", RequestClass.PriorityHint)]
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

    private HintBudgetGate Gate(ScriptedBudget budget, int hintWaitMs = 500)
        => new(budget, new RequestLimitOptions { HintMaxWaitMs = hintWaitMs }, new FollowUpOptions());

    [Test]
    public async Task GrantedSlotLetsTheHintThrough()
    {
        var budget = new ScriptedBudget(time, (_, _) => TimeSpan.Zero);
        Assert.That(await Gate(budget).TryEnter("lateFlip", default), Is.EqualTo(HintAdmission.Granted));
        Assert.That(budget.Classes, Is.EqualTo(new[] { RequestClass.PriorityHint }));
        Assert.That(budget.MaxWaits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(500) }));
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
}
