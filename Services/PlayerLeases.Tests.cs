using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.Proxy.Services;

public class PlayerLeasesTests
{
    private const string Player = "069a79f444e94726a5befca90e38aaf5";
    private const string Key = "rl:cc:{" + Player + "}";
    private Mock<IDatabase> db;
    private PlayerLeases leases;
    private Mock<IConnectionMultiplexer> redis;

    [SetUp]
    public void Setup()
    {
        db = new Mock<IDatabase>();
        redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
        leases = new PlayerLeases(redis.Object);
        Answer(Reply(allowed: true));
    }

    [Test]
    public async Task KeepsNoTimerPerPlayer()
    {
        var before = Timer.ActiveCount;
        for (var i = 0; i < 200; i++)
            using (await leases.Acquire("player" + i)) { }
        Assert.That(Timer.ActiveCount - before, Is.LessThan(50));
    }

    [Test]
    public async Task LeaseIsReleasedInRedis()
    {
        var lease = await leases.Acquire(Player);
        Assert.That(lease.IsAcquired, Is.True);
        db.Verify(d => d.SortedSetRemoveAsync(Key, It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()), Times.Never);
        lease.Dispose();
        db.Verify(d => d.SortedSetRemoveAsync(Key, It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()), Times.Once);
    }

    [Test]
    public async Task RedisForgetsThePlayer()
    {
        using var lease = await leases.Acquire(Player);
        foreach (var name in new[] { Key, Key + ":q", Key + ":stats" })
            Assert.That(Expired(name), Is.True, name);
    }

    [Test]
    public async Task WaitingRequestGetsTheLeaseLater()
    {
        Answer(Reply(queued: true), Reply(), Reply(allowed: true));
        using var lease = await leases.Acquire(Player);
        Assert.That(lease.IsAcquired, Is.True);
    }

    [Test]
    public void GivingUpFreesTheWaitingPlace()
    {
        Answer(Reply(queued: true), Reply());
        var impatient = new PlayerLeases(redis.Object, TimeSpan.FromMilliseconds(50));
        Assert.That(async () => await impatient.Acquire(Player), Throws.InstanceOf<OperationCanceledException>());
        db.Verify(d => d.KeyDelete((RedisKey)(Key + ":q"), CommandFlags.FireAndForget), Times.Once);
    }

    [Test]
    public async Task FullQueueIsRefused()
    {
        Answer(Reply());
        using var lease = await leases.Acquire(Player);
        Assert.That(lease.IsAcquired, Is.False);
    }

    private bool Expired(string name) => db.Invocations.Any(i => i.Method.Name == nameof(IDatabase.KeyExpire)
        && i.Arguments[0].Equals((RedisKey)name) && i.Arguments[1].Equals(PlayerLeases.Retention));

    private void Answer(params RedisResult[] replies)
    {
        var queue = new Queue<RedisResult>(replies);
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => queue.Count > 1 ? queue.Dequeue() : queue.Peek());
    }

    private static RedisResult Reply(bool allowed = false, bool queued = false) =>
        RedisResult.Create(new RedisValue[] { allowed, 0, queued, 0 });
}
