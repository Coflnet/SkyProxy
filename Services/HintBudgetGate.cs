using System;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Outcome of asking for a slot for a hint check
/// </summary>
public enum HintAdmission
{
    /// <summary>send the check now</summary>
    Granted,
    /// <summary>no slot within the hint wait, skip the check</summary>
    Refused,
    /// <summary>the wait was cancelled (shutdown or batch timeout), skip the check</summary>
    Cancelled,
}

/// <summary>
/// Decides whether a hint check may be sent: waits up to the hint wait for a slot of the request budget
/// </summary>
public class HintBudgetGate
{
    private readonly RequestBudget budget;
    private readonly RequestLimitOptions limits;
    private readonly FollowUpOptions followUp;

    public HintBudgetGate(RequestBudget budget, RequestLimitOptions limits, FollowUpOptions followUp)
    {
        this.budget = budget;
        this.limits = limits;
        this.followUp = followUp;
    }

    public async Task<HintAdmission> TryEnter(string hintSource, CancellationToken stop)
    {
        try
        {
            var granted = await budget.Acquire(RequestClasses.ForHint(hintSource, followUp), limits.HintMaxWait, stop);
            return granted ? HintAdmission.Granted : HintAdmission.Refused;
        }
        catch (OperationCanceledException)
        {
            return HintAdmission.Cancelled;
        }
    }
}
