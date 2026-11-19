using System;
using System.Linq;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Metric labels of hint checks with bounded cardinality
/// </summary>
public static class HintMetrics
{
    private static readonly Prometheus.Counter hints = Prometheus.Metrics.CreateCounter(
        "sky_proxy_ah_update_hints", "Consumed hints by kind of source and what happened to them", "source", "outcome");

    /// <summary>
    /// Label value for the raw hint source
    /// </summary>
    public static string Kind(string hintSource, FollowUpOptions options)
    {
        if (string.IsNullOrEmpty(hintSource))
            return "none";
        var fixedKind = FixedKind(hintSource);
        if (fixedKind != null)
            return fixedKind;
        return options.WatchSeconds.Keys.FirstOrDefault(k => string.Equals(k, hintSource, StringComparison.OrdinalIgnoreCase)) ?? "other";
    }

    private static string FixedKind(string hintSource)
    {
        if (hintSource == "sky-api-auction-view")
            return "api-view";
        if (hintSource.StartsWith("player:", StringComparison.Ordinal))
            return "api-player";
        if (hintSource == "checkLister")
            return "lister";
        if (hintSource == "#cofl")
            return "cofl";
        if (hintSource == "missing auction")
            return "missing";
        return hintSource.Contains("recheck") ? "recheck" : null;
    }

    /// <summary>
    /// Outcome label of a hint that went through the request gate
    /// </summary>
    public static string OutcomeFor(HintAdmission admission) => admission switch
    {
        HintAdmission.Granted => "checked",
        HintAdmission.Refused => "limit",
        _ => "cancelled",
    };

    /// <summary>
    /// Counts one consumed hint, outcomes: checked, limit, busy (player lease not acquired), old, cancelled, invalid
    /// </summary>
    public static void Count(string hintSource, FollowUpOptions options, string outcome)
        => hints.WithLabels(Kind(hintSource, options), outcome).Inc();
}
