using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The send side of cross-machine messages (GH #108) against a fake network: each body names
    /// the route it was signed for, and a paired machine cannot make this process read an
    /// unbounded response.
    /// </summary>
    public sealed class PeerClientTests
    {
        private static readonly PeerRecord Laptop = new PeerRecord { Name = "LAPTOP", BaseUrl = "https://laptop.example.ts.net" };
        private static readonly byte[] Secret = Convert.FromBase64String(PeerPairingService.GenerateSecret());

        [Fact]
        public void Peer_bodies_name_their_route()
        {
            using var message = JsonDocument.Parse(PeerClient.BuildMessageBody(new PeerOutgoingMessage { To = "Bob", Message = "x" }, 1, "00"));
            Assert.Equal(PeerSigning.MessageKind, message.RootElement.GetProperty("kind").GetString());
            Assert.Equal("normal", message.RootElement.GetProperty("priority").GetString());

            using var terminals = JsonDocument.Parse(PeerClient.BuildTerminalsBody("HOME", 1, "00"));
            Assert.Equal(PeerSigning.TerminalsKind, terminals.RootElement.GetProperty("kind").GetString());
        }

        [Fact]
        public async Task Peer_requests_go_to_the_shared_route_paths()
        {
            using var handler = new FakeHandler(_ => Json("[]"));
            var client = new PeerClient(() => DateTimeOffset.UtcNow, handler);

            await client.GetTerminalsAsync(Laptop, Secret, "HOME", TimeSpan.FromSeconds(2));
            Assert.Equal("https://laptop.example.ts.net" + PeerSigning.TerminalsPath, handler.LastUri.ToString());

            await client.SendMessageAsync(Laptop, Secret, new PeerOutgoingMessage { FromMachine = "HOME", FromTerminal = "A", To = "Bob", Message = "x" });
            Assert.Equal("https://laptop.example.ts.net" + PeerSigning.MessagePath, handler.LastUri.ToString());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Peer_oversize_terminal_list_is_a_clear_failure(bool declareLength)
        {
            using var handler = new FakeHandler(_ => Big(declareLength));
            var client = new PeerClient(() => DateTimeOffset.UtcNow, handler);

            var outcome = await client.GetTerminalsAsync(Laptop, Secret, "HOME", TimeSpan.FromSeconds(2));

            Assert.False(outcome.Ok);
            Assert.Contains("larger than 256 KB", outcome.Error, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Peer_oversize_message_response_is_a_clear_failure(bool declareLength)
        {
            using var handler = new FakeHandler(_ => Big(declareLength));
            var client = new PeerClient(() => DateTimeOffset.UtcNow, handler);

            var outcome = await client.SendMessageAsync(Laptop, Secret, new PeerOutgoingMessage { FromMachine = "HOME", FromTerminal = "A", To = "Bob", Message = "x" });

            Assert.False(outcome.Accepted);
            Assert.Contains("larger than 256 KB", outcome.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Peer_response_at_the_cap_is_read()
        {
            // A JSON array padded with spaces to exactly the cap.
            string json = "[{\"name\":\"Bob\"}]";
            json += new string(' ', PeerClient.MaxResponseBytes - json.Length);
            using var handler = new FakeHandler(_ => Json(json));
            var client = new PeerClient(() => DateTimeOffset.UtcNow, handler);

            var outcome = await client.GetTerminalsAsync(Laptop, Secret, "HOME", TimeSpan.FromSeconds(2));

            Assert.True(outcome.Ok);
            Assert.Equal(new[] { "Bob" }, outcome.Names);
        }

        private static HttpResponseMessage Json(string json) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Big(bool declareLength)
        {
            var bytes = Encoding.UTF8.GetBytes("[" + new string(' ', PeerClient.MaxResponseBytes) + "]");
            HttpContent content = declareLength
                ? new ByteArrayContent(bytes)
                : new StreamContent(new NoLengthStream(bytes));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

            public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

            public Uri LastUri { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastUri = request.RequestUri;
                return Task.FromResult(_respond(request));
            }
        }

        /// <summary>A readable stream that does not report its length, like a chunked response.</summary>
        private sealed class NoLengthStream : System.IO.MemoryStream
        {
            public NoLengthStream(byte[] bytes)
                : base(bytes)
            {
            }

            public override bool CanSeek => false;

            public override long Length => throw new NotSupportedException();
        }
    }
}
