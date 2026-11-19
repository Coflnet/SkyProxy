using System;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Kinds of requests sent with the api key, highest priority (lowest value) first
/// </summary>
public enum RequestClass
{
    /// <summary>hint check whose source has a watch period or is a recheck</summary>
    PriorityHint = 0,
    /// <summary>every other hint check and the synchronous player endpoint</summary>
    Hint = 1,
    /// <summary>any other request with the key, e.g. proxied profile lookups</summary>
    Other = 2,
    /// <summary>follow up of a chain inside a watch period</summary>
    WatchedFollowUp = 3,
    /// <summary>follow up of a chain outside a watch period</summary>
    OrdinaryFollowUp = 4,
}

public static class RequestClasses
{
    /// <summary>
    /// Class of a hint check by its source
    /// </summary>
    public static RequestClass ForHint(string hintSource, FollowUpOptions options)
    {
        if (string.IsNullOrEmpty(hintSource))
            return RequestClass.Hint;
        if (hintSource.Contains("recheck") || options.WatchSeconds.ContainsKey(hintSource))
            return RequestClass.PriorityHint;
        return RequestClass.Hint;
    }
}
