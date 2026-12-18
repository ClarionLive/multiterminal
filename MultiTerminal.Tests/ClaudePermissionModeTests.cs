using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MultiTerminal.API.Controllers;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The permission mode of the Claude terminals MT starts (ticket f5ba0186): the decision, the command, and
    /// that every launch site says whether a person opened the terminal.
    /// <para>Not covered: Claude Code honouring the flag, and the two settings pages on screen.</para>
    /// </summary>
    public sealed class ClaudePermissionModeTests
    {
        private const string Id = "3f2b8c1e-0000-4000-8000-000000000001";

        [Theory]
        [InlineData(null, null, ClaudePermissionMode.Bypass, "built-in")]  // never set: as before this setting
        [InlineData(null, "auto", ClaudePermissionMode.Auto, "global")]
        [InlineData("  ", "manual", ClaudePermissionMode.Manual, "global")]
        [InlineData("bypass", "manual", ClaudePermissionMode.Bypass, "project")]
        [InlineData("manual", "bypass", ClaudePermissionMode.Manual, "project")]
        [InlineData(" AUTO ", "bypass", ClaudePermissionMode.Auto, "project")]
        public void The_project_overrides_the_global_setting_and_blank_follows_it(string project, string global, ClaudePermissionMode expected, string source)
        {
            var d = ClaudePermissionModePolicy.Decide(project, global, attended: true);
            Assert.Equal(expected, d.Mode);
            Assert.Equal(source, d.Source);
            Assert.Null(d.Note);
        }

        [Theory]
        [InlineData("manual", null)]
        [InlineData(null, "manual")]
        [InlineData("manual", "bypass")]
        public void A_launch_nobody_watches_gets_Auto_where_a_person_would_get_Manual(string project, string global)
        {
            var d = ClaudePermissionModePolicy.Decide(project, global, attended: false);
            Assert.Equal(ClaudePermissionMode.Auto, d.Mode);
            Assert.NotNull(d.Note);
        }

        [Theory]
        [InlineData("bypass", ClaudePermissionMode.Bypass)]
        [InlineData("auto", ClaudePermissionMode.Auto)]
        public void Other_choices_reach_an_unattended_launch_unchanged(string stored, ClaudePermissionMode expected)
            => Assert.Equal(expected, ClaudePermissionModePolicy.Decide(stored, null, attended: false).Mode);

        [Theory]
        [InlineData("nonsense", null, false)]
        [InlineData("nonsense", "bypass", false)]
        [InlineData(null, "nonsense", false)]
        [InlineData(null, "bypass", true)]   // the project could not be read: its choice is unknown
        [InlineData(null, null, true)]
        public void An_unusable_choice_never_ends_in_Bypass(string project, string global, bool unreadable)
        {
            var attended = ClaudePermissionModePolicy.Decide(project, global, attended: true, unreadable);
            Assert.Equal(ClaudePermissionMode.Manual, attended.Mode);
            Assert.NotNull(attended.Note);
            Assert.Equal(ClaudePermissionMode.Auto, ClaudePermissionModePolicy.Decide(project, global, attended: false, unreadable).Mode);
        }

        [Fact]
        public void Every_mode_survives_being_stored()
        {
            foreach (var mode in Enum.GetValues<ClaudePermissionMode>())
            {
                Assert.True(ClaudePermissionModePolicy.TryParse(ClaudePermissionModePolicy.ToStorage(mode), out var read));
                Assert.Equal(mode, read);
            }
        }

        [Fact]
        public void The_global_choice_is_unset_at_first_and_survives_a_restart()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"mt_permmode_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                Assert.Null(new SettingsService(dir).GetClaudePermissionMode());
                new SettingsService(dir).SetClaudePermissionMode(ClaudePermissionMode.Auto);
                Assert.Equal("auto", new SettingsService(dir).GetClaudePermissionMode());
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [Theory]
        [InlineData(ClaudePermissionMode.Bypass, " --dangerously-skip-permissions; exit")]
        [InlineData(ClaudePermissionMode.Auto, " --permission-mode auto; exit")]
        [InlineData(ClaudePermissionMode.Manual, " --permission-mode default; exit")]
        public void A_built_command_carries_exactly_the_decided_mode(ClaudePermissionMode mode, string tail)
        {
            string built = LaunchCommandBuilder.BuildClaudeCommand(null, Path.GetTempPath(), Id, "opus").AutoRunCommand;
            string command = LaunchCommandBuilder.WithPermissionMode(built, mode);
            Assert.EndsWith($" --model opus --resume {Id}{tail}", command, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(command, "--dangerously-skip-permissions|--permission-mode"));
        }

        [Fact]
        public void The_mode_can_be_set_again_and_the_model_and_extra_flags_still_find_their_place()
        {
            const string flags = " --mcp-config 'C:\\y --dangerously-skip-permissions; exit z'";
            foreach (var mode in Enum.GetValues<ClaudePermissionMode>())
            {
                string command = LaunchCommandBuilder.WithPermissionMode("claude" + flags + " --permission-mode auto; exit", mode);
                command = LaunchCommandBuilder.WithModel(command, "opus");
                command = LaunchCommandBuilder.WithExtraArgs(command, " '--verbose'");
                Assert.StartsWith($"claude{flags} '--verbose' --model opus --", command, StringComparison.Ordinal);
                Assert.EndsWith("; exit", command, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData("claude-opus-4-5", true)]
        [InlineData("claude-opus-4-20250514", true)]   // Opus 4.0: what follows is a date, not a version
        [InlineData("claude-sonnet-4-5-20250929", true)]
        [InlineData("claude-haiku-4-5", true)]
        [InlineData("claude-3-5-sonnet-20241022", true)]
        [InlineData("claude-opus-4.5", true)]
        [InlineData("claude-opus-4.6", false)]
        [InlineData("claude-opus-4-6", false)]
        [InlineData("claude-opus-4-8[1m]", false)]
        [InlineData("claude-opus-5", false)]
        [InlineData("claude-sonnet-5-5", false)]
        [InlineData("claude-haiku-5-5", false)]
        [InlineData("claude-fable-5-2", false)]
        [InlineData("opus", false)]    // an alias or an unknown shape: MT cannot tell, so it says nothing
        [InlineData("something-else", false)]
        [InlineData(null, false)]
        public void Models_auto_mode_cannot_use_are_named(string model, bool unavailable)
            => Assert.Equal(unavailable, ClaudePermissionModePolicy.WhyAutoIsUnavailable(model) != null);

        [Fact]
        public void The_model_is_read_back_from_the_command_it_was_put_in()
        {
            const string tail = " --permission-mode auto; exit";
            Assert.Equal("claude-opus-4-5", LaunchCommandBuilder.ModelOf("claude --mcp-config 'C:\\a --model x'" + " --model claude-opus-4-5 --resume " + Id + tail));
            Assert.Equal("opus", LaunchCommandBuilder.ModelOf("claude --model opus" + tail));
            Assert.Null(LaunchCommandBuilder.ModelOf("claude --mcp-config 'C:\\a --model x'" + tail));
            Assert.Null(LaunchCommandBuilder.ModelOf(null));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("codex; exit")]
        [InlineData("claude; exit")]
        [InlineData("pwsh -c x --dangerously-skip-permissions; exit")]
        public void A_command_the_builder_did_not_make_is_refused_not_started_with_no_checks(string command)
            => Assert.Throws<ArgumentException>(() => LaunchCommandBuilder.WithPermissionMode(command, ClaudePermissionMode.Manual));

        [Theory]
        [InlineData("claudePermissionMode")]
        [InlineData("claude_permission_mode")]
        [InlineData("CLAUDEPERMISSIONMODE")]
        public void An_agent_cannot_change_it_through_update_project(string field)
        {
            Assert.NotNull(ProjectContextController.PermissionModeFieldError(field));
            Assert.Null(ProjectContextController.PermissionModeFieldError("name"));
        }

        [Fact]
        public void An_agent_cannot_drop_it_by_deleting_the_project()
        {
            Assert.NotNull(ProjectContextController.PermissionModeDeleteError(new MultiTerminal.Models.Project { ClaudePermissionMode = "manual" }));
            Assert.Null(ProjectContextController.PermissionModeDeleteError(new MultiTerminal.Models.Project()));
            Assert.Null(ProjectContextController.PermissionModeDeleteError(null));   // unknown id: the delete answers 404
            Assert.Matches(@"PermissionModeDeleteError\(_projectDb\.GetRichProject\(projectId\)\);\s*if \(ownerOnly != null\)\s*return Problem\([^;]*;\s*var result = _broker\.DeleteProject\(", SourceCode("API", Path.Combine("Controllers", "ProjectContextController.cs")));
        }

        [Theory]
        [InlineData(ClaudePermissionMode.Bypass, "bypassPermissions")]
        [InlineData(ClaudePermissionMode.Auto, "auto")]
        [InlineData(ClaudePermissionMode.Manual, "default")]
        public void A_headless_agent_gets_the_matching_value(ClaudePermissionMode mode, string expected)
            => Assert.Equal(expected, ClaudePermissionModePolicy.ToCliValue(mode));

        [Fact]
        public void Every_headless_agent_is_started_with_a_decided_mode()
        {
            var spawns = Regex.Matches(MainFormCode(), @"agent\.SpawnAsync\((?<args>[^;]*);").Select(m => m.Groups["args"].Value).ToList();
            Assert.Equal(2, spawns.Count);   // POST api/spawn/agent and the gloss writer
            Assert.All(spawns, s => Assert.Matches(@"permissionMode: (agent|gloss)PermissionMode,", s));
        }

        [Fact]
        public void The_Oracle_does_not_hard_code_a_mode()
        {
            string src = SourceCode("Services", "OracleService.cs");
            Assert.DoesNotContain("--dangerously-skip-permissions", src, StringComparison.Ordinal);
            Assert.Matches(@"LaunchCommandBuilder\.PermissionFlag\(\s*ClaudePermissionModePolicy\.Decide\(null, SettingsService\.Default\?\.GetClaudePermissionMode\(\), attended: false\)", src);
        }

        // Source checks: the launch sites need a live form. Comment lines are removed first.
        [Fact]
        public void Every_place_that_builds_a_Claude_command_passes_it_through_the_one_method_and_says_who_opened_it()
        {
            string src = MainFormCode();
            int builds = Regex.Count(src, @"LaunchCommandBuilder\.(BuildCommand|BuildClaudeCommand)\(");
            var calls = Regex.Matches(src, @"(?<!string |LaunchCommand )WithLaunchExtraArgs\((?<args>[^;]*);").Select(m => m.Groups["args"].Value).ToList();
            Assert.True(builds >= 6, $"only {builds} build sites found; the pattern no longer matches MainForm");

            // The method's own overloads hand "attended" on; every real site states true or false.
            var sites = calls.Where(c => !c.Contains("launchLabel, attended", StringComparison.Ordinal)).ToList();
            Assert.All(sites, c => Assert.Matches(@"attended: (true|false)\)$", c));
            Assert.Equal(2, sites.Count(c => c.Contains("attended: false", StringComparison.Ordinal)));   // a helper, a resumed helper
            Assert.All(sites.Where(c => c.Contains("helper '", StringComparison.Ordinal)), c => Assert.Contains("attended: false", c, StringComparison.Ordinal));
            // A project launch builds at two places (new, resume) and goes through once.
            Assert.Equal(builds - 1, sites.Count);
        }

        [Fact]
        public void The_one_method_sets_the_mode_before_anything_can_return()
        {
            string src = MainFormCode();
            int start = src.IndexOf("private string WithLaunchExtraArgs(", StringComparison.Ordinal);
            Assert.True(start >= 0);
            string body = src.Substring(start, src.IndexOf("\n        }\n", start, StringComparison.Ordinal) - start);
            int set = body.IndexOf("LaunchCommandBuilder.WithPermissionMode(", StringComparison.Ordinal);
            Assert.True(set > 0 && set < body.IndexOf("return", StringComparison.Ordinal));
        }

        private static string MainFormCode() => SourceCode("MainForm.cs");

        private static string SourceCode(string first, string second = null, [CallerFilePath] string here = null)
        {
            string src = File.ReadAllText(Path.Combine(Path.GetDirectoryName(here), "..", first, second ?? string.Empty).TrimEnd('\\', '/')).Replace("\r\n", "\n", StringComparison.Ordinal);
            return string.Join("\n", src.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        }
    }
}
