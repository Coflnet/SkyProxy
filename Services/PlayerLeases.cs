using System;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using RedisRateLimiting;
using StackExchange.Redis;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// Allows one request per player at a time across all instances, one more may wait.
/// </summary>
public class PlayerLeases(IConnectionMultiplexer redis)
{
    /// <summary>
    /// The limiter ignores entries older than a minute, so forgetting them later changes nothing.
    /// </summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Waits for the lease of <paramref name="playerId"/>. Dispose the lease to let the next request go.
    /// </summary>
    public async Task<RateLimitLease> Acquire(string playerId)
    {
        // A limiter wakes up every second until it is disposed, so none is kept per player.
        // The state is in redis and the lease can be released without the limiter.
        await using var limiter = new RedisConcurrencyRateLimiter<string>(playerId, new()
        {
            QueueLimit = 1,
            ConnectionMultiplexerFactory = () => redis,
            PermitLimit = 1,
            TryDequeuePeriod = TimeSpan.FromSeconds(1.0)
        });
        using var timeout = new CancellationTokenSource(MaxWait);
        try
        {
            return await limiter.AcquireAsync(1, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            ForgetLater(playerId);
        }
    }

    private void ForgetLater(string playerId)
    {
        var db = redis.GetDatabase();
        // names used by RedisRateLimiting, which never removes the counters
        var key = $"rl:cc:{{{playerId}}}";
        foreach (var name in new[] { key, key + ":q", key + ":stats" })
            db.KeyExpire(name, Retention, flags: CommandFlags.FireAndForget);
    }
}
