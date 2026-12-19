using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Signing and verification for messages between paired MultiTerminal machines (GH #108).
    /// Pure: no I/O, no clock of its own, no settings. Everything it needs is passed in, so every
    /// rule here is unit-testable without a host.
    /// </summary>
    /// <remarks>
    /// <para>The signature is lowercase hex HMAC-SHA256 over the EXACT request body bytes, sent as
    /// <c>X-MT-Peer-Signature: v1=&lt;hex&gt;</c>. Signing the raw bytes (never a re-serialized
    /// object) is what makes it verifiable: two JSON serializers need not agree on whitespace or
    /// property order, but the bytes on the wire are the bytes on the wire.</para>
    /// <para>A valid signature proves only that the sender holds the shared secret. Freshness is
    /// the timestamp window, and uniqueness is the nonce cache (<see cref="PeerReplayCache"/>);
    /// without both, a captured request could be replayed for ever.</para>
    /// </remarks>
    public static class PeerSigning
    {
        public const string SignatureHeader = "X-MT-Peer-Signature";
        public const string SignatureScheme = "v1=";

        /// <summary>The gateway route a paired machine posts messages to.</summary>
        public const string MessagePath = "/api/peer/message";

        /// <summary>The gateway route a paired machine asks for the terminal list on.</summary>
        public const string TerminalsPath = "/api/peer/terminals";

        /// <summary>
        /// The signed <c>kind</c> of a <see cref="MessagePath"/> body. Each body names the route it
        /// was signed for, so a captured body cannot be replayed against the other route.
        /// </summary>
        public const string MessageKind = "message";

        /// <summary>The signed <c>kind</c> of a <see cref="TerminalsPath"/> body.</summary>
        public const string TerminalsKind = "terminals";

        /// <summary>How far a request's <c>ts</c> may be from this machine's clock, either way.</summary>
        public const long MaxClockSkewSeconds = 300;

        private static readonly Regex NonceShape = new Regex(@"\A[0-9a-fA-F]{16,128}\z", RegexOptions.CultureInvariant);

        /// <summary>Returns the header value (<c>v1=&lt;hex&gt;</c>) for <paramref name="body"/>.</summary>
        public static string ComputeSignature(byte[] secret, byte[] body)
        {
            ArgumentNullException.ThrowIfNull(secret);
            ArgumentNullException.ThrowIfNull(body);
            return SignatureScheme + Convert.ToHexStringLower(HMACSHA256.HashData(secret, body));
        }

        /// <summary>
        /// True when <paramref name="header"/> is a v1 signature of <paramref name="body"/> under
        /// <paramref name="secret"/>. Compares in constant time; any malformed header is false.
        /// </summary>
        public static bool VerifySignature(byte[] secret, byte[] body, string header)
        {
            if (secret == null || secret.Length == 0 || body == null || string.IsNullOrEmpty(header))
                return false;
            if (!header.StartsWith(SignatureScheme, StringComparison.Ordinal))
                return false;

            byte[] provided;
            try
            {
                provided = Convert.FromHexString(header.AsSpan(SignatureScheme.Length));
            }
            catch (FormatException)
            {
                return false;
            }

            byte[] expected = HMACSHA256.HashData(secret, body);
            return CryptographicOperations.FixedTimeEquals(provided, expected);
        }

        /// <summary>True when unix-seconds <paramref name="ts"/> is within the allowed skew of <paramref name="now"/>.</summary>
        public static bool IsWithinWindow(long ts, DateTimeOffset now)
        {
            long nowSeconds = now.ToUnixTimeSeconds();
            long diff = nowSeconds - ts;
            return diff <= MaxClockSkewSeconds && diff >= -MaxClockSkewSeconds;
        }

        /// <summary>A fresh nonce: 16 random bytes as lowercase hex.</summary>
        public static string NewNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        /// <summary>True when <paramref name="nonce"/> is hex of a plausible length (8 to 64 bytes).</summary>
        public static bool IsValidNonce(string nonce) => !string.IsNullOrEmpty(nonce) && NonceShape.IsMatch(nonce);
    }

    /// <summary>
    /// Remembers, per paired machine, the nonces seen recently so a captured request cannot be
    /// replayed. Thread-safe. Bounded per peer: when a peer exceeds the capacity the OLDEST nonce is
    /// forgotten first.
    /// </summary>
    /// <remarks>
    /// Retention must cover the whole timestamp window (a request is accepted for
    /// <see cref="PeerSigning.MaxClockSkewSeconds"/> either side of now, so 600 s end to end);
    /// a nonce forgotten sooner could be replayed while its timestamp is still accepted. The
    /// capacity bound trades that guarantee for memory only under a flood of 10,000 signed requests
    /// in ten minutes from one peer, which already holds the secret.
    /// </remarks>
    public sealed class PeerReplayCache
    {
        public const int DefaultCapacityPerPeer = 10_000;
        public static readonly TimeSpan DefaultRetention = TimeSpan.FromSeconds(PeerSigning.MaxClockSkewSeconds * 2);

        private readonly int _capacityPerPeer;
        private readonly TimeSpan _retention;
        private readonly object _sync = new object();
        private readonly Dictionary<string, PeerNonces> _byPeer = new Dictionary<string, PeerNonces>(StringComparer.OrdinalIgnoreCase);

        public PeerReplayCache()
            : this(DefaultCapacityPerPeer, DefaultRetention)
        {
        }

        public PeerReplayCache(int capacityPerPeer, TimeSpan retention)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(capacityPerPeer, 1);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
            _capacityPerPeer = capacityPerPeer;
            _retention = retention;
        }

        /// <summary>
        /// Records <paramref name="nonce"/> for <paramref name="peer"/>. Returns false when it was
        /// already seen within the retention window (a replay), true when it is new.
        /// </summary>
        public bool TryRecord(string peer, string nonce, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(peer);
            ArgumentNullException.ThrowIfNull(nonce);
            string key = nonce.ToLowerInvariant();

            lock (_sync)
            {
                if (!_byPeer.TryGetValue(peer, out var set))
                {
                    set = new PeerNonces();
                    _byPeer[peer] = set;
                }

                // Expire from the front: the queue is in arrival order.
                DateTimeOffset cutoff = now - _retention;
                while (set.Order.Count > 0 && set.Order.Peek().SeenAt < cutoff)
                {
                    var old = set.Order.Dequeue();
                    set.Seen.Remove(old.Nonce);
                }

                if (set.Seen.Contains(key))
                    return false;

                set.Seen.Add(key);
                set.Order.Enqueue((key, now));

                while (set.Order.Count > _capacityPerPeer)
                {
                    var evicted = set.Order.Dequeue();
                    set.Seen.Remove(evicted.Nonce);
                }

                return true;
            }
        }

        /// <summary>How many nonces are held for <paramref name="peer"/> (test seam).</summary>
        internal int CountFor(string peer)
        {
            lock (_sync)
            {
                return _byPeer.TryGetValue(peer, out var set) ? set.Seen.Count : 0;
            }
        }

        private sealed class PeerNonces
        {
            public HashSet<string> Seen { get; } = new HashSet<string>(StringComparer.Ordinal);

            public Queue<(string Nonce, DateTimeOffset SeenAt)> Order { get; } = new Queue<(string Nonce, DateTimeOffset SeenAt)>();
        }
    }
}
