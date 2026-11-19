using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Remembers the endpoint label values seen so far, bounded so a caller cannot create unlimited metric series
/// </summary>
internal class EndpointLabels
{
    public const string Other = "other";
    private static readonly Regex Accepted = new("^/[a-z0-9_/]{1,48}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, byte> known = new();
    private readonly object sync = new();
    private readonly int maxDistinct;

    public EndpointLabels(int maxDistinct)
    {
        this.maxDistinct = maxDistinct;
    }

    /// <summary>
    /// Label value for a requested path: the normalised path, or "other" when it is odd or the cap of distinct values is reached
    /// </summary>
    public string Resolve(string path)
    {
        var normalised = Normalise(path);
        if (normalised == null)
            return Other;
        if (known.ContainsKey(normalised))
            return normalised;
        return TryRemember(normalised) ? normalised : Other;
    }

    private bool TryRemember(string normalised)
    {
        lock (sync)
        {
            if (known.Count >= maxDistinct)
                return false;
            known[normalised] = 0;
            return true;
        }
    }

    /// <summary>
    /// Path without query, lower case, one leading and no trailing slash, null when it does not look like an api path
    /// </summary>
    internal static string Normalise(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var withoutQuery = path.Split('?')[0].Trim().ToLowerInvariant();
        var candidate = "/" + withoutQuery.Trim('/');
        return Accepted.IsMatch(candidate) ? candidate : null;
    }
}

/// <summary>
/// Metrics of requests passed on to the api through the generic proxy endpoint
/// </summary>
internal static class ProxiedRequestMetrics
{
    private const int MaxEndpoints = 30;
    private static readonly EndpointLabels labels = new(MaxEndpoints);

    internal static readonly Prometheus.Counter Requests = Prometheus.Metrics.CreateCounter(
        "sky_proxy_hypixel_requests", "Requests passed on to the api through the generic endpoint", "endpoint", "status");
    internal static readonly Prometheus.Histogram Seconds = Prometheus.Metrics.CreateHistogram(
        "sky_proxy_hypixel_request_seconds", "Time the upstream call of a passed on request took", new Prometheus.HistogramConfiguration
        {
            Buckets = new[] { 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10 }
        });

    /// <summary>
    /// Label value for a requested path with bounded cardinality
    /// </summary>
    internal static string Endpoint(string path) => labels.Resolve(path);

    internal static void Count(string path, string status) => Requests.WithLabels(Endpoint(path), status).Inc();

    internal static void Observe(TimeSpan duration) => Seconds.Observe(duration.TotalSeconds);

    /// <summary>
    /// Status label of an upstream answer: the http status code, "error" when there was no http response
    /// </summary>
    internal static string StatusLabel(HttpStatusCode status)
        => status == 0 ? "error" : ((int)status).ToString(CultureInfo.InvariantCulture);
}
