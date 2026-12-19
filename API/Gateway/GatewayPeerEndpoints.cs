using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Gateway
{
    /// <summary>
    /// The two routes a paired MultiTerminal calls (GH #108): <c>POST /api/peer/message</c> and
    /// <c>POST /api/peer/terminals</c>. Both are on <see cref="SessionAuthMiddleware"/>'s public list
    /// because a paired machine has no phone-login session; each request instead carries an
    /// HMAC signature over its body, a timestamp and a nonce, all checked by
    /// <see cref="PeerInboundProcessor"/>. When cross-machine messaging is off both answer 404.
    /// </summary>
    public static class GatewayPeerEndpoints
    {
        public const string MessagePath = "/api/peer/message";
        public const string TerminalsPath = "/api/peer/terminals";

        // Process lifetime, not host lifetime: a gateway restart (Multi-Connect OK) must not forget
        // the nonces already seen, or every request from the last ten minutes could be replayed.
        private static readonly PeerReplayCache Replay = new PeerReplayCache();

        public static void MapMultiRemotePeerEndpoints(this WebApplication app)
        {
            app.MapPost(MessagePath, (HttpContext context, MessageBroker broker) => HandleAsync(context, broker, PeerInboundKind.Message));
            app.MapPost(TerminalsPath, (HttpContext context, MessageBroker broker) => HandleAsync(context, broker, PeerInboundKind.Terminals));
        }

        private static async System.Threading.Tasks.Task<IResult> HandleAsync(HttpContext context, MessageBroker broker, PeerInboundKind kind)
        {
            var pairing = broker.PeerPairing;
            if (pairing == null)
                return Results.Json(new { error = "Not found" }, statusCode: StatusCodes.Status404NotFound);

            var processor = new PeerInboundProcessor(
                pairing,
                Replay,
                () => DateTimeOffset.UtcNow,
                broker.DeliverFromPeer,
                () => broker.GetTerminals().Select(t => t.Name),
                reason => broker.DebugLogService?.Warning("PeerGateway", reason));

            var result = await processor.ProcessAsync(
                kind,
                context.Request.Body,
                context.Request.ContentLength,
                context.Request.Headers[PeerSigning.SignatureHeader].FirstOrDefault(),
                context.RequestAborted).ConfigureAwait(false);

            return Results.Json(result.Body, statusCode: result.StatusCode);
        }
    }
}
