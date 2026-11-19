using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Sky.Proxy.Services;
using RestSharp;
using Coflnet.Sky.Core;
using System.Collections.Generic;
using Coflnet.Sky.Updater;
using System.Linq;
using Microsoft.Extensions.Logging;
using System;

namespace Coflnet.Sky.Proxy.Controllers
{
    /// <summary>
    /// Proxy requests to hypixel
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    public class ProxyController : ControllerBase
    {
        private static Prometheus.Counter playerUuidAhRequests = Prometheus.Metrics.CreateCounter("sky_proxy_player_auctions_load", "The count of player which auctions were loaded");
        private readonly RestClient restClient;
        private readonly KeyManager keyManager;

        /// <summary>
        /// 
        /// </summary>
        /// <param name="keyManager"></param>
        public ProxyController(KeyManager keyManager) : this(keyManager, new RestClient("https://api.hypixel.net"))
        {
        }

        internal ProxyController(KeyManager keyManager, RestClient restClient)
        {
            this.keyManager = keyManager;
            this.restClient = restClient;
        }

        /// <summary>
        /// Proxy the path to hypixel using the assigned key (no key required)
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("hypixel")]
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK, "application/json")]
        public async Task<ActionResult> Proxy(string path, [FromServices] RequestBudget budget, [FromServices] RequestLimitOptions limits)
        {
            if (!await budget.Acquire(RequestClass.Other, limits.OtherMaxWait, HttpContext.RequestAborted))
            {
                ProxiedRequestMetrics.Count(path, "limited");
                return TooManyRequests();
            }
            var request = new RestRequest(path, Method.Get);
            var key = await keyManager.GetKey("hypixel");
            request.AddQueryParameter("key", key);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var response = await restClient.ExecuteAsync(request);
            ProxiedRequestMetrics.Observe(timer.Elapsed);
            ProxiedRequestMetrics.Count(path, ProxiedRequestMetrics.StatusLabel(response.StatusCode));
            await keyManager.UsedKey("hypixel", key);
            if (response.Content == null)
                return NoResponse();
            return Content(response.Content.Replace(key, "<redacted key>"), "application/json");
        }

        private ActionResult NoResponse()
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status502BadGateway,
                ContentType = "application/json",
                Content = "{\"success\":false,\"cause\":\"no response from the api\"}"
            };
        }

        private ActionResult TooManyRequests()
        {
            Response.Headers["Retry-After"] = "1";
            return new ContentResult
            {
                StatusCode = StatusCodes.Status429TooManyRequests,
                ContentType = "application/json",
                Content = "{\"success\":false,\"cause\":\"request limit reached, retry later\",\"throttle\":true}"
            };
        }

        /// <summary>
        /// Load the auctions of a player
        /// </summary>
        /// <param name="playerUuid"></param>
        /// <param name="missingChecker"></param>
        /// <param name="backgroundService"></param>
        /// <param name="budget"></param>
        /// <param name="limits"></param>
        /// <param name="maxAgeSeconds">prefilter auctions to end in the future or less than x seconds ago, 0 is no limit (default)</param>
        /// <param name="hintOwner">Identifer for whoever provided the hint</param>
        /// <returns></returns>
        [HttpGet]
        [Route("hypixel/ah/player/{playerUuid}")]
        public async Task<IEnumerable<SaveAuction>> ProxyPlayerAh(string playerUuid, [FromServices] MissingChecker missingChecker, [FromServices] HypixelBackgroundService backgroundService, [FromServices] RequestBudget budget, [FromServices] RequestLimitOptions limits, int maxAgeSeconds = 0, string hintOwner = "xReborn")
        {
            using var lease = await backgroundService.GetLeaseFor(playerUuid);
            if(!lease.IsAcquired)
                return new List<SaveAuction>();
            if (!await budget.Acquire(RequestClass.Hint, limits.HintMaxWait, HttpContext.RequestAborted))
                return new List<SaveAuction>();
            // count the key use only for requests that are sent
            var key = await keyManager.GetKey("hypixel", 1);
            var auctions = await missingChecker.GetAuctionOfPlayer(playerUuid, key);
            var minEnd = System.DateTime.UtcNow - System.TimeSpan.FromSeconds(maxAgeSeconds);
            if (maxAgeSeconds == 0)
                minEnd = new System.DateTime(2019, 1, 1);
            playerUuidAhRequests.Inc();

            missingChecker.ProduceAuctions(backgroundService.AuctionProducer, new("pre-api", hintOwner), auctions);
            await Task.Delay(5000);

            return auctions.Where(a => a.End > minEnd);
        }

        /// <summary>
        /// Can proxy anything
        /// </summary>
        [HttpGet]
        [Route("hypixel/status")]
        public async Task<ActionResult> CanyProxy()
        {
            try
            {
                await keyManager.GetKey("hypixel");
            }
            catch (System.Exception)
            {
                return StatusCode(503);
            }
            return Ok();
        }
    }
}
