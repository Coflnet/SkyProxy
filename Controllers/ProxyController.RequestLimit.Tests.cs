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

public class ProxyControllerRequestLimitTests
{
    private class FakeBudget : RequestBudget
    {
        private readonly bool grant;
        public RequestClass? Asked;
        public TimeSpan AskedWait;
        public CancellationToken AskedToken;
        public FakeBudget(bool grant) : base(TimeProvider.System, 3) { this.grant = grant; }

        public override Task<bool> Acquire(RequestClass cls, TimeSpan maxWait, CancellationToken stop)
        {
            Asked = cls;
            AskedWait = maxWait;
            AskedToken = stop;
            return Task.FromResult(grant);
        }
    }

    private class CountingHandler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"key\":\"secret-key\"}") });
        }
    }

    private static (ProxyController controller, CountingHandler handler, Mock<KeyManager> keys) Build(CancellationToken aborted = default)
    {
        var keys = new Mock<KeyManager>(null, null);
        keys.Setup(k => k.GetKey("hypixel", 0)).ReturnsAsync("secret-key");
        keys.Setup(k => k.UsedKey("hypixel", "secret-key", 1)).Returns(Task.CompletedTask);
        var handler = new CountingHandler();
        var client = new RestClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") });
        var controller = new ProxyController(keys.Object, client)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestAborted = aborted } }
        };
        return (controller, handler, keys);
    }

    [Test]
    public async Task RefusedRequestGets429WithRetryAfterAndNothingIsSent()
    {
        var (controller, handler, keys) = Build();
        var budget = new FakeBudget(false);
        var result = await controller.Proxy("/v2/skyblock/profile", budget, new RequestLimitOptions());
        var content = (ContentResult)result;
        Assert.That(content.StatusCode, Is.EqualTo(429));
        Assert.That(content.ContentType, Is.EqualTo("application/json"));
        Assert.That(content.Content, Is.EqualTo("{\"success\":false,\"cause\":\"request limit reached, retry later\",\"throttle\":true}"));
        var body = System.Text.Json.JsonDocument.Parse(content.Content).RootElement;
        Assert.That(body.GetProperty("success").GetBoolean(), Is.False);
        Assert.That(body.GetProperty("throttle").GetBoolean(), Is.True);
        Assert.That(controller.Response.Headers["Retry-After"].ToString(), Is.EqualTo("1"));
        Assert.That(handler.Requests, Is.EqualTo(0));
        keys.Verify(k => k.GetKey(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task GrantedRequestIsPassedThroughAndTheKeyIsRedacted()
    {
        var (controller, handler, _) = Build();
        var budget = new FakeBudget(true);
        var result = await controller.Proxy("/v2/skyblock/profile", budget, new RequestLimitOptions());
        var content = (ContentResult)result;
        Assert.That(handler.Requests, Is.EqualTo(1));
        Assert.That(content.StatusCode, Is.Null.Or.EqualTo(200));
        Assert.That(content.Content, Does.Contain("<redacted key>").And.Not.Contain("secret-key"));
    }

    [Test]
    public async Task ProxyUsesTheOtherClassWithItsWaitAndTheAbortToken()
    {
        using var cts = new CancellationTokenSource();
        var (controller, _, _) = Build(cts.Token);
        var budget = new FakeBudget(true);
        await controller.Proxy("x", budget, new RequestLimitOptions { OtherMaxWaitMs = 1234 });
        Assert.That(budget.Asked, Is.EqualTo(RequestClass.Other));
        Assert.That(budget.AskedWait, Is.EqualTo(TimeSpan.FromMilliseconds(1234)));
        Assert.That(budget.AskedToken, Is.EqualTo(cts.Token));
    }
}
