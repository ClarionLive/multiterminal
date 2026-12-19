using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>A paired machine as stored: its name and the base URL of its gateway. Never carries the secret.</summary>
    public sealed class PeerRecord
    {
        [JsonPropertyName("name")]
        public string Name { get; init; }

        [JsonPropertyName("baseUrl")]
        public string BaseUrl { get; init; }
    }

    /// <summary>
    /// The paired-machine settings for cross-machine messages (GH #108): the on/off switch, this
    /// machine's name, and the list of paired machines with their shared secrets.
    /// </summary>
    /// <remarks>
    /// <para>Storage, all in settings.txt:
    /// <c>Peers.Enabled</c> (true/false, default false), <c>Peers.MachineName</c> (default
    /// <see cref="Environment.MachineName"/>), <c>Peers.List</c> (a JSON array of name and base URL,
    /// NO secrets), and one <c>Peers.Secret.&lt;name&gt;</c> per machine holding the secret
    /// DPAPI-protected through <see cref="SettingsService.SetProtected"/>, the same scheme as the
    /// Multi-Connect secrets. The plain secret is never written to settings.txt.</para>
    /// <para>⚠️ Nothing here returns a secret except <see cref="GetSecret"/>, which exists to sign
    /// and verify requests inside this process. Never log it, put it in a REST response, or
    /// render it after it was first shown in the pairing dialog.</para>
    /// </remarks>
    public sealed class PeerPairingService
    {
        private const string EnabledKey = "Peers.Enabled";
        private const string MachineNameKey = "Peers.MachineName";
        private const string ListKey = "Peers.List";
        private const string SecretKeyPrefix = "Peers.Secret.";

        /// <summary>Bytes in a generated secret.</summary>
        public const int SecretLength = 32;

        private static readonly Regex NameShape = new Regex(@"\A[A-Za-z0-9_-]{1,32}\z", RegexOptions.CultureInvariant);

        private readonly SettingsService _settings;
        private readonly object _writeSync = new object();

        public PeerPairingService(SettingsService settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        /// <summary>True when cross-machine messaging is turned on. Off unless set.</summary>
        public bool IsEnabled =>
            string.Equals(_settings.Get(EnabledKey)?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        public void SetEnabled(bool enabled) => _settings.Set(EnabledKey, enabled ? "true" : "false");

        /// <summary>
        /// This machine's name as paired machines know it: the stored value when valid, else
        /// <see cref="Environment.MachineName"/> made to fit the name rules.
        /// </summary>
        public string MachineName
        {
            get
            {
                string stored = _settings.Get(MachineNameKey)?.Trim();
                return IsValidName(stored) ? stored : DefaultMachineName();
            }
        }

        /// <summary>Stores this machine's name, or clears it (back to the default) when blank.</summary>
        /// <exception cref="ArgumentException">The name breaks the name rules.</exception>
        public void SetMachineName(string name)
        {
            string trimmed = name?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                _settings.Remove(MachineNameKey);
                return;
            }
            if (!IsValidName(trimmed))
                throw new ArgumentException("A machine name is 1 to 32 letters, digits, '-' or '_'.", nameof(name));
            _settings.Set(MachineNameKey, trimmed);
        }

        /// <summary>The paired machines, without secrets. An unreadable list reads as empty.</summary>
        public IReadOnlyList<PeerRecord> GetPeers()
        {
            string raw = _settings.Get(ListKey);
            if (string.IsNullOrWhiteSpace(raw))
                return Array.Empty<PeerRecord>();
            try
            {
                var list = JsonSerializer.Deserialize<List<PeerRecord>>(raw);
                if (list == null)
                    return Array.Empty<PeerRecord>();
                return list.Where(p => p != null && IsValidName(p.Name) && IsValidBaseUrl(p.BaseUrl)).ToList();
            }
            catch (JsonException)
            {
                return Array.Empty<PeerRecord>();
            }
        }

        /// <summary>The paired machine called <paramref name="name"/> (any case), or null.</summary>
        public PeerRecord FindPeer(string name)
        {
            if (!IsValidName(name))
                return null;
            return GetPeers().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The shared secret for <paramref name="name"/> as bytes, or null when there is none or it
        /// cannot be decrypted. For signing and verifying only.
        /// </summary>
        public byte[] GetSecret(string name)
        {
            var peer = FindPeer(name);
            if (peer == null)
                return null;
            string b64 = _settings.GetProtected(SecretKey(peer.Name));
            return TryDecodeSecret(b64, out var bytes) ? bytes : null;
        }

        /// <summary>True when a secret is stored for <paramref name="name"/>, without decrypting it.</summary>
        public bool HasSecret(string name)
        {
            var peer = FindPeer(name);
            return peer != null && !string.IsNullOrWhiteSpace(_settings.Get(SecretKey(peer.Name)));
        }

        /// <summary>
        /// Adds or updates a paired machine. <paramref name="secretBase64"/> null or blank keeps the
        /// stored secret (an address change); a new machine must come with one.
        /// </summary>
        /// <exception cref="ArgumentException">A value breaks the rules; nothing is written.</exception>
        public void SavePeer(string name, string baseUrl, string secretBase64)
        {
            string n = name?.Trim();
            string url = NormalizeBaseUrl(baseUrl);
            if (!IsValidName(n))
                throw new ArgumentException("A machine name is 1 to 32 letters, digits, '-' or '_'.", nameof(name));
            if (url == null)
                throw new ArgumentException("The address must be an absolute http or https URL.", nameof(baseUrl));

            bool hasNewSecret = !string.IsNullOrWhiteSpace(secretBase64);
            if (hasNewSecret && !IsValidSecret(secretBase64))
                throw new ArgumentException($"The secret must be base64 of at least {SecretLength} bytes.", nameof(secretBase64));

            lock (_writeSync)
            {
                var peers = GetPeers().ToList();
                var existing = peers.FindIndex(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase));
                if (existing < 0 && !hasNewSecret)
                    throw new ArgumentException("A new paired machine needs a secret.", nameof(secretBase64));

                // Secret first: a list entry with no secret is harmless (every request to or from it
                // fails), a secret with no list entry is invisible. Either order leaves no exposure.
                if (hasNewSecret)
                    _settings.SetProtected(SecretKey(n), secretBase64.Trim());

                var record = new PeerRecord { Name = n, BaseUrl = url };
                if (existing >= 0)
                {
                    // The new spelling of the name replaces the old. Settings keys are case-insensitive,
                    // so when the two differ only in case (always, given the case-insensitive match
                    // above) the secret key is the SAME key: removing the "old" one would delete the
                    // secret just kept or written. Only a name that really differs moves the secret.
                    string oldName = peers[existing].Name;
                    if (!string.Equals(oldName, n, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!hasNewSecret)
                            _settings.SetProtected(SecretKey(n), _settings.GetProtected(SecretKey(oldName)));
                        _settings.Remove(SecretKey(oldName));
                    }
                    peers[existing] = record;
                }
                else
                {
                    peers.Add(record);
                }

                _settings.Set(ListKey, JsonSerializer.Serialize(peers));
            }
        }

        /// <summary>Forgets a paired machine and its secret. Unknown names are ignored.</summary>
        public void RemovePeer(string name)
        {
            lock (_writeSync)
            {
                var peers = GetPeers().ToList();
                var match = peers.FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    return;
                peers.Remove(match);
                _settings.Remove(SecretKey(match.Name));
                if (peers.Count == 0)
                    _settings.Remove(ListKey);
                else
                    _settings.Set(ListKey, JsonSerializer.Serialize(peers));
            }
        }

        /// <summary>A new random secret: <see cref="SecretLength"/> bytes, base64.</summary>
        public static string GenerateSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretLength));

        /// <summary>Machine and peer names: 1 to 32 of A-Z, a-z, 0-9, '-' and '_'.</summary>
        public static bool IsValidName(string name) => !string.IsNullOrEmpty(name) && NameShape.IsMatch(name);

        /// <summary>True for an absolute http or https URL with a host and no credentials, query or fragment.</summary>
        public static bool IsValidBaseUrl(string url) => NormalizeBaseUrl(url) != null;

        /// <summary>True when <paramref name="secretBase64"/> decodes to at least <see cref="SecretLength"/> bytes.</summary>
        public static bool IsValidSecret(string secretBase64) => TryDecodeSecret(secretBase64, out _);

        /// <summary>
        /// The base URL with surrounding space and trailing slashes removed, or null when it is not
        /// an absolute http(s) URL. Userinfo, query and fragment are refused: the client appends a
        /// path, and anything after the path would land in the wrong place.
        /// </summary>
        public static string NormalizeBaseUrl(string url)
        {
            string t = url?.Trim();
            if (string.IsNullOrEmpty(t) || !Uri.TryCreate(t, UriKind.Absolute, out var uri))
                return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return null;
            if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return null;
            return t.TrimEnd('/');
        }

        /// <summary><see cref="Environment.MachineName"/> with characters outside the name rules replaced by '-'.</summary>
        internal static string DefaultMachineName()
        {
            var sb = new StringBuilder();
            foreach (char c in Environment.MachineName ?? "")
            {
                if (sb.Length == 32) break;
                sb.Append((c is >= 'A' and <= 'Z') || (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c == '-' || c == '_' ? c : '-');
            }
            return sb.Length > 0 ? sb.ToString() : "machine";
        }

        private static string SecretKey(string name) => SecretKeyPrefix + name;

        private static bool TryDecodeSecret(string secretBase64, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrWhiteSpace(secretBase64))
                return false;
            try
            {
                bytes = Convert.FromBase64String(secretBase64.Trim());
            }
            catch (FormatException)
            {
                return false;
            }
            return bytes.Length >= SecretLength;
        }
    }
}
