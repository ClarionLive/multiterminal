using System;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.MCPServer.Services;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/messaging")]
    public class MessagingController : ControllerBase
    {
        private readonly MessageBroker _broker;
        private readonly MessagingCredentialStore _credentials;

        public MessagingController(MessageBroker broker, MessagingCredentialStore credentials)
        {
            _broker = broker;
            _credentials = credentials;
        }

        /// <summary>
        /// Register a terminal with the messaging system
        /// </summary>
        [HttpPost("register")]
        public IActionResult RegisterTerminal([FromBody] RegisterTerminalRequest request)
        {
            var result = _broker.RegisterTerminal(
                request.Name, request.DocId, channelPort: request.ChannelPort, nonce: request.Nonce, ownerPid: request.OwnerPid,
                receivedTimestamp: RequestReceivedStamp.Get(HttpContext));
            if (!result.Success)
                return Problem(detail: result.Error, statusCode: 400);

            return Ok(new { terminalId = result.TerminalId });
        }

        /// <summary>
        /// Resolve the agent name registered for a given Claude Code process id, so a channel server
        /// that started with no identity can discover the name its own session has since claimed
        /// (task c9285d2a). Returns 404 while nothing has claimed one, which is the normal state for
        /// a session that is simply not part of MultiTerminal.
        /// </summary>
        /// <remarks>
        /// Discloses only a NAME, which <c>GET /api/messaging/terminals</c> already lists in full, so
        /// this adds no new disclosure. It deliberately does NOT return the launch nonce: that is a
        /// secret, and handing it to anything that can guess a pid would turn proof-of-origin into a
        /// bearer token — the exact collapse TerminalInfo.LaunchNonce is JsonIgnore'd to prevent.
        /// </remarks>
        [HttpGet("channel-identity")]
        public IActionResult GetChannelIdentity([FromQuery] int ppid, [FromQuery] string socketHash = null)
        {
            if (ppid <= 0)
                return BadRequest(new { error = "ppid must be a positive process id." });

            string name = _broker.GetTerminalNameByOwnerPid(ppid);
            if (string.IsNullOrEmpty(name))
                return NotFound();

            // nativeRoute (ticket 587152ca): whether MT holds this name's native messaging ingress. A yes/no,
            // never the socket or token. The session's MCP server re-posts its credentials when it reads false,
            // so a pane whose startup post never landed (Vela-2, 2026-11-30) heals instead of being reached
            // only through the inbox file all day.
            return Ok(new { name, nativeRoute = HoldsRouteFor(name, socketHash) });
        }

        /// <summary>
        /// Whether MT holds a native route for <paramref name="name"/> that belongs to the asking session (ticket
        /// 6f0eb09f). With a <paramref name="socketHash"/> (lower-case hex SHA-256 of the asker's own socket path),
        /// a stored credential for a DIFFERENT socket counts as none: it is stale or another session's, and the
        /// asker's MCP server then re-posts its own, replacing it. Without one (an older MCP server) any stored
        /// credential counts, as before. Compares hashes only; the stored socket and token never leave.
        /// </summary>
        private bool HoldsRouteFor(string name, string socketHash)
        {
            if (!_credentials.TryGet(name, out MessagingCredential stored) || stored == null) return false;
            if (string.IsNullOrEmpty(socketHash)) return true;
            string storedHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stored.Socket ?? string.Empty)));
            return string.Equals(storedHash, socketHash.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Send a message to another terminal
        /// </summary>
        [HttpPost("send")]
        public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest request)
        {
            InferRemoteModeFromSource();
            var result = await _broker.SendMessage(request.FromTerminalId, request.To, request.Message, request.Priority);
            return Ok(result);
        }

        /// <summary>
        /// Broadcast a message to all terminals
        /// </summary>
        [HttpPost("broadcast")]
        public async Task<IActionResult> Broadcast([FromBody] BroadcastRequest request)
        {
            InferRemoteModeFromSource();
            var result = await _broker.Broadcast(request.FromTerminalId, request.Message);
            return Ok(result);
        }

        // X-Source header presence-inference. The signal must be EXPLICIT so ambient
        // traffic (MCP tools, hook pings, cross-agent chatter) doesn't thrash the flag.
        //   X-Source: phone    → user is at phone → remote mode on
        //   X-Source: desktop  → user is at desk  → remote mode off
        //   absent / other     → no signal → leave state unchanged
        // Short-circuits when the inferred value already matches current state — avoids
        // rewriting settings.txt on every HTTP hit and keeps the audit log meaningful.
        private void InferRemoteModeFromSource()
        {
            if (!Request.Headers.TryGetValue("X-Source", out var v)) return;
            var src = v.ToString();

            bool intended;
            if (string.Equals(src, "phone", StringComparison.OrdinalIgnoreCase))
                intended = true;
            else if (string.Equals(src, "desktop", StringComparison.OrdinalIgnoreCase))
            {
                // fa1101db R2a — stamp desktop activity BEFORE the idempotent short-circuit so the
                // idle watcher's clock stays fresh even when remote mode is already off.
                _broker.RecordDesktopActivity();
                intended = false;
            }
            else
                return;

            if (intended == _broker.IsRemoteMode) return;

            var callerIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            _broker.DebugLogService?.Info("RemoteMode",
                $"{(intended ? "desktop→phone" : "phone→desktop")} (X-Source={src}, caller={callerIp})");
            _broker.SetRemoteMode(intended);
        }

        /// <summary>
        /// Get pending messages for a terminal
        /// </summary>
        [HttpGet("messages/{terminalId}")]
        public IActionResult GetMessages(string terminalId)
        {
            var messages = _broker.GetMessages(terminalId);
            return Ok(messages);
        }

        /// <summary>
        /// List all registered terminals. By default the response is the bare array it has always
        /// been. With <c>?includeRemote=true</c> it is <c>{ terminals, remote, unreachable }</c>:
        /// <c>terminals</c> is that same array, <c>remote</c> lists terminals on paired machines as
        /// <c>{ name: "X@Machine", terminal, machine, remote: true }</c> (GH #108), and
        /// <c>unreachable</c> names paired machines that did not answer within 2 s. Opt-in so no
        /// existing caller of the array sees a different shape.
        /// </summary>
        [HttpGet("terminals")]
        public async Task<IActionResult> ListTerminals([FromQuery] bool includeRemote = false)
        {
            var terminals = _broker.GetTerminals();
            if (!includeRemote)
                return Ok(terminals);

            var listing = await _broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            return Ok(new { terminals, remote = listing.Remote, unreachable = listing.Unreachable });
        }

        /// <summary>
        /// Disconnect a terminal by name (used by session-end hooks)
        /// </summary>
        [HttpPost("disconnect")]
        public IActionResult DisconnectTerminal([FromBody] DisconnectTerminalRequest request)
        {
            if (string.IsNullOrEmpty(request?.Name))
                return Problem(detail: "Name is required", statusCode: 400);

            // A session's ingress credential dies with the session, and the broker's teardown is what
            // clears it: DisconnectTerminalByName snapshots the credential under _registrationLock and
            // compare-and-clears it only when no live row still carries the name. This action used to
            // clear by name unconditionally BEFORE that call (0ff1b520 item 3), which cut the ingress
            // of a live same-name session whenever any one of them disconnected, and cleared a
            // credential a new session had just stored. Removed by ticket 9a731cda item 4; there is
            // one clear, and it is the guarded one.
            _broker.DisconnectTerminalByName(request.Name);
            return Ok(new { name = request.Name });
        }

        /// <summary>
        /// Records a terminal's Claude Code cross-session messaging ingress, posted by the
        /// SessionStart hook (ticket 0ff1b520, item 3).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The body carries a CREDENTIAL. It is held in memory only and never persisted — see
        /// <see cref="MessagingCredentialStore"/> for why persisting it would be strictly worse than
        /// useless. The response deliberately echoes nothing back but the name and a boolean: a
        /// handler that returns what it just stored is the easiest way for a secret to end up in a
        /// client log nobody was thinking about.
        /// </para>
        /// <para>
        /// Format validation is intentionally minimal here because the hook already refuses malformed
        /// values at the source, where the environment is visible. This end checks only that the
        /// fields are present, so that a future non-hook caller cannot store blanks.
        /// </para>
        /// <para>
        /// ORIGIN is checked (ticket 9a731cda item 3), by the broker, against the connected row that
        /// holds the name: 409 when no live row holds it, when a pid-held row's owner pid is not
        /// presented, or when a nonce-held row gets a different nonce. See
        /// <see cref="MessageBroker.TryStoreMessagingCredentials"/> for the rules. Refusals are
        /// logged by name and verdict only, never with the body.
        /// </para>
        /// </remarks>
        /// <summary>
        /// A caller-supplied name as it may appear in a log line: control characters out, at most 64 characters
        /// (ticket 587152ca security review), so a refused post cannot forge extra log lines.
        /// </summary>
        private static string LogSafeName(string name)
        {
            string clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray());
            return clean.Length > 64 ? clean.Substring(0, 64) + "…" : clean;
        }

        [HttpPost("credentials")]
        public IActionResult StoreMessagingCredentials([FromBody] StoreMessagingCredentialsRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Name))
                return Problem(detail: "Name is required", statusCode: 400);
            if (string.IsNullOrWhiteSpace(request.Socket) || string.IsNullOrWhiteSpace(request.Token))
                return Problem(detail: "Socket and token are required", statusCode: 400);

            CredentialPostVerdict verdict = _broker.TryStoreMessagingCredentials(
                _credentials, request.Name, request.SessionId, request.Socket, request.Token, request.OwnerPid, request.Nonce);

            if (verdict != CredentialPostVerdict.Accepted)
            {
                _broker.DebugLogService?.Warning("MessagingController",
                    $"Credential post for '{LogSafeName(request.Name)}' refused: {verdict}. ticket 9a731cda");
            }

            switch (verdict)
            {
                case CredentialPostVerdict.Accepted:
                    break;
                case CredentialPostVerdict.NotConnected:
                    return Problem(detail: $"'{request.Name}' is not registered as a connected terminal", statusCode: 409);
                case CredentialPostVerdict.OwnerPidMismatch:
                    return Problem(detail: "Credentials must come from the terminal's owning process", statusCode: 409);
                case CredentialPostVerdict.NonceMismatch:
                    return Problem(detail: "Launch nonce does not match the terminal holding this name", statusCode: 409);
                default:
                    return Problem(detail: "Credentials could not be stored", statusCode: 400);
            }

            // Ticket 587152ca: an accepted post was silent, so "did this pane's credentials ever arrive?" had no
            // answer in the log. The name and which proofs came with it; never the socket, token or nonce value.
            _broker.DebugLogService?.Info("MessagingController",
                $"Native credentials stored for '{LogSafeName(request.Name)}' (ownerPid {(request.OwnerPid != null ? "sent" : "absent")}, nonce {(string.IsNullOrEmpty(request.Nonce) ? "absent" : "sent")}).");

            // Item 15: the name only, never the body. See MessageBroker.MessagingCredentialsStored.
            _broker.NotifyMessagingCredentialsStored(request.Name);

            return Ok(new { name = request.Name, stored = true });
        }

        /// <summary>
        /// Upload a batch of images for use in chat messages. Returns a batch ID
        /// that can be referenced in the message text as [ref:batchId].
        /// </summary>
        [HttpPost("images")]
        public IActionResult UploadMessageImages([FromBody] UploadMessageImagesRequest request)
        {
            if (request?.Images == null || request.Images.Count == 0)
                return Problem(detail: "At least one image is required.", statusCode: 400);

            if (request.Images.Count > 10)
                return Problem(detail: "Maximum 10 images per batch.", statusCode: 400);

            var inputs = new List<MessageImageInput>();
            foreach (var img in request.Images)
            {
                if (string.IsNullOrEmpty(img.Base64Data))
                    return Problem(detail: $"Image '{img.FileName}' has no data.", statusCode: 400);

                if (string.IsNullOrEmpty(img.MimeType) || !img.MimeType.StartsWith("image/"))
                    return Problem(detail: $"Invalid MIME type for '{img.FileName}': {img.MimeType}", statusCode: 400);

                inputs.Add(new MessageImageInput
                {
                    FileName = img.FileName ?? "image",
                    MimeType = img.MimeType,
                    Base64Data = img.Base64Data,
                    FileSizeBytes = img.Base64Data.Length * 3 / 4 // approximate decoded size
                });
            }

            var batchId = _broker.SaveMessageImages(inputs);
            return Ok(new { batchId, imageCount = inputs.Count });
        }

        /// <summary>
        /// Retrieve all images in a batch by batch ID.
        /// </summary>
        [HttpGet("images/{batchId}")]
        public IActionResult GetMessageImages(string batchId)
        {
            var images = _broker.GetMessageImages(batchId);
            if (images == null || images.Count == 0)
                return Problem(detail: $"No images found for batch '{batchId}'.", statusCode: 404);

            return Ok(images.Select(i => new
            {
                i.Id,
                i.BatchId,
                i.FileName,
                i.MimeType,
                i.Base64Data,
                i.FileSizeBytes,
                i.CreatedAt
            }));
        }
    }

    // Request models
    public class RegisterTerminalRequest
    {
        public string Name { get; set; }
        public string DocId { get; set; }
        /// <summary>
        /// HTTP port for this terminal's Claude Code Channel server.
        /// When provided, messages are delivered via channel instead of inbox files.
        /// </summary>
        public int? ChannelPort { get; set; }
        /// <summary>
        /// Per-launch proof-of-origin nonce (task fd3437e6), echoed by the child from its
        /// MULTITERMINAL_LAUNCH_NONCE env var. Required to adopt an "Unassigned" placeholder;
        /// null/absent for legacy clients (broker fails open on an unseeded placeholder).
        /// </summary>
        public string Nonce { get; set; }

        /// <summary>
        /// PID of the Claude Code process this registration came from (task c9285d2a), sent as
        /// process.ppid by the MCP server and the channel server — siblings under one claude.exe.
        /// It is what lets an ADOPTED terminal (one MT never launched, and which therefore has no
        /// launch nonce) prove that its two processes belong to the same session. Null/absent for
        /// every other client; the broker simply has no pid proof to check in that case.
        /// </summary>
        public int? OwnerPid { get; set; }
    }

    public class SendMessageRequest
    {
        public string FromTerminalId { get; set; }
        public string To { get; set; }
        public string Message { get; set; }
        /// <summary>
        /// Message priority: "low", "normal" (default), "high", "critical".
        /// </summary>
        public string Priority { get; set; }
    }

    public class BroadcastRequest
    {
        public string FromTerminalId { get; set; }
        public string Message { get; set; }
    }

    public class DisconnectTerminalRequest
    {
        public string Name { get; set; }
    }

    /// <summary>
    /// Body of <c>POST /api/messaging/credentials</c> (ticket 0ff1b520, item 3).
    /// <see cref="Token"/> is a credential — do not log this object, and do not echo it back.
    /// </summary>
    public class StoreMessagingCredentialsRequest
    {
        public string Name { get; set; }

        public string SessionId { get; set; }

        public string Socket { get; set; }

        public string Token { get; set; }

        /// <summary>
        /// PID of the Claude Code process posting (ticket 9a731cda item 3). Required, and must match,
        /// when the terminal holding the name is pid-held (bound owner pid, no launch nonce). Ignored
        /// for other rows.
        /// </summary>
        public int? OwnerPid { get; set; }

        /// <summary>
        /// The session's launch nonce (ticket 9a731cda item 3). When present it must match a
        /// nonce-held row's nonce. Omitting it is accepted for now so the deployed SessionStart hook,
        /// which sends none, keeps working; ticket c032a177 section D closes that.
        /// </summary>
        public string Nonce { get; set; }
    }

    public class UploadMessageImagesRequest
    {
        public List<MessageImageUpload> Images { get; set; }
    }

    public class MessageImageUpload
    {
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public string Base64Data { get; set; }
    }
}
