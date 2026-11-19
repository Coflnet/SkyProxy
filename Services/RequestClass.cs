namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Kinds of requests sent with the api key, highest priority (lowest value) first.
/// Every class below <see cref="Hint"/> keeps the slots reserved for hints free.
/// </summary>
public enum RequestClass
{
    /// <summary>hint check whose source has a watch period</summary>
    PriorityHint = 0,
    /// <summary>every other hint check (user lookups, listings, ...) and the synchronous player endpoint</summary>
    Hint = 1,
    /// <summary>hint check that repeats an earlier one, it does not wait and is skipped when no slot is free right now</summary>
    Recheck = 2,
    /// <summary>any other request with the key, e.g. proxied profile lookups</summary>
    Other = 3,
    /// <summary>follow up of a chain inside a watch period</summary>
    WatchedFollowUp = 4,
    /// <summary>follow up of a chain outside a watch period</summary>
    OrdinaryFollowUp = 5,
}

public static class RequestClasses
{
    /// <summary>
    /// Class of a hint check by its source: rechecks first, then sources with a watch period, everything else is a normal hint
    /// </summary>
    public static RequestClass ForHint(string hintSource, FollowUpOptions options)
    {
        if (string.IsNullOrEmpty(hintSource))
            return RequestClass.Hint;
        if (hintSource.Contains("recheck"))
            return RequestClass.Recheck;
        if (options.WatchSeconds.ContainsKey(hintSource))
            return RequestClass.PriorityHint;
        return RequestClass.Hint;
    }
}
