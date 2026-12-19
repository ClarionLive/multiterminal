using System;
using System.IO;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Paired-machine settings (GH #108): off by default, name and URL rules, and the secret kept
    /// DPAPI-protected, never in settings.txt as plain text. Uses an isolated settings folder.
    /// </summary>
    public sealed class PeerPairingServiceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "mt_peer_pair_" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private PeerPairingService NewService() => new PeerPairingService(new SettingsService(_dir));

        [Fact]
        public void Peer_messaging_is_off_by_default()
        {
            Assert.False(NewService().IsEnabled);
        }

        [Fact]
        public void Peer_secret_never_appears_in_settings_txt_as_plain_text()
        {
            string secret = PeerPairingService.GenerateSecret();
            NewService().SavePeer("LAPTOP", "https://laptop.example.ts.net/", secret);

            string file = File.ReadAllText(Path.Combine(_dir, "settings.txt"));
            Assert.DoesNotContain(secret, file, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(Convert.FromBase64String(secret)), file, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Peers.Secret.LAPTOP=", file, StringComparison.Ordinal);

            // And a fresh instance (a restart) still reads it back.
            Assert.Equal(Convert.FromBase64String(secret), NewService().GetSecret("laptop"));
        }

        [Fact]
        public void Peer_list_round_trips_without_secrets_and_trims_the_url()
        {
            var svc = NewService();
            svc.SavePeer("LAPTOP", "https://laptop.example.ts.net/", PeerPairingService.GenerateSecret());

            var peer = Assert.Single(NewService().GetPeers());
            Assert.Equal("LAPTOP", peer.Name);
            Assert.Equal("https://laptop.example.ts.net", peer.BaseUrl);
        }

        [Fact]
        public void Peer_remove_forgets_the_secret_too()
        {
            var svc = NewService();
            svc.SavePeer("LAPTOP", "https://laptop.example.ts.net", PeerPairingService.GenerateSecret());
            svc.RemovePeer("laptop");

            Assert.Empty(svc.GetPeers());
            Assert.Null(svc.GetSecret("LAPTOP"));
            Assert.DoesNotContain("Peers.Secret.", File.ReadAllText(Path.Combine(_dir, "settings.txt")), StringComparison.Ordinal);
        }

        [Fact]
        public void Peer_address_change_keeps_the_stored_secret()
        {
            var svc = NewService();
            string secret = PeerPairingService.GenerateSecret();
            svc.SavePeer("LAPTOP", "https://a.example", secret);
            svc.SavePeer("LAPTOP", "https://b.example", null);

            Assert.Equal("https://b.example", svc.FindPeer("LAPTOP").BaseUrl);
            Assert.Equal(Convert.FromBase64String(secret), svc.GetSecret("LAPTOP"));
        }

        [Theory]
        [InlineData("bad name")]
        [InlineData("a@b")]
        [InlineData("")]
        [InlineData("123456789012345678901234567890123")]
        public void Peer_invalid_names_are_refused(string name)
        {
            Assert.False(PeerPairingService.IsValidName(name));
            Assert.Throws<ArgumentException>(() => NewService().SavePeer(name, "https://x.example", PeerPairingService.GenerateSecret()));
        }

        // .NET's '$' also matches before a final "\n"; the name pattern must use \z so "x\n" fails.
        [Theory]
        [InlineData("x\n")]
        [InlineData("x\r\n")]
        [InlineData("\nx")]
        [InlineData("x\u2028")]
        public void Peer_machine_names_with_line_breaks_are_refused(string name)
        {
            Assert.False(PeerPairingService.IsValidName(name));

            var svc = NewService();
            svc.SavePeer("x", "https://x.example", PeerPairingService.GenerateSecret());
            Assert.Null(svc.FindPeer(name));
            Assert.Null(svc.GetSecret(name));
        }

        [Fact]
        public void Peer_rename_that_only_changes_case_keeps_the_secret()
        {
            var svc = NewService();
            string secret = PeerPairingService.GenerateSecret();
            svc.SavePeer("LAPTOP", "https://a.example", secret);
            svc.SavePeer("Laptop", "https://a.example", null);

            Assert.Equal("Laptop", Assert.Single(svc.GetPeers()).Name);
            Assert.Equal(Convert.FromBase64String(secret), svc.GetSecret("Laptop"));
            Assert.Equal(Convert.FromBase64String(secret), NewService().GetSecret("laptop"));
        }

        [Fact]
        public void Peer_rename_that_only_changes_case_with_a_new_secret_keeps_the_new_secret()
        {
            var svc = NewService();
            svc.SavePeer("LAPTOP", "https://a.example", PeerPairingService.GenerateSecret());
            string replacement = PeerPairingService.GenerateSecret();
            svc.SavePeer("laptop", "https://a.example", replacement);

            Assert.Equal(Convert.FromBase64String(replacement), NewService().GetSecret("LAPTOP"));
        }

        [Theory]
        [InlineData("ftp://x.example")]
        [InlineData("x.example")]
        [InlineData("https://user:pw@x.example")]
        [InlineData("https://x.example/?a=1")]
        [InlineData("https://x.example/#frag")]
        public void Peer_invalid_urls_are_refused(string url)
        {
            Assert.False(PeerPairingService.IsValidBaseUrl(url));
            Assert.Throws<ArgumentException>(() => NewService().SavePeer("LAPTOP", url, PeerPairingService.GenerateSecret()));
        }

        [Fact]
        public void Peer_new_machine_needs_a_long_enough_secret()
        {
            var svc = NewService();
            Assert.Throws<ArgumentException>(() => svc.SavePeer("LAPTOP", "https://x.example", null));
            Assert.Throws<ArgumentException>(() => svc.SavePeer("LAPTOP", "https://x.example", Convert.ToBase64String(new byte[16])));
            Assert.Empty(svc.GetPeers());
        }

        [Fact]
        public void Peer_machine_name_defaults_to_a_valid_form_of_the_computer_name()
        {
            var svc = NewService();
            Assert.True(PeerPairingService.IsValidName(svc.MachineName));

            svc.SetMachineName("Studio_1");
            Assert.Equal("Studio_1", NewService().MachineName);
            Assert.Throws<ArgumentException>(() => svc.SetMachineName("has space"));

            svc.SetMachineName("");
            Assert.Equal(PeerPairingService.DefaultMachineName(), NewService().MachineName);
        }
    }
}
