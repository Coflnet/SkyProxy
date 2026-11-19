using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Proxy.Services;

/// <summary>
/// The steps of checking one player. Only the full check detects cancelled auctions
/// (the detection caches the active auctions, a second check shortly after would compare against stale data).
/// </summary>
public class PlayerChecker
{
    private readonly Func<string, Task<IEnumerable<SaveAuction>>> load;
    private readonly Action<IReadOnlyCollection<SaveAuction>, string> produce;
    private readonly Func<string, IReadOnlyCollection<SaveAuction>, string, Task> detectCancelled;

    public PlayerChecker(Func<string, Task<IEnumerable<SaveAuction>>> load,
        Action<IReadOnlyCollection<SaveAuction>, string> produce,
        Func<string, IReadOnlyCollection<SaveAuction>, string, Task> detectCancelled)
    {
        this.load = load;
        this.produce = produce;
        this.detectCancelled = detectCancelled;
    }

    /// <summary>
    /// Loads, produces everything and runs the cancel detection
    /// </summary>
    public async Task<IReadOnlyCollection<SaveAuction>> CheckFully(string playerId, string source)
    {
        var list = await Load(playerId);
        produce(list, source);
        await detectCancelled(playerId, list, source);
        return list;
    }

    /// <summary>
    /// Handlers for follow up checks: no cancel detection, only new auctions are produced
    /// </summary>
    public FollowUpHandlers FollowUpHandlers(Func<Exception, Task> onError)
        => new(async (id, _) => await Load(id), produce, onError);

    private async Task<IReadOnlyCollection<SaveAuction>> Load(string playerId)
    {
        var auctions = await load(playerId);
        return auctions as IReadOnlyCollection<SaveAuction> ?? auctions.ToList();
    }
}
