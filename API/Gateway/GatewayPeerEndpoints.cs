using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
        // Static, so it outlives one gateway host: a gateway restart (Multi-Connect OK) keeps the
        // nonces already seen. It does NOT survive a process restart; what bounds replay after one
        // is the 300 s timestamp window (PeerSigning.MaxClockSkewSeconds), so a captured request can
        // only be replayed into a restarted process while its timestamp is still inside that window.
        private static readonly PeerReplayCache Replay = new PeerReplayCache();

        public static void MapMultiRemotePeerEndpoints(this WebApplication app)
        {
            // One processor for the host's lifetime: the broker is a singleton, its pairing service
            // reads settings on every call (so on/off and pairing changes apply at once), and the
            // replay cache is shared above.
            var broker = app.Services.GetRequiredService<MessageBroker>();
            var pairing = broker.PeerPairing;
            if (pairing == null)
            {
                app.MapPost(PeerSigning.MessagePath, NotFound);
                app.MapPost(PeerSigning.TerminalsPath, NotFound);
                return;
            }

            var processor = new PeerInboundProcessor(
                pairing,
                Replay,
                () => DateTimeOffset.UtcNow,
                broker.DeliverFromPeer,
                () => broker.GetTerminals().Select(t => t.Name),
                reason => broker.DebugLogService?.Warning("PeerGateway", reason));

            app.MapPost(PeerSigning.MessagePath, (HttpRequest request) => HandleAsync(request, processor, PeerInboundKind.Message));
            app.MapPost(PeerSigning.TerminalsPath, (HttpRequest request) => HandleAsync(request, processor, PeerInboundKind.Terminals));
        }

        private static IResult NotFound() => Results.Json(new { error = "Not found" }, statusCode: StatusCodes.Status404NotFound);

        private static async Task<IResult> HandleAsync(HttpRequest request, PeerInboundProcessor processor, PeerInboundKind kind)
        {
            var result = await processor.ProcessAsync(
                kind,
                request.Body,
                request.ContentLength,
                request.Headers[PeerSigning.SignatureHeader].FirstOrDefault(),
                request.HttpContext.RequestAborted).ConfigureAwait(false);

            return Results.Json(result.Body, statusCode: result.StatusCode);
        }
    }
}
