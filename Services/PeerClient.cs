using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Services
{
    /// <summary>A message going to a terminal on a paired machine.</summary>
    public sealed class PeerOutgoingMessage
    {
        public string FromMachine { get; init; }

        public string FromTerminal { get; init; }

        /// <summary>The terminal's plain name on the paired machine (no <c>@Machine</c>).</summary>
        public string To { get; init; }

        public string Message { get; init; }

        public string Priority { get; init; }
    }

    /// <summary>What happened to a message sent to a paired machine.</summary>
    public sealed class PeerSendOutcome
    {
        /// <summary>The paired machine answered with 2xx.</summary>
        public bool Accepted { get; init; }

        /// <summary>The paired machine confirmed it reached the terminal's live session.</summary>
        public bool Delivered { get; init; }

        public string MessageId { get; init; }

        /// <summary>The HTTP status, or 0 when the machine could not be reached.</summary>
        public int StatusCode { get; init; }

        public string Error { get; init; }
    }

    /// <summary>The terminal names a paired machine reported, or why it could not.</summary>
    public sealed class PeerTerminalsOutcome
    {
        public bool Ok { get; init; }

        public IReadOnlyList<string> Names { get; init; } = Array.Empty<string>();

        public int StatusCode { get; init; }

        public string Error { get; init; }
    }

    /// <summary>One terminal on a paired machine, as list_terminals shows it.</summary>
    public sealed class RemoteTerminalRow
    {
        /// <summary>The address to send to: <c>terminal@Machine</c>.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string Name { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("terminal")]
        public string Terminal { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("machine")]
        public string Machine { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("remote")]
        public bool Remote { get; } = true;
    }

    /// <summary>Terminals on paired machines, and the machines that could not be asked.</summary>
    public sealed class PeerTerminalListing
    {
        public List<RemoteTerminalRow> Remote { get; } = new List<RemoteTerminalRow>();

        public List<string> Unreachable { get; } = new List<string>();
    }

    /// <summary>The outgoing half of cross-machine messages. An interface so the broker can be tested with a fake.</summary>
    public interface IPeerClient
    {
        Task<PeerSendOutcome> SendMessageAsync(PeerRecord peer, byte[] secret, PeerOutgoingMessage message, CancellationToken cancellationToken = default);

        Task<PeerTerminalsOutcome> GetTerminalsAsync(PeerRecord peer, byte[] secret, string fromMachine, TimeSpan timeout, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Sends signed requests to paired machines' gateways (GH #108). One shared HttpClient, a 5 s
    /// timeout, no redirects, and only ever to a <see cref="PeerRecord.BaseUrl"/> the Owner stored.
    /// </summary>
    /// <remarks>
    /// Redirects are off because a redirect would send the signed body somewhere the Owner never
    /// paired with. The request body is serialized once and those exact bytes are both signed and
    /// sent. Errors carry the machine name and status only, never the body or the signature.
    /// </remarks>
    public sealed class PeerClient : IPeerClient
    {
        /// <summary>Largest response body read from a paired machine, in bytes; a bigger one is a failure.</summary>
        public const int MaxResponseBytes = 256 * 1024;

        private static readonly HttpClient Http = CreateHttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });

        private readonly HttpClient _http;

        private readonly Func<DateTimeOffset> _clock;

        public PeerClient()
            : this(() => DateTimeOffset.UtcNow)
        {
        }

        public PeerClient(Func<DateTimeOffset> clock)
            : this(clock, null)
        {
        }

        /// <summary>Test seam: <paramref name="handler"/> replaces the network; null uses the shared client.</summary>
        internal PeerClient(Func<DateTimeOffset> clock, HttpMessageHandler handler)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _http = handler == null ? Http : CreateHttpClient(handler);
        }

        /// <summary>The exact bytes sent for a message: <c>{v, kind: "message", fromMachine, fromTerminal, to, message, priority, ts, nonce}</c>.</summary>
        public static byte[] BuildMessageBody(PeerOutgoingMessage message, long ts, string nonce)
        {
            ArgumentNullException.ThrowIfNull(message);
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                v = 1,
                kind = PeerSigning.MessageKind,
                fromMachine = message.FromMachine,
                fromTerminal = message.FromTerminal,
                to = message.To,
                message = message.Message,
                priority = message.Priority ?? MessageQueueDatabase.MessagePriority.Normal,
                ts,
                nonce,
            });
        }

        /// <summary>The exact bytes sent to ask for terminals: <c>{v, kind: "terminals", fromMachine, ts, nonce}</c>.</summary>
        public static byte[] BuildTerminalsBody(string fromMachine, long ts, string nonce) =>
            JsonSerializer.SerializeToUtf8Bytes(new { v = 1, kind = PeerSigning.TerminalsKind, fromMachine, ts, nonce });

        public async Task<PeerSendOutcome> SendMessageAsync(PeerRecord peer, byte[] secret, PeerOutgoingMessage message, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(peer);
            ArgumentNullException.ThrowIfNull(message);
            if (secret == null)
                return new PeerSendOutcome { Error = $"Paired machine {peer.Name} has no shared secret stored" };

            byte[] body = BuildMessageBody(message, _clock().ToUnixTimeSeconds(), PeerSigning.NewNonce());
            try
            {
                using var response = await PostAsync(peer, PeerSigning.MessagePath, secret, body, cancellationToken).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                    return new PeerSendOutcome { StatusCode = status, Error = DescribeFailure(peer.Name, response.StatusCode, message.To) };

                byte[] responseBody = await ReadCappedAsync(response, cancellationToken).ConfigureAwait(false);
                if (responseBody == null)
                    return new PeerSendOutcome { StatusCode = status, Error = TooLarge(peer.Name) };

                bool delivered = false;
                string id = null;
                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("delivered", out var d) && d.ValueKind == JsonValueKind.True)
                            delivered = true;
                        if (doc.RootElement.TryGetProperty("messageId", out var m) && m.ValueKind == JsonValueKind.String)
                            id = m.GetString();
                    }
                }
                catch (JsonException)
                {
                    // A 2xx with an unreadable body was still accepted; just not known to be delivered.
                }

                return new PeerSendOutcome { Accepted = true, Delivered = delivered, MessageId = id, StatusCode = status };
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is OperationCanceledException)
            {
                return new PeerSendOutcome { Error = $"Paired machine {peer.Name} unreachable" };
            }
        }

        public async Task<PeerTerminalsOutcome> GetTerminalsAsync(PeerRecord peer, byte[] secret, string fromMachine, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (secret == null)
                return new PeerTerminalsOutcome { Error = $"Paired machine {peer.Name} has no shared secret stored" };

            byte[] body = BuildTerminalsBody(fromMachine, _clock().ToUnixTimeSeconds(), PeerSigning.NewNonce());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                using var response = await PostAsync(peer, PeerSigning.TerminalsPath, secret, body, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new PeerTerminalsOutcome { StatusCode = (int)response.StatusCode, Error = DescribeFailure(peer.Name, response.StatusCode, null) };

                byte[] responseBody = await ReadCappedAsync(response, cts.Token).ConfigureAwait(false);
                if (responseBody == null)
                    return new PeerTerminalsOutcome { StatusCode = (int)response.StatusCode, Error = TooLarge(peer.Name) };

                var names = new List<string>();
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in doc.RootElement.EnumerateArray())
                    {
                        if (row.ValueKind == JsonValueKind.Object &&
                            row.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                            PeerInboundProcessor.IsValidTerminalName(n.GetString()))
                        {
                            names.Add(n.GetString());
                        }
                    }
                }
                return new PeerTerminalsOutcome { Ok = true, Names = names, StatusCode = (int)response.StatusCode };
            }
            catch (JsonException)
            {
                return new PeerTerminalsOutcome { Error = $"Paired machine {peer.Name} sent an unreadable terminal list" };
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is OperationCanceledException)
            {
                return new PeerTerminalsOutcome { Error = $"Paired machine {peer.Name} unreachable" };
            }
        }

        private async Task<HttpResponseMessage> PostAsync(PeerRecord peer, string path, byte[] secret, byte[] body, CancellationToken cancellationToken)
        {
            var uri = new Uri(PeerPairingService.NormalizeBaseUrl(peer.BaseUrl) + path, UriKind.Absolute);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
            request.Headers.TryAddWithoutValidation(PeerSigning.SignatureHeader, PeerSigning.ComputeSignature(secret, body));

            // Headers only: the body is read by ReadCappedAsync, so a paired machine (or whatever
            // answers at its address) cannot make this process buffer an unbounded response.
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }

        private static HttpClient CreateHttpClient(HttpMessageHandler handler) => new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = MaxResponseBytes,
        };

        /// <summary>The response body, or null when it is longer than <see cref="MaxResponseBytes"/>.</summary>
        private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                return null;

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new System.IO.MemoryStream();
            byte[] chunk = new byte[8192];
            while (true)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxResponseBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        private static string TooLarge(string machine) =>
            $"Paired machine {machine} sent a response larger than {MaxResponseBytes / 1024} KB; it was not read";

        private static string DescribeFailure(string machine, HttpStatusCode status, string recipient) => status switch
        {
            HttpStatusCode.NotFound when recipient != null =>
                $"Paired machine {machine} has no terminal named {recipient}, or cross-machine messaging is off there (HTTP 404)",
            HttpStatusCode.NotFound =>
                $"Paired machine {machine} answered HTTP 404: cross-machine messaging is off there, or the address is wrong",
            HttpStatusCode.Unauthorized =>
                $"Paired machine {machine} refused the request (HTTP 401): check that both machines hold the same secret, use these machine names, and have clocks within 5 minutes",
            _ => $"Paired machine {machine} answered HTTP {(int)status}",
        };
    }
}
