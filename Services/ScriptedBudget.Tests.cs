using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Budget whose answers are scripted: the function gets the call number and returns after how long the slot is
/// granted, or null to refuse after the whole wait. Records what was asked.
/// </summary>
public class ScriptedBudget : RequestBudget
{
    private readonly Func<int, RequestClass, TimeSpan?> script;
    private readonly ManualTimeProvider clock;
    private int calls;
    public List<RequestClass> Classes { get; } = new();
    public List<TimeSpan> MaxWaits { get; } = new();
    public int Attempts => Volatile.Read(ref calls);

    public ScriptedBudget(ManualTimeProvider clock, Func<int, RequestClass, TimeSpan?> script) : base(clock, 1)
    {
        this.clock = clock;
        this.script = script;
    }

    public override async Task<bool> Acquire(RequestClass cls, TimeSpan maxWait, CancellationToken stop)
    {
        int call;
        lock (Classes)
        {
            Classes.Add(cls);
            MaxWaits.Add(maxWait);
            call = ++calls;
        }
        var grantAfter = script(call, cls);
        await Task.Delay(grantAfter ?? maxWait, clock, stop);
        return grantAfter != null;
    }
}

/// <summary>
/// The real budget that counts how often it was asked
/// </summary>
public class CountingBudget : RequestBudget
{
    private int attempts;
    public int Attempts => Volatile.Read(ref attempts);

    public CountingBudget(TimeProvider clock, int limit, int reserve = 0) : base(clock, limit, reserve) { }

    public override Task<bool> Acquire(RequestClass cls, TimeSpan maxWait, CancellationToken stop)
    {
        Interlocked.Increment(ref attempts);
        return base.Acquire(cls, maxWait, stop);
    }
}
