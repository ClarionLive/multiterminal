using System;
using System.IO;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// "Close the tab when its session exits" (ticket ec017bcb): the stored setting and the pure decision.
    /// Not covered: MainForm closing the docked tab and moving focus, TerminalDocument raising SessionExited
    /// only for a real process exit, or the Settings dialog's checkbox.
    /// </summary>
    public sealed class CloseTabOnExitTests : IDisposable
    {
        private readonly string _dir;

        public CloseTabOnExitTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"mt_closetab_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
            }
            catch
            {
                // A leaked temp folder is not worth failing a test run over.
            }
        }

        [Fact]
        public void An_unconfigured_install_goes_back_to_Home()
            => Assert.False(new SettingsService(_dir).GetCloseTabOnExit());

        [Fact]
        public void The_choice_survives_a_restart_both_ways()
        {
            new SettingsService(_dir).SetCloseTabOnExit(true);
            Assert.True(new SettingsService(_dir).GetCloseTabOnExit());

            new SettingsService(_dir).SetCloseTabOnExit(false);
            Assert.False(new SettingsService(_dir).GetCloseTabOnExit());
        }

        [Theory]
        [InlineData("true", true)]
        [InlineData(" TRUE ", true)]
        [InlineData("false", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("yes", false)]
        public void Only_a_stored_true_turns_it_on(string stored, bool expected)
            => Assert.Equal(expected, SettingsService.ParseCloseTabOnExit(stored));

        [Theory]
        [InlineData(true, false, false, 1, true)]
        [InlineData(false, false, false, 1, false)] // option off
        [InlineData(true, true, false, 1, false)] // MT is exiting
        [InlineData(true, false, true, 1, false)] // the pane was started again
        [InlineData(true, false, false, 0, false)] // nothing but its own helpers would be left
        public void The_tab_closes_only_when_every_condition_allows_it(
            bool option, bool shuttingDown, bool running, int othersStaying, bool expected)
            => Assert.Equal(expected, SessionExitTab.ShouldClose(option, shuttingDown, running, othersStaying));
    }
}
