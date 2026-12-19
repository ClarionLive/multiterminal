using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MultiTerminal.API.Gateway;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The receive side of cross-machine messages (GH #108), without a host: the order of checks
    /// in <see cref="PeerInboundProcessor"/> and what reaches local delivery. Settings live in a
    /// temp folder, never the developer's real settings.txt.
    /// </summary>
    public sealed class PeerInboundProcessorTests : IDisposable
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private readonly string _dir;
        private readonly PeerPairingService _pairing;
        private readonly string _secretB64 = PeerPairingService.GenerateSecret();
        private readonly List<(string From, string To, string Message, string Priority)> _delivered = new();
        private readonly List<string> _log = new();
        private readonly PeerInboundProcessor _processor;

        public PeerInboundProcessorTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "mt_peer_in_" + Guid.NewGuid().ToString("N"));
            _pairing = new PeerPairingService(new SettingsService(_dir));
            _pairing.SetEnabled(true);
            _pairing.SavePeer("LAPTOP", "https://laptop.example.ts.net", _secretB64);

            _processor = new PeerInboundProcessor(
                _pairing,
                new PeerReplayCache(),
                () => Now,
                (from, to, msg, pri) =>
                {
                    _delivered.Add((from, to, msg, pri));
                    bool known = string.Equals(to, "Alice", StringComparison.OrdinalIgnoreCase);
                    return Task.FromResult(known
                        ? new SendResult { Success = true, Delivered = true, MessageId = "42" }
                        : new SendResult { Success = false, Error = "Recipient terminal not found: " + to });
                },
                () => new[] { "Alice", "Bob", "Odd<name>", "Line\n" },
                _log.Add);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private byte[] Secret => Convert.FromBase64String(_secretB64);

        private static byte[] MessageBody(string to = "Alice", string fromMachine = "LAPTOP", string fromTerminal = "Carol", long? ts = null, string nonce = null) =>
            PeerClient.BuildMessageBody(
                new PeerOutgoingMessage { FromMachine = fromMachine, FromTerminal = fromTerminal, To = to, Message = "hello", Priority = "high" },
                ts ?? Now.ToUnixTimeSeconds(),
                nonce ?? PeerSigning.NewNonce());

        private Task<PeerInboundResult> Send(PeerInboundKind kind, byte[] body, string signature = null, long? contentLength = null) =>
            _processor.ProcessAsync(kind, new MemoryStream(body), contentLength ?? body.Length, signature ?? PeerSigning.ComputeSignature(Secret, body));

        [Fact]
        public async Task Peer_valid_message_is_delivered_as_terminal_at_machine()
        {
            var result = await Send(PeerInboundKind.Message, MessageBody());

            Assert.Equal(200, result.StatusCode);
            var d = Assert.Single(_delivered);
            Assert.Equal("Carol@LAPTOP", d.From);
            Assert.Equal("Alice", d.To);
            Assert.Equal("hello", d.Message);
            Assert.Equal("high", d.Priority);
        }

        [Fact]
        public async Task Peer_disabled_returns_404_before_reading_anything()
        {
            _pairing.SetEnabled(false);
            var result = await Send(PeerInboundKind.Message, MessageBody());
            Assert.Equal(404, result.StatusCode);
            Assert.Empty(_delivered);

            var terminals = await Send(PeerInboundKind.Terminals, PeerClient.BuildTerminalsBody("LAPTOP", Now.ToUnixTimeSeconds(), PeerSigning.NewNonce()));
            Assert.Equal(404, terminals.StatusCode);
        }

        [Fact]
        public async Task Peer_oversize_body_returns_413()
        {
            var big = new byte[PeerInboundProcessor.MaxBodyBytes + 1];
            // Declared length over the cap.
            Assert.Equal(413, (await Send(PeerInboundKind.Message, big)).StatusCode);
            // No declared length (chunked): the read itself is capped.
            var chunked = await _processor.ProcessAsync(PeerInboundKind.Message, new MemoryStream(big), null, "v1=00");
            Assert.Equal(413, chunked.StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_bad_json_returns_400()
        {
            Assert.Equal(400, (await Send(PeerInboundKind.Message, Encoding.UTF8.GetBytes("{not json"))).StatusCode);
            Assert.Equal(400, (await Send(PeerInboundKind.Message, Encoding.UTF8.GetBytes("[1,2]"))).StatusCode);
        }

        [Fact]
        public async Task Peer_wrong_version_returns_400()
        {
            var body = Encoding.UTF8.GetBytes("{\"v\":2,\"fromMachine\":\"LAPTOP\"}");
            Assert.Equal(400, (await Send(PeerInboundKind.Message, body)).StatusCode);
        }

        [Fact]
        public async Task Peer_unknown_machine_returns_401()
        {
            var result = await Send(PeerInboundKind.Message, MessageBody(fromMachine: "STRANGER"));
            Assert.Equal(401, result.StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_bad_signature_returns_401()
        {
            var body = MessageBody();
            var wrong = PeerSigning.ComputeSignature(Convert.FromBase64String(PeerPairingService.GenerateSecret()), body);
            Assert.Equal(401, (await Send(PeerInboundKind.Message, body, wrong)).StatusCode);
            Assert.Equal(401, (await _processor.ProcessAsync(PeerInboundKind.Message, new MemoryStream(body), body.Length, null)).StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_stale_timestamp_returns_401()
        {
            var result = await Send(PeerInboundKind.Message, MessageBody(ts: Now.ToUnixTimeSeconds() - 301));
            Assert.Equal(401, result.StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_replayed_request_returns_401()
        {
            var body = MessageBody();
            Assert.Equal(200, (await Send(PeerInboundKind.Message, body)).StatusCode);
            Assert.Equal(401, (await Send(PeerInboundKind.Message, body)).StatusCode);
            Assert.Single(_delivered);
        }

        [Fact]
        public async Task Peer_all_auth_failures_share_one_body()
        {
            var unknown = await Send(PeerInboundKind.Message, MessageBody(fromMachine: "STRANGER"));
            var badSig = await Send(PeerInboundKind.Message, MessageBody(), "v1=" + new string('0', 64));
            var stale = await Send(PeerInboundKind.Message, MessageBody(ts: 1));
            string a = JsonSerializer.Serialize(unknown.Body);
            Assert.Equal(a, JsonSerializer.Serialize(badSig.Body));
            Assert.Equal(a, JsonSerializer.Serialize(stale.Body));
        }

        [Theory]
        [InlineData("Alice@HOME")]
        [InlineData("")]
        public async Task Peer_recipient_must_be_a_plain_local_name(string to)
        {
            var result = await Send(PeerInboundKind.Message, MessageBody(to: to));
            Assert.Equal(400, result.StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_unknown_recipient_returns_404()
        {
            var result = await Send(PeerInboundKind.Message, MessageBody(to: "Nobody"));
            Assert.Equal(404, result.StatusCode);
        }

        [Theory]
        [InlineData("Carol<script>")]
        [InlineData("a@b")]
        [InlineData("")]
        public async Task Peer_invalid_sender_terminal_name_returns_400(string fromTerminal)
        {
            var result = await Send(PeerInboundKind.Message, MessageBody(fromTerminal: fromTerminal));
            Assert.Equal(400, result.StatusCode);
            Assert.Empty(_delivered);
        }

        // .NET's '$' also matches before a final "\n"; the name pattern must use \z so "x\n" fails.
        [Theory]
        [InlineData("x\n")]
        [InlineData("x\r\n")]
        [InlineData("\nx")]
        [InlineData("x\u2028")]
        public async Task Peer_terminal_names_with_line_breaks_are_refused(string fromTerminal)
        {
            Assert.False(PeerInboundProcessor.IsValidTerminalName(fromTerminal));

            var result = await Send(PeerInboundKind.Message, MessageBody(fromTerminal: fromTerminal));
            Assert.Equal(400, result.StatusCode);
            Assert.Empty(_delivered);
        }

        [Fact]
        public async Task Peer_body_signed_for_one_route_is_refused_on_the_other_without_using_its_nonce()
        {
            var terminalsBody = PeerClient.BuildTerminalsBody("LAPTOP", Now.ToUnixTimeSeconds(), PeerSigning.NewNonce());
            var unauthorized = await Send(PeerInboundKind.Message, Encoding.UTF8.GetBytes("{\"v\":1,\"fromMachine\":\"LAPTOP\"}"), "v1=" + new string('0', 64));

            var wrongRoute = await Send(PeerInboundKind.Message, terminalsBody);
            Assert.Equal(401, wrongRoute.StatusCode);
            Assert.Equal(JsonSerializer.Serialize(unauthorized.Body), JsonSerializer.Serialize(wrongRoute.Body));
            Assert.Empty(_delivered);

            // The nonce was not recorded: the same signed body still works on its own route.
            Assert.Equal(200, (await Send(PeerInboundKind.Terminals, terminalsBody)).StatusCode);

            // And the other way round.
            var messageBody = MessageBody();
            Assert.Equal(401, (await Send(PeerInboundKind.Terminals, messageBody)).StatusCode);
            Assert.Equal(200, (await Send(PeerInboundKind.Message, messageBody)).StatusCode);
        }

        [Fact]
        public async Task Peer_body_without_kind_is_refused()
        {
            var body = Encoding.UTF8.GetBytes($"{{\"v\":1,\"fromMachine\":\"LAPTOP\",\"ts\":{Now.ToUnixTimeSeconds()},\"nonce\":\"{PeerSigning.NewNonce()}\"}}");
            Assert.Equal(401, (await Send(PeerInboundKind.Terminals, body)).StatusCode);
        }

        [Fact]
        public async Task Peer_terminals_returns_names_only()
        {
            var body = PeerClient.BuildTerminalsBody("LAPTOP", Now.ToUnixTimeSeconds(), PeerSigning.NewNonce());
            var result = await Send(PeerInboundKind.Terminals, body);

            Assert.Equal(200, result.StatusCode);
            string json = JsonSerializer.Serialize(result.Body);
            using var doc = JsonDocument.Parse(json);
            var rows = doc.RootElement.EnumerateArray().ToList();
            Assert.Equal(new[] { "Alice", "Bob" }, rows.Select(r => r.GetProperty("name").GetString()));
            Assert.All(rows, r => Assert.Single(r.EnumerateObject()));
        }

        [Fact]
        public async Task Peer_rejections_never_log_the_body_or_signature()
        {
            var body = MessageBody(ts: 1);
            string sig = PeerSigning.ComputeSignature(Secret, body);
            await Send(PeerInboundKind.Message, body, sig);

            Assert.NotEmpty(_log);
            Assert.All(_log, line =>
            {
                Assert.DoesNotContain("hello", line, StringComparison.Ordinal);
                Assert.DoesNotContain(sig.Substring(3, 16), line, StringComparison.Ordinal);
                Assert.DoesNotContain(_secretB64, line, StringComparison.Ordinal);
            });
            Assert.Contains(_log, l => l.Contains("LAPTOP", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("/api/peer/message", true)]
        [InlineData("/api/peer/terminals", true)]
        [InlineData("/API/PEER/MESSAGE", true)]
        [InlineData("/api/peer/message/x", false)]
        [InlineData("/api/peer/terminals/", false)]
        [InlineData("/api/peer", false)]
        [InlineData("/api/peer/other", false)]
        public void Peer_session_gate_exempts_exactly_the_two_peer_paths(string path, bool isPublic)
        {
            Assert.Equal(isPublic, SessionAuthMiddleware.IsPublicPath(path));
        }
    }
}
