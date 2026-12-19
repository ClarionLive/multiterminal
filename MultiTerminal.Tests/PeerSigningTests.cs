using System;
using System.Text;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Signing, time window and replay cache for cross-machine messages (GH #108). Each rule is
    /// pinned by a pass case AND the matching fail case, so a check that always says yes is caught.
    /// </summary>
    public sealed class PeerSigningTests
    {
        private static readonly byte[] Secret = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        private static readonly byte[] OtherSecret = Encoding.UTF8.GetBytes("fedcba9876543210fedcba9876543210");
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private static byte[] Body(string s) => Encoding.UTF8.GetBytes(s);

        [Fact]
        public void Peer_signature_is_v1_lowercase_hex_and_verifies()
        {
            var body = Body("{\"v\":1,\"x\":\"y\"}");
            string sig = PeerSigning.ComputeSignature(Secret, body);

            Assert.StartsWith("v1=", sig, StringComparison.Ordinal);
            Assert.Equal(3 + 64, sig.Length);
            Assert.Equal(sig.ToLowerInvariant(), sig);
            Assert.True(PeerSigning.VerifySignature(Secret, body, sig));
        }

        [Fact]
        public void Peer_signature_fails_for_a_tampered_body()
        {
            string sig = PeerSigning.ComputeSignature(Secret, Body("{\"to\":\"Alice\"}"));
            Assert.False(PeerSigning.VerifySignature(Secret, Body("{\"to\":\"Mallory\"}"), sig));
            // Whitespace is part of the bytes: re-serializing would break it, which is the point.
            Assert.False(PeerSigning.VerifySignature(Secret, Body("{\"to\": \"Alice\"}"), sig));
        }

        [Fact]
        public void Peer_signature_fails_for_the_wrong_secret()
        {
            var body = Body("{}");
            Assert.False(PeerSigning.VerifySignature(OtherSecret, body, PeerSigning.ComputeSignature(Secret, body)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("v2=00")]
        [InlineData("v1=nothex")]
        [InlineData("v1=")]
        [InlineData("V1=abcd")]
        public void Peer_signature_rejects_malformed_headers(string header)
        {
            Assert.False(PeerSigning.VerifySignature(Secret, Body("{}"), header));
        }

        [Fact]
        public void Peer_window_accepts_up_to_300_seconds_either_way()
        {
            long now = Now.ToUnixTimeSeconds();
            Assert.True(PeerSigning.IsWithinWindow(now, Now));
            Assert.True(PeerSigning.IsWithinWindow(now - 300, Now));
            Assert.True(PeerSigning.IsWithinWindow(now + 300, Now));
        }

        [Fact]
        public void Peer_window_rejects_too_old_and_too_far_ahead()
        {
            long now = Now.ToUnixTimeSeconds();
            Assert.False(PeerSigning.IsWithinWindow(now - 301, Now));
            Assert.False(PeerSigning.IsWithinWindow(now + 301, Now));
            Assert.False(PeerSigning.IsWithinWindow(0, Now));
        }

        [Fact]
        public void Peer_replayed_nonce_is_rejected()
        {
            var cache = new PeerReplayCache();
            string nonce = PeerSigning.NewNonce();
            Assert.True(cache.TryRecord("LAPTOP", nonce, Now));
            Assert.False(cache.TryRecord("LAPTOP", nonce, Now.AddSeconds(10)));
            // Case does not make a nonce new.
            Assert.False(cache.TryRecord("laptop", nonce.ToUpperInvariant(), Now.AddSeconds(20)));
        }

        [Fact]
        public void Peer_nonce_is_forgotten_after_the_retention_window()
        {
            var cache = new PeerReplayCache();
            string nonce = PeerSigning.NewNonce();
            Assert.True(cache.TryRecord("LAPTOP", nonce, Now));
            Assert.False(cache.TryRecord("LAPTOP", nonce, Now.AddSeconds(600)));
            Assert.True(cache.TryRecord("LAPTOP", nonce, Now.AddSeconds(601)));
        }

        [Fact]
        public void Peer_nonce_caches_of_different_peers_are_independent()
        {
            var cache = new PeerReplayCache();
            string nonce = PeerSigning.NewNonce();
            Assert.True(cache.TryRecord("LAPTOP", nonce, Now));
            Assert.True(cache.TryRecord("DESKTOP", nonce, Now));
            Assert.False(cache.TryRecord("DESKTOP", nonce, Now));
        }

        [Fact]
        public void Peer_nonce_cache_is_bounded_and_evicts_the_oldest()
        {
            var cache = new PeerReplayCache(capacityPerPeer: 3, retention: TimeSpan.FromSeconds(600));
            Assert.True(cache.TryRecord("P", "aaaaaaaaaaaaaaaa", Now));
            Assert.True(cache.TryRecord("P", "bbbbbbbbbbbbbbbb", Now));
            Assert.True(cache.TryRecord("P", "cccccccccccccccc", Now));
            Assert.True(cache.TryRecord("P", "dddddddddddddddd", Now));

            Assert.Equal(3, cache.CountFor("P"));
            Assert.True(cache.TryRecord("P", "aaaaaaaaaaaaaaaa", Now)); // oldest was evicted
            Assert.False(cache.TryRecord("P", "dddddddddddddddd", Now)); // newest is still held
        }

        [Fact]
        public void Peer_new_nonce_is_32_hex_chars_and_valid()
        {
            string nonce = PeerSigning.NewNonce();
            Assert.Equal(32, nonce.Length);
            Assert.True(PeerSigning.IsValidNonce(nonce));
            Assert.False(PeerSigning.IsValidNonce("short"));
            Assert.False(PeerSigning.IsValidNonce("zzzzzzzzzzzzzzzzzzzz"));
            Assert.False(PeerSigning.IsValidNonce(null));
        }
    }
}
