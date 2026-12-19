using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Services
{
    /// <summary>Which signed peer route a request arrived on.</summary>
    public enum PeerInboundKind
    {
        Message,
        Terminals,
    }

    /// <summary>The HTTP answer for a peer request: a status and a JSON-serializable body.</summary>
    public sealed class PeerInboundResult
    {
        public int StatusCode { get; init; }

        public object Body { get; init; }
    }

    /// <summary>
    /// Everything the gateway's two peer routes do, apart from HTTP plumbing (GH #108), so each
    /// rule is testable without a live host. The order of checks is the security design and
    /// must not be rearranged: off → 404; body over 64 KB → 413; not JSON → 400; <c>v</c> not 1
    /// → 400; unknown machine → 401; bad signature → 401; <c>kind</c> not this route's → 401;
    /// timestamp outside the window → 401; nonce seen before → 401; then act.
    /// </summary>
    /// <remarks>
    /// <para>Every 401 has the same body, so a caller learns nothing about which check failed. The
    /// reason goes to the log with the machine name only — never the body, the signature or the
    /// secret.</para>
    /// <para>A message is delivered as an agent message from <c>terminal@Machine</c>. It is never the
    /// Owner speaking, whatever the sending terminal calls itself: the <c>@</c> in the sender name
    /// is what keeps it from matching any local identity.</para>
    /// </remarks>
    public sealed class PeerInboundProcessor
    {
        /// <summary>Largest request body accepted, in bytes.</summary>
        public const int MaxBodyBytes = 64 * 1024;

        private static readonly Regex TerminalNameShape = new Regex(@"\A[A-Za-z0-9 _.-]{1,64}\z", RegexOptions.CultureInvariant);

        private static readonly HashSet<string> Priorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            MessageQueueDatabase.MessagePriority.Low,
            MessageQueueDatabase.MessagePriority.Normal,
            MessageQueueDatabase.MessagePriority.High,
            MessageQueueDatabase.MessagePriority.Critical,
        };

        private static readonly object Unauthorized = new { error = "Unauthorized" };

        private readonly PeerPairingService _pairing;
        private readonly PeerReplayCache _replay;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<string, string, string, string, Task<SendResult>> _deliver;
        private readonly Func<IEnumerable<string>> _localTerminalNames;
        private readonly Action<string> _logRejection;

        /// <param name="pairing">Paired machines and the on/off switch.</param>
        /// <param name="replay">Nonce cache; must outlive a single request.</param>
        /// <param name="clock">Current time (injected for tests).</param>
        /// <param name="deliver">Local delivery: (fromDisplay, to, message, priority).</param>
        /// <param name="localTerminalNames">Names of the terminals this machine lists.</param>
        /// <param name="logRejection">Receives a reason and machine name for each refused request.</param>
        public PeerInboundProcessor(
            PeerPairingService pairing,
            PeerReplayCache replay,
            Func<DateTimeOffset> clock,
            Func<string, string, string, string, Task<SendResult>> deliver,
            Func<IEnumerable<string>> localTerminalNames,
            Action<string> logRejection = null)
        {
            _pairing = pairing ?? throw new ArgumentNullException(nameof(pairing));
            _replay = replay ?? throw new ArgumentNullException(nameof(replay));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
            _localTerminalNames = localTerminalNames ?? throw new ArgumentNullException(nameof(localTerminalNames));
            _logRejection = logRejection ?? (_ => { });
        }

        /// <summary>A sending terminal's name: 1 to 64 of letters, digits, space, '_', '.', '-'.</summary>
        public static bool IsValidTerminalName(string name) => !string.IsNullOrEmpty(name) && TerminalNameShape.IsMatch(name);

        public async Task<PeerInboundResult> ProcessAsync(PeerInboundKind kind, Stream body, long? contentLength, string signatureHeader, CancellationToken cancellationToken = default)
        {
            if (!_pairing.IsEnabled)
                return Result(404, new { error = "Not found" });

            if (contentLength > MaxBodyBytes)
                return Reject(413, "body too large", null, new { error = "Request body too large" });

            byte[] raw = await ReadCappedAsync(body, cancellationToken).ConfigureAwait(false);
            if (raw == null)
                return Reject(413, "body too large", null, new { error = "Request body too large" });

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(raw);
            }
            catch (JsonException)
            {
                return Reject(400, "invalid JSON", null, new { error = "Invalid JSON" });
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Reject(400, "body is not an object", null, new { error = "Invalid request" });

                if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != 1)
                    return Reject(400, "unsupported version", null, new { error = "Unsupported version" });

                string fromMachine = GetString(root, "fromMachine");
                PeerRecord peer = PeerPairingService.IsValidName(fromMachine) ? _pairing.FindPeer(fromMachine) : null;
                if (peer == null)
                    return Reject(401, "unknown machine", null, Unauthorized);

                byte[] secret = _pairing.GetSecret(peer.Name);
                if (secret == null || !PeerSigning.VerifySignature(secret, raw, signatureHeader))
                    return Reject(401, "bad signature", peer.Name, Unauthorized);

                // The signed body names the route it was signed for. Checked before the nonce is
                // recorded, so a body posted to the wrong route does not use up its nonce.
                string expectedKind = kind == PeerInboundKind.Terminals ? PeerSigning.TerminalsKind : PeerSigning.MessageKind;
                if (!string.Equals(GetString(root, "kind"), expectedKind, StringComparison.Ordinal))
                    return Reject(401, "body signed for another route", peer.Name, Unauthorized);

                var now = _clock();
                if (!root.TryGetProperty("ts", out var tsEl) || tsEl.ValueKind != JsonValueKind.Number ||
                    !tsEl.TryGetInt64(out long ts) || !PeerSigning.IsWithinWindow(ts, now))
                    return Reject(401, "timestamp outside window", peer.Name, Unauthorized);

                string nonce = GetString(root, "nonce");
                if (!PeerSigning.IsValidNonce(nonce) || !_replay.TryRecord(peer.Name, nonce, now))
                    return Reject(401, "replayed or invalid nonce", peer.Name, Unauthorized);

                return kind == PeerInboundKind.Terminals
                    ? ListTerminals()
                    : await DeliverAsync(root, peer).ConfigureAwait(false);
            }
        }

        private PeerInboundResult ListTerminals()
        {
            var rows = _localTerminalNames()
                .Where(IsValidTerminalName) // a name the other side could not address is not sent at all
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => new { name = n })
                .ToList();
            return Result(200, rows);
        }

        private async Task<PeerInboundResult> DeliverAsync(JsonElement root, PeerRecord peer)
        {
            string fromTerminal = GetString(root, "fromTerminal");
            if (!IsValidTerminalName(fromTerminal))
                return Reject(400, "invalid sender name", peer.Name, new { error = "Invalid fromTerminal" });

            string to = GetString(root, "to");
            if (string.IsNullOrWhiteSpace(to) || to.Contains('@', StringComparison.Ordinal))
                return Reject(400, "recipient is not a plain local name", peer.Name, new { error = "'to' must be a plain local terminal name" });

            string message = GetString(root, "message");
            if (string.IsNullOrWhiteSpace(message))
                return Reject(400, "empty message", peer.Name, new { error = "Message body is empty" });

            string priority = GetString(root, "priority");
            if (priority == null || !Priorities.Contains(priority))
                priority = MessageQueueDatabase.MessagePriority.Normal;
            else
                priority = priority.ToLowerInvariant();

            var result = await _deliver($"{fromTerminal}@{peer.Name}", to, message, priority).ConfigureAwait(false);
            if (result == null || !result.Success)
            {
                _logRejection($"message from {peer.Name} not delivered: recipient not found or delivery refused");
                return Result(404, new { error = "recipient not found" });
            }

            return Result(200, new { success = true, delivered = result.Delivered, messageId = result.MessageId });
        }

        private PeerInboundResult Reject(int status, string reason, string peerName, object body)
        {
            _logRejection(peerName == null ? $"rejected ({status}): {reason}" : $"rejected ({status}) from {peerName}: {reason}");
            return Result(status, body);
        }

        private static PeerInboundResult Result(int status, object body) => new PeerInboundResult { StatusCode = status, Body = body };

        private static string GetString(JsonElement root, string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        /// <summary>Reads at most <see cref="MaxBodyBytes"/>; null when the body is longer.</summary>
        private static async Task<byte[]> ReadCappedAsync(Stream body, CancellationToken cancellationToken)
        {
            if (body == null)
                return Array.Empty<byte>();

            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            while (true)
            {
                int read = await body.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxBodyBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }
}
