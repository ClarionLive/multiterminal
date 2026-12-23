using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// How <see cref="MessageBroker"/> routes Name@Machine (GH #108): a paired machine goes to the
    /// peer client, an unknown suffix is the ordinary local not-found, a local name is untouched, and
    /// a message from a paired machine is delivered as Name@Machine without the phone copy. Uses a
    /// REAL broker with its databases and settings isolated to temp files, and a fake peer client.
    /// </summary>
    public sealed class PeerBrokerRoutingTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly string _msgDbPath;
        private readonly string _settingsDir;
        private readonly PeerPairingService _pairing;
        private readonly FakePeerClient _client = new FakePeerClient();

        public PeerBrokerRoutingTests()
        {
            var stamp = Guid.NewGuid().ToString("N");
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_peer_{stamp}.db");
            _msgDbPath = Path.Combine(Path.GetTempPath(), $"mt_peer_msg_{stamp}.db");
            _settingsDir = Path.Combine(Path.GetTempPath(), $"mt_peer_settings_{stamp}");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", _msgDbPath);

            _pairing = new PeerPairingService(new SettingsService(_settingsDir));
            _pairing.SetMachineName("HOME");
            _pairing.SetEnabled(true);
            _pairing.SavePeer("LAPTOP", "https://laptop.example.ts.net", PeerPairingService.GenerateSecret());
        }

        public void Dispose()
        {
            SQLiteConnection.ClearAllPools();
            foreach (var basePath in new[] { _dbPath, _msgDbPath })
            {
                foreach (var f in new[] { basePath, basePath + "-wal", basePath + "-shm" })
                {
                    if (File.Exists(f)) File.Delete(f);
                }
            }
            try { Directory.Delete(_settingsDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", null);
            GC.SuppressFinalize(this);
        }

        private MessageBroker NewBroker(List<string> pushes = null)
        {
            var broker = new MessageBroker { PeerPairing = _pairing, PeerMessenger = _client };
            broker.MessagePushForwarder = (from, _) =>
            {
                pushes?.Add(from);
                return Task.CompletedTask;
            };
            return broker;
        }

        [Fact]
        public async Task Peer_name_at_paired_machine_goes_to_the_peer_client()
        {
            using var broker = NewBroker();
            var from = broker.RegisterTerminal("Alice", docId: "DA");

            var result = await broker.SendMessage(from.TerminalId, "Bob@laptop", "hi there", "high");

            Assert.True(result.Success);
            Assert.True(result.Delivered);
            Assert.Equal("LAPTOP:7", result.MessageId);
            var call = Assert.Single(_client.Sent);
            Assert.Equal("LAPTOP", call.Peer.Name);
            Assert.Equal("HOME", call.Message.FromMachine);
            Assert.Equal("Alice", call.Message.FromTerminal);
            Assert.Equal("Bob", call.Message.To);
            Assert.Equal("hi there", call.Message.Message);
            Assert.Equal("high", call.Message.Priority);
            Assert.NotNull(call.Secret);
        }

        [Fact]
        public async Task Peer_unreachable_machine_is_a_clear_failure()
        {
            using var broker = NewBroker();
            var from = broker.RegisterTerminal("Alice", docId: "DA");
            _client.NextSend = new PeerSendOutcome { Error = "Paired machine LAPTOP unreachable" };

            var result = await broker.SendMessage(from.TerminalId, "Bob@LAPTOP", "hi");

            Assert.False(result.Success);
            Assert.Equal("Paired machine LAPTOP unreachable", result.Error);
        }

        [Fact]
        public async Task Peer_unknown_suffix_is_the_local_not_found()
        {
            using var broker = NewBroker();
            var from = broker.RegisterTerminal("Alice", docId: "DA");

            var result = await broker.SendMessage(from.TerminalId, "Bob@NOWHERE", "hi");

            Assert.False(result.Success);
            Assert.Equal("Recipient terminal not found: Bob@NOWHERE", result.Error);
            Assert.Empty(_client.Sent);
        }

        [Fact]
        public async Task Peer_disabled_says_cross_machine_messaging_is_off()
        {
            _pairing.SetEnabled(false);
            using var broker = NewBroker();
            var from = broker.RegisterTerminal("Alice", docId: "DA");

            var result = await broker.SendMessage(from.TerminalId, "Bob@LAPTOP", "hi");

            Assert.False(result.Success);
            Assert.Contains("Cross-machine messaging is off", result.Error, StringComparison.Ordinal);
            Assert.Empty(_client.Sent);
        }

        [Fact]
        public async Task Peer_disabled_with_an_unpaired_suffix_is_the_local_not_found()
        {
            _pairing.SetEnabled(false);
            using var broker = NewBroker();
            var from = broker.RegisterTerminal("Alice", docId: "DA");

            var result = await broker.SendMessage(from.TerminalId, "Bob@NOWHERE", "hi");

            Assert.False(result.Success);
            Assert.Equal("Recipient terminal not found: Bob@NOWHERE", result.Error);
            Assert.Empty(_client.Sent);
        }

        [Fact]
        public async Task Peer_remote_terminals_are_reused_for_five_seconds()
        {
            _client.Terminals["LAPTOP"] = new PeerTerminalsOutcome { Ok = true, Names = new[] { "Bob" } };
            using var broker = NewBroker();
            var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
            broker.RemoteListingClock = () => now;

            var first = await broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            now = now.AddSeconds(4.9);
            var second = await broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            Assert.Single(_client.ListedFrom);
            Assert.Same(first, second);

            now = now.AddSeconds(0.2);
            await broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, _client.ListedFrom.Count);
        }

        [Fact]
        public async Task Peer_concurrent_remote_terminal_calls_share_one_fetch()
        {
            var gate = new TaskCompletionSource<PeerTerminalsOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _client.TerminalsGate = gate.Task;
            using var broker = NewBroker();

            var a = broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            var b = broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            gate.SetResult(new PeerTerminalsOutcome { Ok = true, Names = new[] { "Bob" } });
            var results = await Task.WhenAll(a, b);

            Assert.Single(_client.ListedFrom);
            Assert.Same(results[0], results[1]);
            Assert.Equal("Bob@LAPTOP", Assert.Single(results[0].Remote).Name);
        }

        [Fact]
        public async Task Peer_local_send_is_unchanged()
        {
            var pushes = new List<string>();
            using var broker = NewBroker(pushes);
            var from = broker.RegisterTerminal("SenderL", docId: "D1");
            broker.RegisterTerminal("ReceiverL", docId: "D2");
            string seenFrom = null;
            broker.OnMessageDelivery = (_, _, fromName, _) =>
            {
                seenFrom = fromName;
                return Task.FromResult(true);
            };

            var result = await broker.SendMessage(from.TerminalId, "ReceiverL", "local hello");

            Assert.True(result.Success);
            Assert.True(result.Delivered);
            Assert.Equal("SenderL", seenFrom);
            Assert.Equal(new[] { "SenderL" }, pushes);
            Assert.Empty(_client.Sent);
        }

        [Fact]
        public async Task Peer_sender_check_still_comes_first()
        {
            using var broker = NewBroker();
            var result = await broker.SendMessage("NoSuchSender", "Bob@LAPTOP", "hi");
            Assert.False(result.Success);
            Assert.StartsWith("Sender terminal not found", result.Error, StringComparison.Ordinal);
            Assert.Empty(_client.Sent);
        }

        [Fact]
        public async Task Peer_delivery_shows_name_at_machine_and_does_not_copy_to_the_phone()
        {
            var pushes = new List<string>();
            using var broker = NewBroker(pushes);
            broker.RegisterTerminal("Alice", docId: "DA");
            string seenFrom = null;
            broker.OnMessageDelivery = (_, _, fromName, _) =>
            {
                seenFrom = fromName;
                return Task.FromResult(true);
            };

            var result = await broker.DeliverFromPeer("Carol@LAPTOP", "alice", "from afar", "normal");

            Assert.True(result.Success);
            Assert.True(result.Delivered);
            Assert.Equal("Carol@LAPTOP", seenFrom);
            Assert.Empty(pushes);
            Assert.Contains(broker.GetMessageHistory(), m => m.From == "Carol@LAPTOP" && m.To == "Alice");
        }

        [Fact]
        public async Task Peer_delivery_to_an_unknown_or_qualified_name_fails()
        {
            using var broker = NewBroker();
            broker.RegisterTerminal("Alice", docId: "DA");

            Assert.False((await broker.DeliverFromPeer("Carol@LAPTOP", "Nobody", "x", null)).Success);
            Assert.False((await broker.DeliverFromPeer("Carol@LAPTOP", "Alice@HOME", "x", null)).Success);
            Assert.False((await broker.DeliverFromPeer("Carol", "Alice", "x", null)).Success);
        }

        [Fact]
        public async Task Peer_remote_terminals_lists_rows_and_unreachable_machines()
        {
            _pairing.SavePeer("DESKTOP", "https://desktop.example.ts.net", PeerPairingService.GenerateSecret());
            _client.Terminals["LAPTOP"] = new PeerTerminalsOutcome { Ok = true, Names = new[] { "Bob", "Dan" } };
            _client.Terminals["DESKTOP"] = new PeerTerminalsOutcome { Error = "Paired machine DESKTOP unreachable" };
            using var broker = NewBroker();

            var listing = await broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(new[] { "Bob@LAPTOP", "Dan@LAPTOP" }, listing.Remote.Select(r => r.Name));
            Assert.All(listing.Remote, r => Assert.True(r.Remote));
            Assert.Equal(new[] { "DESKTOP" }, listing.Unreachable);
            Assert.All(_client.ListedFrom, m => Assert.Equal("HOME", m));
        }

        [Fact]
        public async Task Peer_remote_terminals_is_empty_when_off()
        {
            _pairing.SetEnabled(false);
            using var broker = NewBroker();
            var listing = await broker.GetRemoteTerminalsAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(listing.Remote);
            Assert.Empty(listing.Unreachable);
            Assert.Empty(_client.ListedFrom);
        }

        private sealed class FakePeerClient : IPeerClient
        {
            public List<(PeerRecord Peer, byte[] Secret, PeerOutgoingMessage Message)> Sent { get; } = new();

            public PeerSendOutcome NextSend { get; set; } = new PeerSendOutcome { Accepted = true, Delivered = true, MessageId = "7", StatusCode = 200 };

            public Dictionary<string, PeerTerminalsOutcome> Terminals { get; } = new(StringComparer.OrdinalIgnoreCase);

            public List<string> ListedFrom { get; } = new();

            /// <summary>When set, every terminal listing waits for and returns this task's result.</summary>
            public Task<PeerTerminalsOutcome> TerminalsGate { get; set; }

            public Task<PeerSendOutcome> SendMessageAsync(PeerRecord peer, byte[] secret, PeerOutgoingMessage message, CancellationToken cancellationToken = default)
            {
                Sent.Add((peer, secret, message));
                return Task.FromResult(NextSend);
            }

            public Task<PeerTerminalsOutcome> GetTerminalsAsync(PeerRecord peer, byte[] secret, string fromMachine, TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                lock (ListedFrom) ListedFrom.Add(fromMachine);
                if (TerminalsGate != null)
                    return TerminalsGate;
                return Task.FromResult(Terminals.TryGetValue(peer.Name, out var o) ? o : new PeerTerminalsOutcome { Error = "none" });
            }
        }
    }
}
