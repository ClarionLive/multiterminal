using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MultiTerminal.Services;
using Xunit;
using Pane = MultiTerminal.Services.HelperLimitPolicy.OpenPane;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// "Max helpers at once" (ticket 6294c8d9): which limit applies, what counts against it, the refusal
    /// text, and that MainForm's spawn path checks the limit before it creates a pane.
    /// </summary>
    public sealed class HelperLimitPolicyTests
    {
        // Which limit applies (project, then global, then 4) is MaxHelpersSetting.Effective,
        // tested in MaxHelpersSettingTests.

        // ---- RefusalOrNull ----

        [Theory]
        [InlineData(0, 1)]
        [InlineData(2, 3)]
        [InlineData(3, 4)]
        public void Below_the_limit_there_is_no_refusal(int open, int limit)
        {
            Assert.Null(HelperLimitPolicy.RefusalOrNull(open, limit, "Alpha"));
        }

        [Fact]
        public void At_the_limit_the_refusal_names_count_project_limit_and_the_way_out()
        {
            string text = HelperLimitPolicy.RefusalOrNull(3, 3, "Alpha");

            Assert.NotNull(text);
            Assert.StartsWith("3 helpers are already running for project 'Alpha' (the limit is 3).", text, StringComparison.Ordinal);
            Assert.Contains("close_helper", text, StringComparison.Ordinal);
            Assert.Contains("'Max helpers at once'", text, StringComparison.Ordinal);
            Assert.Contains("No pane was created.", text, StringComparison.Ordinal);
        }

        [Fact]
        public void Above_the_limit_still_refuses_with_the_real_count()
        {
            // The Owner lowered the limit while helpers were running.
            string text = HelperLimitPolicy.RefusalOrNull(5, 2, "Alpha");
            Assert.StartsWith("5 helpers are already running for project 'Alpha' (the limit is 2).", text, StringComparison.Ordinal);
        }

        [Fact]
        public void One_helper_is_singular_and_no_project_is_said_so()
        {
            string text = HelperLimitPolicy.RefusalOrNull(1, 1, null);
            Assert.StartsWith("1 helper is already running with no project (the limit is 1).", text, StringComparison.Ordinal);
        }

        // ---- CountOpenHelpers ----

        [Fact]
        public void With_a_project_every_running_helper_of_that_project_counts_whoever_spawned_it()
        {
            var panes = new[]
            {
                new Pane(true, true, "p1", "Bob"),
                new Pane(true, true, "P1", "Alice"),     // project id match ignores case
                new Pane(true, true, "p2", "Bob"),       // other project
                new Pane(true, true, null, "Bob"),       // no project
            };

            Assert.Equal(2, HelperLimitPolicy.CountOpenHelpers(panes, "p1", "Bob"));
        }

        [Fact]
        public void Non_helpers_and_ended_helpers_do_not_count()
        {
            var panes = new[]
            {
                new Pane(false, true, "p1", null),       // the PM pane
                new Pane(false, true, "p1", null),       // another project pane
                new Pane(true, false, "p1", "Bob"),      // helper whose process ended (back on Home)
                new Pane(true, true, "p1", "Bob"),       // the one running helper
                null,
            };

            Assert.Equal(1, HelperLimitPolicy.CountOpenHelpers(panes, "p1", "Bob"));
        }

        [Fact]
        public void With_no_project_only_this_spawners_projectless_helpers_count()
        {
            var panes = new[]
            {
                new Pane(true, true, null, "Bob"),
                new Pane(true, true, "", " bob "),       // blank project; spawner match trims and ignores case
                new Pane(true, true, null, "Alice"),     // another spawner
                new Pane(true, true, "p1", "Bob"),       // Bob's helper in a project
                new Pane(true, false, null, "Bob"),      // ended
                new Pane(false, true, null, null),       // not a helper
            };

            Assert.Equal(2, HelperLimitPolicy.CountOpenHelpers(panes, null, "Bob"));
            Assert.Equal(1, HelperLimitPolicy.CountOpenHelpers(panes, "  ", "Alice"));
        }

        [Fact]
        public void With_no_project_and_no_spawner_nothing_counts()
        {
            var panes = new[] { new Pane(true, true, null, "Bob") };
            Assert.Equal(0, HelperLimitPolicy.CountOpenHelpers(panes, null, null));
        }

        // ---- The spawn path: the check runs before the pane is created, in the same UI-thread call ----

        [Fact]
        public void OnSpawnRequested_checks_the_limit_inside_the_ui_call_before_AddNewTerminal_and_returns_the_refusal()
        {
            string body = MethodBody("private async Task<(bool success, string docId, string error, string terminalName)> OnSpawnRequested(");
            Assert.True(body.Length > 2000, "OnSpawnRequested body was not extracted.");

            int invoke = body.IndexOf("Invoke(new Action(", StringComparison.Ordinal);
            int check = body.IndexOf("limitRefusal = CheckHelperLimit(limitProjectId, limitProjectName, spawnerName);", StringComparison.Ordinal);
            int add = body.IndexOf("AddNewTerminal(", StringComparison.Ordinal);
            int mcpSync = body.IndexOf("EnsureMcpConfigsForProjectWithGateway(", StringComparison.Ordinal);
            int returned = body.IndexOf("return (false, null, limitRefusal, null);", StringComparison.Ordinal);

            Assert.True(invoke >= 0, "The UI-thread Invoke was not found.");
            Assert.True(check > invoke, "The limit must be checked inside the UI-thread call that creates the pane.");
            Assert.True(add > check, "The limit must be checked before AddNewTerminal creates the pane.");
            Assert.True(mcpSync > check, "The limit must be checked before anything is written for the spawn.");
            Assert.True(returned > add, "The refusal must be returned to the caller after the UI call.");

            // Exactly one check: a second site could disagree with the first.
            int checks = Regex.Count(body, @"CheckHelperLimit\(");
            Assert.True(checks == 1, $"Expected one CheckHelperLimit call in OnSpawnRequested, found {checks}.");
        }

        [Fact]
        public void The_limit_is_read_through_ResolveHelperLimit_only()
        {
            string body = MethodBody("private string CheckHelperLimit(");
            Assert.Contains("ResolveHelperLimit(limitProjectId)", body, StringComparison.Ordinal);
            // Contents, not Documents: a helper floated into its own window is not in Documents, so it went
            // uncounted (ticket 00166111). And the Owner's phone starts are not agents' helpers.
            Assert.Contains("_dockPanel.Contents.OfType<TerminalDocument>()", body, StringComparison.Ordinal);
            Assert.DoesNotContain("GetTerminalDocuments(", body, StringComparison.Ordinal);
            Assert.Contains("d.LaunchedAsHelper && !d.StartedFromPhone", body, StringComparison.Ordinal);
            // A pane counts against the project it was limited under, else its launch project.
            Assert.Contains("d.HelperLimitProjectId ?? d.LaunchProjectId", body, StringComparison.Ordinal);
        }

        /// <summary>Ticket 00166111: "from the phone" comes from which callback was used, never from the spawner name.</summary>
        [Fact]
        public void Only_the_phone_callback_skips_the_limit_and_the_name_is_never_consulted()
        {
            string src = ReadMainFormStripped();
            Assert.Matches(@"OnSpawnRequested = \([^)]*\) =>\s*OnSpawnRequested\([^;]*fromPhone: false\);", src);
            Assert.Matches(@"OnPhoneSpawnRequested = \([^)]*\) =>\s*OnSpawnRequested\([^;]*fromPhone: true\);", src);

            string body = MethodBody("private async Task<(bool success, string docId, string error, string terminalName)> OnSpawnRequested(");
            Assert.Matches(@"if \(!fromPhone\)\s*limitRefusal = CheckHelperLimit\(", body);
            int add = body.IndexOf("AddNewTerminal(", StringComparison.Ordinal);
            int mark = body.IndexOf("StartedFromPhone = true;", StringComparison.Ordinal);
            Assert.True(add >= 0 && mark > add, "The pane must be marked after AddNewTerminal created it.");
            Assert.DoesNotContain("ClaudeRemote", body, StringComparison.Ordinal);
        }

        [Fact]
        public async System.Threading.Tasks.Task The_two_spawn_calls_reach_their_own_callbacks()
        {
            int agent = 0, phone = 0;
            var service = new MultiTerminal.MCPServer.Services.SpawnService
            {
                OnSpawnRequested = (_, _, _, _, _, _, _, _) => { agent++; return System.Threading.Tasks.Task.FromResult((true, "d", (string)null, "n")); },
                OnPhoneSpawnRequested = (name, _, _) => { phone++; return System.Threading.Tasks.Task.FromResult((true, "d", (string)null, name)); },
            };

            // An agent that types the phone's name is still an agent.
            await service.SpawnTeammateAsync("A", null, null, null, "ClaudeRemote");
            Assert.Equal((1, 0), (agent, phone));

            var result = await service.SpawnFromPhoneAsync("  B ", null, "ClaudeRemote");
            Assert.Equal((1, 1), (agent, phone));
            Assert.Equal("B", result.terminalName);
        }

        /// <summary>The phone's own route is the only caller of SpawnFromPhoneAsync, and it uses nothing else.</summary>
        [Fact]
        public void Only_the_phone_gateway_calls_SpawnFromPhoneAsync()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile()) ?? ".", ".."));
            var callers = new[] { "API", "MCPServer", "Services", "Docking", "." }
                .SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.cs", d == "." ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories))
                .Where(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && l.Contains(".SpawnFromPhoneAsync(", StringComparison.Ordinal)))
                .Select(f => Path.GetFileName(f)).ToList();
            Assert.Equal(new[] { "GatewayServiceEndpoints.cs" }, callers);

            string gateway = File.ReadAllText(Path.Combine(root, "API", "Gateway", "GatewayServiceEndpoints.cs"));
            Assert.DoesNotContain("SpawnTeammateAsync(", gateway, StringComparison.Ordinal);
        }

        [Fact]
        public void OnSpawnRequested_falls_back_to_the_containing_project_and_records_it_on_the_pane()
        {
            string body = MethodBody("private async Task<(bool success, string docId, string error, string terminalName)> OnSpawnRequested(");
            Assert.True(body.Length > 2000, "OnSpawnRequested body was not extracted.");

            int find = body.IndexOf("HelperLimitPolicy.FindLimitProject(workingDir, limitProjects)", StringComparison.Ordinal);
            int check = body.IndexOf("CheckHelperLimit(limitProjectId", StringComparison.Ordinal);
            int add = body.IndexOf("AddNewTerminal(", StringComparison.Ordinal);
            int record = body.IndexOf(".HelperLimitProjectId = limitProjectId;", StringComparison.Ordinal);

            Assert.True(find >= 0 && check > find, "The containing project must be found before the limit is checked.");
            Assert.True(record > add, "The limit project must be recorded on the pane AddNewTerminal created.");
            // The launch keeps DiscoverProject's project: the limit project never reaches AddNewTerminal.
            Assert.Contains("projectId: project?.Id,", body, StringComparison.Ordinal);
        }

        private static string MethodBody(string signature)
        {
            string src = ReadMainFormStripped();
            int start = src.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"'{signature}' not found in MainForm.cs.");

            int open = src.IndexOf('{', start);
            int depth = 0;
            for (int i = open; i < src.Length; i++)
            {
                if (src[i] == '{') depth++;
                else if (src[i] == '}' && --depth == 0) return src[open..(i + 1)];
            }

            Assert.Fail($"Braces never balanced after '{signature}'.");
            return string.Empty;
        }

        /// <summary>MainForm.cs without block comments and whole-line comments, so prose cannot satisfy a check.</summary>
        private static string ReadMainFormStripped()
        {
            string here = Path.GetDirectoryName(ThisFile()) ?? ".";
            string path = Path.GetFullPath(Path.Combine(here, "..", "MainForm.cs"));
            Assert.True(File.Exists(path), $"Could not locate MainForm.cs at '{path}'.");

            string noBlocks = Regex.Replace(File.ReadAllText(path), @"/\*.*?\*/", " ", RegexOptions.Singleline);
            return string.Join("\n", noBlocks.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        }

        // ---- FindLimitProject: which registered project a spawn folder counts against ----

        private static readonly HelperLimitPolicy.RegisteredProject[] Registered =
        {
            new("p-proj", "Proj", @"C:\work\proj"),
            new("p-proj2", "Project2", @"C:\work\project2"),
            new("p-nested", "Nested", @"C:\work\proj\tools\nested"),
        };

        [Theory]
        [InlineData(@"C:\work\proj", "p-proj")]                                   // the project root itself
        [InlineData(@"C:\work\proj\src\Lib", "p-proj")]                           // a subfolder
        [InlineData(@"C:\work\proj\.claude\worktrees\task-1234", "p-proj")]       // a task worktree
        [InlineData(@"C:\work\proj\", "p-proj")]                                  // trailing separator
        [InlineData(@"c:\WORK\Proj\SRC", "p-proj")]                               // case
        [InlineData(@"C:\work\project2\src", "p-proj2")]                          // sibling with a longer name
        [InlineData(@"C:\work\proj\tools\nested\x", "p-nested")]                  // longest prefix wins
        [InlineData(@"C:\work\proj\tools", "p-proj")]                             // above the nested one
        public void The_project_whose_folder_contains_the_spawn_folder_is_found(string workingDir, string expectedId)
        {
            Assert.Equal(expectedId, HelperLimitPolicy.FindLimitProject(workingDir, Registered)?.Id);
        }

        [Theory]
        [InlineData(@"C:\work\pro")]          // a prefix of a project's name, not a folder of it
        [InlineData(@"C:\work\projects")]     // sibling-name trap: starts with "proj" but is not under it
        [InlineData(@"C:\work")]              // above every project
        [InlineData(@"D:\work\proj")]         // another drive
        [InlineData("")]
        [InlineData(null)]
        public void A_folder_no_project_contains_has_no_limit_project(string workingDir)
        {
            Assert.Null(HelperLimitPolicy.FindLimitProject(workingDir, Registered));
        }

        [Fact]
        public void A_project_registered_with_a_trailing_separator_still_matches_on_a_segment_boundary()
        {
            var projects = new[] { new HelperLimitPolicy.RegisteredProject("p", "P", @"C:\work\proj\") };
            Assert.Equal("p", HelperLimitPolicy.FindLimitProject(@"C:\work\proj\src", projects)?.Id);
            Assert.Null(HelperLimitPolicy.FindLimitProject(@"C:\work\project2", projects));
        }

        [Fact]
        public void Rows_without_an_id_or_a_usable_path_are_ignored()
        {
            var projects = new[]
            {
                new HelperLimitPolicy.RegisteredProject(null, "NoId", @"C:\work\proj"),
                new HelperLimitPolicy.RegisteredProject("blank", "Blank", "  "),
                null,
            };
            Assert.Null(HelperLimitPolicy.FindLimitProject(@"C:\work\proj\src", projects));
        }

        private static string ThisFile([CallerFilePath] string p = "") => p;
    }
}
