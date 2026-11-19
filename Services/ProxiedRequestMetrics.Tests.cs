using System.Linq;
using System.Net;
using NUnit.Framework;

namespace Coflnet.Sky.Proxy.Services;

public class ProxiedRequestMetricsTests
{
    [TestCase("/v2/skyblock/profiles", "/v2/skyblock/profiles")]
    [TestCase("/v2/skyblock/profiles?uuid=abc", "/v2/skyblock/profiles")]
    [TestCase("v2/skyblock/profiles", "/v2/skyblock/profiles")]
    [TestCase("//v2/skyblock/profiles", "/v2/skyblock/profiles")]
    [TestCase("/v2/skyblock/profiles/", "/v2/skyblock/profiles")]
    [TestCase("/V2/SkyBlock/Profiles", "/v2/skyblock/profiles")]
    [TestCase("  /v2/skyblock/auctions  ", "/v2/skyblock/auctions")]
    [TestCase("/skyblock/auction?player=x&page=1", "/skyblock/auction")]
    [TestCase("/under_score/9", "/under_score/9")]
    public void AcceptedPathsAreNormalised(string path, string expected)
        => Assert.That(new EndpointLabels(30).Resolve(path), Is.EqualTo(expected));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("/")]
    [TestCase("?uuid=abc")]
    [TestCase("/v2/skyblock/pro files")]
    [TestCase("/v2/skyblock/profiles;drop")]
    [TestCase("/v2/skyblock/profiles%20x")]
    [TestCase("/v2/skyblock/profiles.json")]
    [TestCase("/v2/skyblock/ä")]
    [TestCase("/v2/skyblock/pro\"files")]
    public void OddPathsAreOther(string path)
        => Assert.That(new EndpointLabels(30).Resolve(path), Is.EqualTo("other"));

    [Test]
    public void PathLengthIsBounded()
    {
        var labels = new EndpointLabels(30);
        var longest = "/" + new string('a', 48);
        Assert.That(labels.Resolve(longest), Is.EqualTo(longest));
        Assert.That(labels.Resolve(longest + "a"), Is.EqualTo("other"));
    }

    [Test]
    public void QueryOnlyDifferencesShareOneLabel()
    {
        var labels = new EndpointLabels(1);
        Assert.That(labels.Resolve("/a?x=1"), Is.EqualTo("/a"));
        Assert.That(labels.Resolve("/a?x=2"), Is.EqualTo("/a"));
    }

    [Test]
    public void NewValuesBecomeOtherOnceTheCapIsReached()
    {
        var labels = new EndpointLabels(3);
        Assert.That(new[] { "/a", "/b", "/c" }.Select(labels.Resolve), Is.EqualTo(new[] { "/a", "/b", "/c" }));
        Assert.That(labels.Resolve("/d"), Is.EqualTo("other"));
        Assert.That(labels.Resolve("/e?x=1"), Is.EqualTo("other"));
    }

    [Test]
    public void ValuesSeenBeforeTheCapKeepBeingReturned()
    {
        var labels = new EndpointLabels(2);
        labels.Resolve("/a");
        labels.Resolve("/b");
        labels.Resolve("/c");
        Assert.That(labels.Resolve("/a"), Is.EqualTo("/a"));
        Assert.That(labels.Resolve("/B?x=1"), Is.EqualTo("/b"));
        Assert.That(labels.Resolve("/c"), Is.EqualTo("other"));
    }

    [Test]
    public void CapHoldsUnderConcurrentUse()
    {
        var labels = new EndpointLabels(30);
        var results = Enumerable.Range(0, 500).AsParallel().Select(i => labels.Resolve("/p" + i)).ToList();
        Assert.That(results.Where(r => r != "other").Distinct().Count(), Is.EqualTo(30));
    }

    [TestCase(HttpStatusCode.OK, "200")]
    [TestCase(HttpStatusCode.Forbidden, "403")]
    [TestCase(HttpStatusCode.TooManyRequests, "429")]
    [TestCase((HttpStatusCode)0, "error")]
    public void StatusLabelIsTheCodeOrError(HttpStatusCode status, string expected)
        => Assert.That(ProxiedRequestMetrics.StatusLabel(status), Is.EqualTo(expected));

    [Test]
    public void CountIncrementsTheLabelledSeries()
    {
        var series = ProxiedRequestMetrics.Requests.WithLabels("/v2/metrics_test", "200");
        var before = series.Value;
        ProxiedRequestMetrics.Count("/v2/metrics_test?x=1", "200");
        Assert.That(series.Value - before, Is.EqualTo(1));
    }

    [Test]
    public void ObserveRecordsTheDuration()
    {
        var before = ProxiedRequestMetrics.Seconds.Count;
        ProxiedRequestMetrics.Observe(System.TimeSpan.FromMilliseconds(120));
        Assert.That(ProxiedRequestMetrics.Seconds.Count - before, Is.EqualTo(1));
    }
}
