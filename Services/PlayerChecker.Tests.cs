using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using NUnit.Framework;

namespace Coflnet.Sky.Proxy.Services;

public class PlayerCheckerTests
{
    private int loads;
    private int detections;
    private List<(string[] uuids, string source)> produced = new();

    private PlayerChecker Build()
    {
        loads = 0;
        detections = 0;
        produced = new();
        return new PlayerChecker(
            _ => { loads++; return Task.FromResult<IEnumerable<SaveAuction>>(new[] { new SaveAuction { Uuid = "a" } }); },
            (list, source) => produced.Add((list.Select(a => a.Uuid).ToArray(), source)),
            (_, _, _) => { detections++; return Task.CompletedTask; });
    }

    [Test]
    public async Task FullCheckLoadsProducesAndDetectsCancelled()
    {
        var result = await Build().CheckFully("p", "hint");
        Assert.That(result.Select(a => a.Uuid), Is.EqualTo(new[] { "a" }));
        Assert.That(produced, Is.EqualTo(new[] { (new[] { "a" }, "hint") }));
        Assert.That(detections, Is.EqualTo(1));
    }

    [Test]
    public async Task FollowUpHandlersLoadButNeverDetectCancelled()
    {
        var handlers = Build().FollowUpHandlers(_ => Task.CompletedTask);
        var result = await handlers.Check("p", "listing");
        handlers.Produce(result, "listing");
        Assert.That(loads, Is.EqualTo(1));
        Assert.That(detections, Is.EqualTo(0));
        Assert.That(produced.Count, Is.EqualTo(1));
    }
}
