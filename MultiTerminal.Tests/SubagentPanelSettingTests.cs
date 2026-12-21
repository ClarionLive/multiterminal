using System;
using System.IO;
using System.Runtime.CompilerServices;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Settings "Display subagents in a side panel" (ticket df722d0d): off unless turned on, for new and
    /// existing installs alike (Owner, 2026-12-17).
    ///
    /// <para>WHAT IS NOT COVERED: no watcher runs here and no card is built. The two MainForm facts are
    /// source-level, scoped to each discovery handler, and only show that the gate stands before the card
    /// is built; that a real subagent then gets no card needs the running app.</para>
    /// </summary>
    public sealed class SubagentPanelSettingTests
    {
        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("   ", false)]
        [InlineData("false", false)]
        [InlineData("yes", false)]
        [InlineData("1", false)]
        [InlineData("true", true)]
        [InlineData(" TRUE ", true)]
        public void Only_a_stored_true_turns_the_cards_on(string raw, bool expected)
            => Assert.Equal(expected, SettingsService.ParseShowSubagentPanel(raw));

        [Fact]
        public void Plain_subagents_get_a_card_only_when_the_setting_allows_it()
        {
            string handler = Between(MainFormSource(), "_teamWatcher.SubagentDiscovered += (s, e) =>", "_teamWatcher.");
            int gate = handler.IndexOf("SubagentCardsWanted(", StringComparison.Ordinal);
            int build = handler.IndexOf("CreateAgentPanel(", StringComparison.Ordinal);
            Assert.True(gate >= 0, "The subagent handler must ask SubagentCardsWanted.");
            Assert.True(build > gate, "The gate must come before the card is built.");
        }

        [Fact]
        public void Team_members_get_a_new_card_only_when_the_setting_allows_it()
        {
            string handler = Between(MainFormSource(), "_teamWatcher.TeammateDiscovered += (s, e) =>", "_teamWatcher.TeamRemoved");
            int reattach = handler.IndexOf("existing.Control.AttachAgent(", StringComparison.Ordinal);
            int gate = handler.IndexOf("SubagentCardsWanted(", StringComparison.Ordinal);
            int build = handler.IndexOf("CreateAgentPanel(", StringComparison.Ordinal);
            Assert.True(reattach >= 0 && gate > reattach, "A card already showing is updated whatever the setting; the gate is for new cards.");
            Assert.True(build > gate, "The gate must come before the card is built.");
        }

        [Fact]
        public void The_gate_reads_the_setting_and_defaults_to_no_card()
        {
            string body = Between(MainFormSource(), "private bool SubagentCardsWanted(", "private static void TearDownAgentCard(");
            Assert.Contains("_settings?.GetShowSubagentPanel() == true", body, StringComparison.Ordinal);
        }

        private static string Between(string src, string start, string end)
        {
            int a = src.IndexOf(start, StringComparison.Ordinal);
            Assert.True(a >= 0, $"'{start}' is gone from MainForm.cs.");
            int b = src.IndexOf(end, a + start.Length, StringComparison.Ordinal);
            Assert.True(b > a, $"'{end}' not found after '{start}'.");
            string body = src.Substring(a, b - a);
            Assert.True(body.Length > 200, "The extracted block is too short to be the handler.");
            return body;
        }

        private static string MainFormSource()
        {
            string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile()) ?? ".", "..", "MainForm.cs"));
            Assert.True(File.Exists(path), $"MainForm.cs not found at '{path}'.");
            return File.ReadAllText(path);
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
