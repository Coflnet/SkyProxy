using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Proxy.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using RestSharp;

namespace Coflnet.Sky.Proxy.Controllers;

public class ProxyControllerMetricsTests
{
    private class FakeBudget : RequestBudget
    {
        private readonly bool grant;
        public FakeBudget(bool grant) : base(TimeProvider.System, 3) { this.grant = grant; }
        public override Task<bool> Acquire(RequestClass cls, TimeSpan maxWait, CancellationToken stop) => Task.FromResult(grant);
    }

    private class AnswerHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> answer;
        public int Requests;
        public AnswerHandler(Func<HttpResponseMessage> answer) { this.answer = answer; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(answer());
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "{\"success\":false}")
        => new(status) { Content = new StringContent(body) };

    private static (ProxyController controller, Mock<KeyManager> keys) Build(AnswerHandler handler)
    {
        var keys = new Mock<KeyManager>(null, null);
        keys.Setup(k => k.GetKey("hypixel", 0)).ReturnsAsync("secret-key");
        keys.Setup(k => k.UsedKey("hypixel", "secret-key", 1)).Returns(Task.CompletedTask);
        var client = new RestClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") });
        var controller = new ProxyController(keys.Object, client)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, keys);
    }

    private static double Requests(string endpoint, string status)
        => Prometheus.Metrics.CreateCounter("sky_proxy_hypixel_requests", "Requests passed on to the api through the generic endpoint", "endpoint", "status")
            .WithLabels(endpoint, status).Value;

    private static double Observations()
        => Prometheus.Metrics.CreateHistogram("sky_proxy_hypixel_request_seconds", "Time the upstream call of a passed on request took",
            new Prometheus.HistogramConfiguration { Buckets = new[] { 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10 } }).Count;

    [Test]
    public async Task GrantedRequestIsCountedWithItsUpstreamStatusAndDuration()
    {
        var handler = new AnswerHandler(() => Answer(HttpStatusCode.OK, "{\"success\":true}"));
        var (controller, _) = Build(handler);
        var before = Requests("/v2/skyblock/profiles", "200");
        var observationsBefore = Observations();
        await controller.Proxy("/v2/skyblock/profiles?uuid=abc", new FakeBudget(true), new RequestLimitOptions());
        Assert.That(Requests("/v2/skyblock/profiles", "200") - before, Is.EqualTo(1));
        Assert.That(Observations() - observationsBefore, Is.EqualTo(1));
    }

    [Test]
    public async Task UpstreamErrorStatusIsCountedAsItsCode()
    {
        var handler = new AnswerHandler(() => Answer(HttpStatusCode.Forbidden));
        var (controller, _) = Build(handler);
        var before = Requests("/v2/skyblock/profiles", "403");
        var okBefore = Requests("/v2/skyblock/profiles", "200");
        await controller.Proxy("/v2/skyblock/profiles?uuid=abc", new FakeBudget(true), new RequestLimitOptions());
        Assert.That(Requests("/v2/skyblock/profiles", "403") - before, Is.EqualTo(1));
        Assert.That(Requests("/v2/skyblock/profiles", "200"), Is.EqualTo(okBefore));
    }

    [Test]
    public async Task RefusedRequestIsCountedAsLimitedAndNothingIsSent()
    {
        var handler = new AnswerHandler(() => Answer(HttpStatusCode.OK));
        var (controller, _) = Build(handler);
        var before = Requests("/v2/skyblock/profiles", "limited");
        var observationsBefore = Observations();
        var result = await controller.Proxy("/v2/skyblock/profiles?uuid=abc", new FakeBudget(false), new RequestLimitOptions());
        Assert.That(((ContentResult)result).StatusCode, Is.EqualTo(429));
        Assert.That(Requests("/v2/skyblock/profiles", "limited") - before, Is.EqualTo(1));
        Assert.That(handler.Requests, Is.EqualTo(0));
        Assert.That(Observations(), Is.EqualTo(observationsBefore), "no upstream call, no duration");
    }

    [Test]
    public async Task NoResponseAnswers502WithJsonAndIsCountedAsError()
    {
        var handler = new AnswerHandler(() => throw new HttpRequestException("connection refused"));
        var (controller, keys) = Build(handler);
        var before = Requests("/v2/skyblock/profiles", "error");
        var result = await controller.Proxy("/v2/skyblock/profiles?uuid=abc", new FakeBudget(true), new RequestLimitOptions());
        var content = (ContentResult)result;
        Assert.That(content.StatusCode, Is.EqualTo(502));
        Assert.That(content.ContentType, Is.EqualTo("application/json"));
        Assert.That(content.Content, Is.EqualTo("{\"success\":false,\"cause\":\"no response from the api\"}"));
        Assert.That(Requests("/v2/skyblock/profiles", "error") - before, Is.EqualTo(1));
        keys.Verify(k => k.UsedKey("hypixel", "secret-key", 1), Times.Once);
    }

    [Test]
    public async Task OddPathsAreCountedUnderOther()
    {
        var handler = new AnswerHandler(() => Answer(HttpStatusCode.OK));
        var (controller, _) = Build(handler);
        var before = Requests("other", "200");
        await controller.Proxy("/v2/some path with spaces", new FakeBudget(true), new RequestLimitOptions());
        Assert.That(Requests("other", "200") - before, Is.EqualTo(1));
    }
}
