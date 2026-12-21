using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using MultiTerminal.Models;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The project settings save path (ticket e20e2ce0), against a real temp SQLite DB and a real temp
    /// project folder with a .claude/project.json.
    ///
    /// <para>Not covered: the form itself (that it sends these fields), the broker's re-read after a rename
    /// (the stub host only records that it was asked) and the gateway (only that the service asks for a
    /// sync, and with which names).</para>
    /// </summary>
    public sealed class ProjectSettingsServiceTests : IDisposable
    {
        private readonly string _testDbPath;
        private readonly string _projectDir;
        private readonly ProjectDatabase _db;
        private readonly ProjectService _projectService;
        private readonly StubHost _host = new StubHost();
        private readonly ProjectSettingsService _service;

        public ProjectSettingsServiceTests()
        {
            _testDbPath = Path.Combine(Path.GetTempPath(), $"multiterminal_psettings_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _testDbPath);
            _projectDir = Path.Combine(Path.GetTempPath(), $"mt_psettings_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_projectDir);
            _db = new ProjectDatabase();
            _projectService = new ProjectService(_db);
            _service = new ProjectSettingsService(_db, _projectService, _host);
        }

        public void Dispose()
        {
            _projectService.Dispose();
            _db.Dispose();
            SQLiteConnection.ClearAllPools();
            foreach (var f in new[] { _testDbPath, _testDbPath + "-wal", _testDbPath + "-shm" })
            {
                if (File.Exists(f)) File.Delete(f);
            }
            if (Directory.Exists(_projectDir)) Directory.Delete(_projectDir, recursive: true);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            GC.SuppressFinalize(this);
        }

        private Project Seed(string claudeProfile = null)
        {
            var project = Project.Create("SettingsProj", _projectDir);
            project.ClaudeProfile = claudeProfile;
            _projectService.SaveProject(project);
            return project;
        }

        private ProjectSettingsUpdate UpdateFor(Project p, params (string Field, string Value)[] fields)
        {
            var u = new ProjectSettingsUpdate { ProjectId = p.Id };
            foreach (var (field, value) in fields) u.Fields[field] = value;
            return u;
        }

        private string ProjectJsonText() => File.ReadAllText(Path.Combine(_projectDir, ".claude", "project.json"));

        [Fact]
        public void Only_changed_fields_are_written_and_reported()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p,
                ("buildCommand", "dotnet build"),
                ("projectType", "dotnet"),
                ("name", "SettingsProj"))); // unchanged

            Assert.True(result.Success, result.Error);
            Assert.Equal(new[] { "buildCommand", "projectType" }, result.ChangedFields.OrderBy(f => f, StringComparer.Ordinal));
            var stored = _db.GetRichProject(p.Id);
            Assert.Equal("dotnet build", stored.BuildCommand);
            Assert.Equal("dotnet", stored.ProjectType);
            Assert.Empty(_host.Renames); // the name did not change, so the host was not told of a rename
            Assert.Equal(1, _host.NotifyCount);
        }

        /// <summary>
        /// The form's "applies at next launch" message (item 2) follows what the save actually changed: a
        /// launch-time field says so, a field running terminals pick up at once does not.
        /// </summary>
        [Fact]
        public void Only_a_launch_time_change_is_reported_as_applying_at_next_launch()
        {
            var p = Seed();
            var buildOnly = _service.Save(UpdateFor(p, ("buildCommand", "dotnet build")));
            var quiet = _service.Save(UpdateFor(p, ("quietStart", "true")));

            Assert.True(buildOnly.Success, buildOnly.Error);
            Assert.True(quiet.Success, quiet.Error);
            Assert.False(buildOnly.AppliesAtNextLaunch);
            Assert.True(quiet.AppliesAtNextLaunch);
            Assert.Subset(
                new HashSet<string>(ProjectSettingsService.EditableFields, StringComparer.Ordinal),
                new HashSet<string>(ProjectSettingsSaveResult.LaunchTimeFields, StringComparer.Ordinal));
        }

        /// <summary>
        /// GitHub #77: an icon the pages cannot show (an image path) and a colour that is not one are refused
        /// with the reason and nothing is written; an old stored value the user did not touch does not block
        /// an unrelated save. Falsified: removing either check in Save turns the matching refusal red.
        /// </summary>
        [Fact]
        public void An_unshowable_icon_or_colour_is_refused_but_an_untouched_one_does_not_block()
        {
            var p = Seed();

            var badIcon = _service.Save(UpdateFor(p, ("icon", @"M:\x.ico"), ("isPinned", "true")));
            Assert.False(badIcon.Success);
            Assert.Contains("Image files are not supported", badIcon.Error);
            Assert.False(_db.GetRichProject(p.Id).IsPinned);

            var badColor = _service.Save(UpdateFor(p, ("iconColor", "blurple")));
            Assert.False(badColor.Success);
            Assert.Contains("not a colour", badColor.Error);

            Assert.True(_db.UpdateProjectField(p.Id, "icon", @"M:\old.ico"));
            var unrelated = _service.Save(UpdateFor(p, ("icon", @"M:\old.ico"), ("isPinned", "true")));
            Assert.True(unrelated.Success, unrelated.Error);
        }

        /// <summary>
        /// The retired Project Manager edit re-saved the row from project.json, which has no gitAutoCommit,
        /// and so reset Auto-commit to off right after the dialog set it. A save that changes a project.json
        /// field must leave the stored Auto-commit alone. The form no longer offers Auto-commit (GitHub #79),
        /// so it is set on the row directly. Falsified (before #79): routing SyncProjectJson through
        /// ProjectService.SaveProject(LoadProject(path)) turned the first assertion red.
        /// </summary>
        [Fact]
        public void Auto_commit_survives_a_save_that_also_rewrites_project_json()
        {
            var p = Seed();
            Assert.True(_db.UpdateProjectField(p.Id, "gitAutoCommit", "true"));
            var result = _service.Save(UpdateFor(p, ("isPinned", "true")));

            Assert.True(result.Success, result.Error);
            Assert.True(_db.GetRichProject(p.Id).GitAutoCommit);
            Assert.True(_db.GetRichProject(p.Id).IsPinned);
            Assert.True(_projectService.LoadProject(_projectDir).IsPinned); // the file was written too
        }

        [Fact]
        public void Choosing_Default_clears_the_Claude_profile_in_the_row_and_the_file()
        {
            var p = Seed(claudeProfile: "Work");
            Assert.Contains("\"claudeProfile\"", ProjectJsonText()); // precondition: the file names it

            var result = _service.Save(UpdateFor(p, ("claudeProfile", "Default")));

            Assert.True(result.Success, result.Error);
            Assert.Null(_db.GetRichProject(p.Id).ClaudeProfile);
            Assert.DoesNotContain("\"claudeProfile\"", ProjectJsonText());
        }

        [Fact]
        public void A_field_the_form_may_not_write_rejects_the_whole_save()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("buildCommand", "make"), ("path", @"C:\elsewhere")));

            Assert.False(result.Success);
            Assert.Contains("path", result.Error);
            Assert.Null(_db.GetRichProject(p.Id).BuildCommand); // nothing before it was written
            Assert.Equal(0, _host.NotifyCount);
        }

        [Fact]
        public void A_blank_name_rejects_the_whole_save()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("deployCommand", "deploy.ps1"), ("name", "  ")));

            Assert.False(result.Success);
            Assert.Equal("SettingsProj", _db.GetRichProject(p.Id).Name);
            Assert.Null(_db.GetRichProject(p.Id).DeployCommand);
        }

        [Fact]
        public void A_rename_lands_in_the_row_and_the_host_is_told_the_previous_name()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("name", "Renamed")));

            Assert.True(result.Success, result.Error);
            Assert.Equal(new[] { (p.Id, "SettingsProj") }, _host.Renames);
            Assert.Equal("Renamed", _db.GetRichProject(p.Id).Name);
        }

        /// <summary>
        /// A rename is written inside the save's transaction, so the stale-form check covers it like any other
        /// field: renaming in the form after an agent renamed the project elsewhere is refused, and the agent's
        /// name stands. (Pipeline Run 2: the rename used to go through the broker after the commit, outside the
        /// check.) Falsified: skipping the baseline check in Save turned this red at the first assertion.
        /// </summary>
        [Fact]
        public void A_rename_that_collides_with_a_rename_made_elsewhere_is_refused()
        {
            var p = Seed();
            var loaded = Snapshot(p);
            _db.UpdateProjectField(p.Id, "name", "RenamedByAgent");

            var result = _service.Save(FormSave(loaded, ("name", "RenamedInForm")));

            Assert.False(result.Success);
            Assert.True(result.Conflict);
            Assert.Equal("RenamedByAgent", _db.GetRichProject(p.Id).Name);
            Assert.Empty(_host.Renames);
        }

        /// <summary>
        /// The broker's re-read after a rename runs once the save has committed. If it throws, the save is
        /// still a success (with a warning), and the steps after it still run: the change notification and the
        /// project.json sync. Falsified: removing the try/catch around ProjectRenamed in Save made the
        /// exception escape (red at the Save call).
        /// </summary>
        [Fact]
        public void A_failure_after_the_commit_is_a_warning_not_a_failed_save()
        {
            var p = Seed();
            _host.ThrowOnRename = new System.Data.SQLite.SQLiteException("database is locked");

            var result = _service.Save(UpdateFor(p, ("name", "Renamed"), ("currentVersion", "2.0.0")));

            Assert.True(result.Success, result.Error);
            Assert.Contains(result.Warnings, w => w.Contains("database is locked", StringComparison.Ordinal));
            Assert.Equal("Renamed", _db.GetRichProject(p.Id).Name);
            Assert.Equal("2.0.0", _projectService.LoadProject(_projectDir).CurrentVersion);
            Assert.Equal(1, _host.NotifyCount);
        }

        /// <summary>
        /// When the form could not load the project's lists, the page shows them empty and posts [] for each.
        /// That must not be read as "the user deleted every row". Falsified: letting ListEdit return the
        /// incoming list when the baseline list is null deleted the stored agent (red at the last assertion).
        /// </summary>
        [Fact]
        public void A_list_the_form_could_not_load_is_never_saved()
        {
            var p = Seed();
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });
            var loaded = Snapshot(p);
            loaded.Agents = null;   // as ProjectSettingsForm.SendLoad leaves it when GetProjectContext throws

            var u = FormSave(new ProjectSettingsBaseline
            {
                Project = loaded.Project, Agents = new List<ProjectAgent>(), SpecialistAgents = loaded.SpecialistAgents,
                McpServers = loaded.McpServers, Skills = loaded.Skills, Paths = loaded.Paths, Prompts = loaded.Prompts,
            }, ("buildCommand", "dotnet build"));
            u.Baseline = loaded;
            var result = _service.Save(u);

            Assert.True(result.Success, result.Error);
            Assert.Equal("dotnet build", _db.GetRichProject(p.Id).BuildCommand);
            Assert.Equal("Kept", _db.GetProjectAgents(p.Id).Single().AgentName);
        }

        /// <summary>
        /// A blank stored Version loads as "0.1.0". The stored side of the conflict check must be read the same
        /// way, or every Version edit on such a project is refused as "changed elsewhere". Falsified: comparing
        /// the raw stored value turned this red at the first assertion.
        /// </summary>
        [Fact]
        public void A_blank_stored_version_can_still_be_edited()
        {
            var p = Seed();
            _db.UpdateProjectField(p.Id, "currentVersion", "");
            var loaded = Snapshot(p);

            var result = _service.Save(FormSave(loaded, ("currentVersion", "1.0.0")));

            Assert.True(result.Success, result.Error);
            Assert.Equal("1.0.0", _db.GetRichProject(p.Id).CurrentVersion);
        }

        [Fact]
        public void Lists_are_diff_saved_and_a_foreign_row_id_is_never_touched()
        {
            var p = Seed();
            var other = Project.Create("Other", Path.Combine(_projectDir, "other"));
            _db.SaveRichProject(other);
            int foreignPathId = _db.SaveProjectPath(new ProjectPath { ProjectId = other.Id, PathType = "docs", PathValue = @"C:\theirs" });

            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Old", Role = "dev" });
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });

            var u = UpdateFor(p);
            u.Agents = new List<ProjectAgent> { new ProjectAgent { AgentName = "Kept", Role = "lead" }, new ProjectAgent { AgentName = "New" } };
            // Claims the other project's row id: must be inserted as a new row for this project instead.
            u.Paths = new List<ProjectPath> { new ProjectPath { Id = foreignPathId, PathType = "docs", PathValue = @"C:\mine" } };

            var result = _service.Save(u);

            Assert.True(result.Success, result.Error);
            var agents = _db.GetProjectAgents(p.Id).ToDictionary(a => a.AgentName, a => a.Role);
            Assert.Equal(new[] { "Kept", "New" }, agents.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal("lead", agents["Kept"]);
            Assert.Equal(@"C:\theirs", _db.GetProjectPaths(other.Id).Single().PathValue);
            Assert.Equal(@"C:\mine", _db.GetProjectPaths(p.Id).Single().PathValue);
        }

        /// <summary>
        /// What the form loads, saved back untouched, writes nothing. This is the form's real round trip
        /// (BuildLoad, then the page's save message, then Save) and covers the normalizations the two sides
        /// must agree on: status case, a stored Claude profile this machine lacks, null quiet start, blank
        /// optional text. Falsified: making ReadField return the raw nullable QuietStart (null, where the form
        /// sends "false") turned this red and nothing else. Returning the raw Status instead would NOT: status
        /// is compared ignoring case, so "Parked" and "parked" are already the same value to the service.
        /// </summary>
        [Fact]
        public void An_untouched_form_save_writes_nothing()
        {
            var p = Seed(claudeProfile: "NotOnThisMachine");
            _db.UpdateProjectField(p.Id, "status", "Parked");
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });
            var stored = _db.GetRichProject(p.Id);
            var lists = new ProjectContextService(_db).GetProjectContext(p.Id);

            string load = MultiTerminal.ProjectSettings.ProjectSettingsPayload.BuildLoad(
                stored, lists, new MultiTerminal.ProjectSettings.ProjectSettingsOptions(), isDark: true);
            using var loadDoc = System.Text.Json.JsonDocument.Parse(load);
            var save = new Dictionary<string, object>
            {
                ["type"] = "save",
                ["fields"] = loadDoc.RootElement.GetProperty("fields"),
                ["agents"] = loadDoc.RootElement.GetProperty("lists").GetProperty("agents"),
                ["mcpServers"] = loadDoc.RootElement.GetProperty("lists").GetProperty("mcpServers"),
            };
            using var saveDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(save));

            var result = _service.Save(MultiTerminal.ProjectSettings.ProjectSettingsPayload.ParseSave(p.Id, saveDoc.RootElement));

            Assert.True(result.Success, result.Error);
            Assert.Empty(result.ChangedFields);
            Assert.False(result.McpServersChanged);
            Assert.Equal("NotOnThisMachine", _db.GetRichProject(p.Id).ClaudeProfile);
            Assert.Equal("Kept", _db.GetProjectAgents(p.Id).Single().AgentName);
        }

        [Fact]
        public void The_gateway_is_synced_only_when_MCP_servers_change()
        {
            var p = Seed();
            var u = UpdateFor(p);
            u.McpServers = new List<ProjectMcpServer>
            {
                new ProjectMcpServer { ServerName = "on", IsEnabled = true },
                new ProjectMcpServer { ServerName = "off", IsEnabled = false },
            };
            Assert.True(_service.Save(u).Success);
            Assert.Single(_host.GatewaySyncs);
            Assert.Equal(new[] { "on" }, _host.GatewaySyncs[0].OrderBy(n => n, StringComparer.Ordinal));

            // The same list again changes nothing, so no second sync.
            var again = _service.Save(u);
            Assert.True(again.Success);
            Assert.False(again.McpServersChanged);
            Assert.Single(_host.GatewaySyncs);
        }

        // What the form holds after loading: the stored project and lists, as ProjectSettingsForm.SendLoad keeps them.
        private ProjectSettingsBaseline Snapshot(Project p)
        {
            var lists = new ProjectContextService(_db).GetProjectContext(p.Id);
            return new ProjectSettingsBaseline
            {
                Project = _db.GetRichProject(p.Id),
                Agents = lists.Agents, SpecialistAgents = lists.SpecialistAgents, McpServers = lists.McpServers,
                Skills = lists.Skills, Paths = lists.Paths, Prompts = lists.Prompts,
            };
        }

        // The page's save: every field and every list as loaded, with the user's edits applied on top.
        private static ProjectSettingsUpdate FormSave(ProjectSettingsBaseline b, params (string Field, string Value)[] edits)
        {
            var u = new ProjectSettingsUpdate
            {
                ProjectId = b.Project.Id,
                Baseline = b,
                Agents = b.Agents.Select(a => new ProjectAgent { AgentName = a.AgentName, Role = a.Role, PreferredModel = a.PreferredModel }).ToList(),
                SpecialistAgents = b.SpecialistAgents.ToList(),
                McpServers = b.McpServers.ToList(),
                Skills = b.Skills.ToList(),
                Paths = b.Paths.ToList(),
                Prompts = b.Prompts.ToList(),
            };
            foreach (var field in ProjectSettingsService.EditableFields)
                u.Fields[field] = ProjectSettingsService.ReadField(b.Project, field) ?? string.Empty;
            foreach (var (field, value) in edits)
                u.Fields[field] = value;
            return u;
        }

        /// <summary>
        /// The form is modeless and can stay open for hours while a task's completion writes the changelog and
        /// an agent adds a project agent over REST. Saving an unrelated edit must keep both: only what the user
        /// changed against what the form loaded is written. Falsified: skipping the baseline check in Save
        /// (the pre-fix two-way compare) turned this red at ChangedFields, which then also held changeLog:
        /// the stale copy was being written back.
        /// </summary>
        [Fact]
        public void A_stale_form_keeps_what_was_changed_elsewhere_after_it_loaded()
        {
            var p = Seed();
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });
            var loaded = Snapshot(p);

            _db.UpdateProjectField(p.Id, "changeLog", "v0.2.0: written by task completion");
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "AddedElsewhere", Role = "qa" });

            var result = _service.Save(FormSave(loaded, ("buildCommand", "dotnet build")));

            Assert.True(result.Success, result.Error);
            Assert.Equal(new[] { "buildCommand" }, result.ChangedFields);
            var stored = _db.GetRichProject(p.Id);
            Assert.Equal("dotnet build", stored.BuildCommand);
            Assert.Equal("v0.2.0: written by task completion", stored.ChangeLog);
            Assert.Equal(new[] { "AddedElsewhere", "Kept" }, _db.GetProjectAgents(p.Id).Select(a => a.AgentName).OrderBy(n => n, StringComparer.Ordinal));
        }

        /// <summary>
        /// When the user edited a setting that was ALSO changed elsewhere after the form loaded, neither copy
        /// can be assumed right: the save is refused and writes nothing, not even the user's other edits.
        /// Falsified: skipping the baseline check in Save turned this red at the first assertion (the save
        /// succeeded and overwrote "elsewhere").
        /// </summary>
        [Fact]
        public void An_edit_that_collides_with_a_change_made_elsewhere_is_refused_and_writes_nothing()
        {
            var p = Seed();
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });
            var loaded = Snapshot(p);

            _db.UpdateProjectField(p.Id, "buildCommand", "elsewhere");
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "AddedElsewhere" });

            var u = FormSave(loaded, ("buildCommand", "mine"), ("deployCommand", "deploy.ps1"));
            u.Agents.Add(new ProjectAgent { AgentName = "AddedHere" });
            var result = _service.Save(u);

            Assert.False(result.Success);
            Assert.True(result.Conflict);
            Assert.Contains("buildCommand", result.Error);
            Assert.Contains("agents", result.Error);
            var stored = _db.GetRichProject(p.Id);
            Assert.Equal("elsewhere", stored.BuildCommand);
            Assert.Null(stored.DeployCommand);
            Assert.Equal(new[] { "AddedElsewhere", "Kept" }, _db.GetProjectAgents(p.Id).Select(a => a.AgentName).OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal(0, _host.NotifyCount);
        }

        /// <summary>
        /// A save that fails partway leaves the project exactly as it was: the scalars and the lists written
        /// before the failure are rolled back with it. The failure is real, not simulated: a trigger makes the
        /// database refuse the prompt insert, which runs after the scalars, agents and skills are written.
        /// Falsified: taking the BeginTransaction/Commit out of ProjectDatabase.RunInTransaction turned this red
        /// at the buildCommand assertion ("dotnet build" had been written before the prompt insert failed).
        /// </summary>
        [Fact]
        public void A_save_that_fails_partway_writes_nothing()
        {
            var p = Seed();
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Kept", Role = "dev" });
            using (var raw = new SQLiteConnection($"Data Source={_testDbPath}"))
            {
                raw.Open();
                using var trigger = new SQLiteCommand(
                    "CREATE TRIGGER refuse_prompts BEFORE INSERT ON project_prompts BEGIN SELECT RAISE(ABORT, 'refused by test'); END;", raw);
                trigger.ExecuteNonQuery();
            }

            var u = UpdateFor(p, ("buildCommand", "dotnet build"));
            u.Agents = new List<ProjectAgent> { new ProjectAgent { AgentName = "Replacement" } };
            u.Prompts = new List<ProjectPromptEntry> { new ProjectPromptEntry { PromptType = "start", PromptText = "hello" } };
            var result = _service.Save(u);

            Assert.False(result.Success);
            Assert.Contains("Nothing was saved", result.Error);
            Assert.Null(_db.GetRichProject(p.Id).BuildCommand);
            Assert.Equal("Kept", _db.GetProjectAgents(p.Id).Single().AgentName);
            Assert.Empty(_db.GetProjectPrompts(p.Id));
        }

        /// <summary>
        /// The GitHub watch settings (task 92eeeb47) start off for an existing project and round-trip
        /// through the form's save path; an unknown mode or interval saves as off, never as a guess.
        /// </summary>
        [Fact]
        public void GitHub_watch_settings_start_off_and_round_trip_through_the_form()
        {
            var p = Seed();
            var before = _db.GetRichProject(p.Id);
            Assert.Equal(GitHubWatchMode.Off, before.GitHubWatchMode);
            Assert.False(before.GitHubCheckOnStart);
            Assert.Equal(GitHubCheckInterval.Off, before.GitHubCheckInterval);

            var on = _service.Save(UpdateFor(p,
                ("gitHubWatchMode", "board"), ("gitHubCheckOnStart", "true"), ("gitHubCheckInterval", "1h")));
            Assert.True(on.Success, on.Error);
            var after = _db.GetRichProject(p.Id);
            Assert.Equal(GitHubWatchMode.Board, after.GitHubWatchMode);
            Assert.True(after.GitHubCheckOnStart);
            Assert.Equal(GitHubCheckInterval.Hour1, after.GitHubCheckInterval);

            var junk = _service.Save(UpdateFor(p, ("gitHubWatchMode", "everything"), ("gitHubCheckInterval", "5s")));
            Assert.True(junk.Success, junk.Error);
            var cleared = _db.GetRichProject(p.Id);
            Assert.Equal(GitHubWatchMode.Off, cleared.GitHubWatchMode);
            Assert.Equal(GitHubCheckInterval.Off, cleared.GitHubCheckInterval);
        }

        /// <summary>
        /// Turning GitHub watching back on, or changing the repository URL, forgets the old baseline
        /// (pipeline Run 1): it covers a gap nobody watched, and everything created in it would become
        /// cards. Changing only the interval keeps it.
        /// </summary>
        [Fact]
        public void Turning_GitHub_watching_back_on_or_changing_the_repo_starts_a_fresh_baseline()
        {
            var p = Seed();
            Assert.True(_service.Save(UpdateFor(p, ("gitHubWatchMode", "board"), ("gitRepoUrl", "https://github.com/o/r"))).Success);
            _db.RecordGitHubWatchCheck(p.Id, "o/r", 40, null);

            Assert.True(_service.Save(UpdateFor(p, ("gitHubCheckInterval", "1h"))).Success);
            Assert.Equal(40, _db.GetGitHubWatchState(p.Id, "o/r").Baseline);   // unrelated change keeps it

            Assert.True(_service.Save(UpdateFor(p, ("gitHubWatchMode", "off"))).Success);
            Assert.Equal(40, _db.GetGitHubWatchState(p.Id, "o/r").Baseline);   // turning off keeps it
            Assert.True(_service.Save(UpdateFor(p, ("gitHubWatchMode", "notify"))).Success);
            Assert.Null(_db.GetGitHubWatchState(p.Id, "o/r").Baseline);        // back on: fresh

            _db.RecordGitHubWatchCheck(p.Id, "o/r", 50, null);
            Assert.True(_service.Save(UpdateFor(p, ("gitRepoUrl", "https://github.com/o/other"))).Success);
            Assert.Null(_db.GetGitHubWatchState(p.Id, "o/r").Baseline);        // repo changed: fresh
        }

        /// <summary>Ticket a923589f: Also watch saves as one repository per line, an unrelated save leaves it alone, a blank clears it.</summary>
        [Fact]
        public void Also_watch_saves_one_repository_per_line_and_an_unrelated_save_keeps_it()
        {
            var p = Seed();
            Assert.Null(_db.GetRichProject(p.Id).GitHubExtraRepos);

            var set = _service.Save(UpdateFor(p, ("gitHubExtraRepos", " o/second, https://github.com/o/third \r\n\r\nnot a repo ")));
            Assert.True(set.Success, set.Error);
            Assert.Contains("gitHubExtraRepos", set.ChangedFields);
            Assert.Equal("o/second\nhttps://github.com/o/third\nnot a repo", _db.GetRichProject(p.Id).GitHubExtraRepos);   // an unreadable line still saves

            var other = _service.Save(UpdateFor(p, ("buildCommand", "dotnet build")));
            Assert.True(other.Success, other.Error);
            Assert.DoesNotContain("gitHubExtraRepos", other.ChangedFields);
            Assert.Equal("o/second\nhttps://github.com/o/third\nnot a repo", _db.GetRichProject(p.Id).GitHubExtraRepos);

            var same = _service.Save(UpdateFor(p, ("gitHubExtraRepos", "o/second\nhttps://github.com/o/third\nnot a repo")));
            Assert.DoesNotContain("gitHubExtraRepos", same.ChangedFields);   // typed another way, same list

            Assert.True(_service.Save(UpdateFor(p, ("gitHubExtraRepos", "  \n "))).Success);
            Assert.Null(_db.GetRichProject(p.Id).GitHubExtraRepos);
        }

        [Fact]
        public void A_save_that_would_watch_more_than_ten_repositories_is_refused_and_writes_nothing()
        {
            var p = Seed();
            string eleven = string.Join("\n", Enumerable.Range(1, 11).Select(i => "o/r" + i));

            var result = _service.Save(UpdateFor(p, ("buildCommand", "x"), ("gitHubExtraRepos", eleven)));

            Assert.False(result.Success);
            Assert.Contains("at most 10", result.Error);
            Assert.Null(_db.GetRichProject(p.Id).GitHubExtraRepos);
            Assert.Null(_db.GetRichProject(p.Id).BuildCommand);

            Assert.True(_service.Save(UpdateFor(p, ("gitHubExtraRepos", string.Join("\n", Enumerable.Range(1, 9).Select(i => "o/r" + i))))).Success);   // ten with the Repository URL
            Assert.True(_service.Save(UpdateFor(p, ("gitRepoUrl", "o/primary"))).Success);
            Assert.False(_service.Save(UpdateFor(p, ("gitHubExtraRepos", eleven))).Success);
        }

        /// <summary>
        /// A repository that moves between Repository URL and Also watch in one save keeps its baseline: the
        /// two writes are judged together, not one after the other (ticket a923589f).
        /// </summary>
        [Fact]
        public void Swapping_a_repository_between_the_Repository_URL_and_Also_watch_keeps_both_baselines()
        {
            var p = Seed();
            Assert.True(_service.Save(UpdateFor(p, ("gitHubWatchMode", "board"), ("gitRepoUrl", "https://github.com/o/a"), ("gitHubExtraRepos", "o/b"))).Success);
            _db.RecordGitHubWatchCheck(p.Id, "o/a", 40, null);
            _db.RecordGitHubWatchCheck(p.Id, "o/b", 50, null);

            var swap = _service.Save(UpdateFor(p, ("gitRepoUrl", "https://github.com/o/b"), ("gitHubExtraRepos", "o/a")));
            Assert.True(swap.Success, swap.Error);
            Assert.Equal(40, _db.GetGitHubWatchState(p.Id, "o/a").Baseline);
            Assert.Equal(50, _db.GetGitHubWatchState(p.Id, "o/b").Baseline);

            // Replace one and drop the other: only those two lose theirs, and a new one has none yet.
            Assert.True(_service.Save(UpdateFor(p, ("gitRepoUrl", "https://github.com/o/c"), ("gitHubExtraRepos", "o/a"))).Success);
            Assert.Null(_db.GetGitHubWatchState(p.Id, "o/b").Baseline);
            Assert.Equal(40, _db.GetGitHubWatchState(p.Id, "o/a").Baseline);
        }

        /// <summary>Ticket b0d2f090: the two model fields save through UpdateProjectField, blank clears to NULL, and apply at the next launch.</summary>
        [Fact]
        public void Model_fields_save_clear_and_apply_at_next_launch()
        {
            var p = Seed();
            Assert.Null(_db.GetRichProject(p.Id).ClaudeModel);

            var set = _service.Save(UpdateFor(p, ("claudeModel", " fable "), ("claudeHelperModel", "default"), ("claudeSubagentModel", " haiku "), ("claudePermissionMode", " Manual ")));
            Assert.True(set.Success, set.Error);
            Assert.True(set.AppliesAtNextLaunch);
            var row = _db.GetRichProject(p.Id);
            Assert.Equal("fable", row.ClaudeModel);
            Assert.Equal("default", row.ClaudeHelperModel);
            Assert.Equal("haiku", row.ClaudeSubagentModel);
            Assert.Equal("manual", row.ClaudePermissionMode);

            var bad = _service.Save(UpdateFor(p, ("claudePermissionMode", "yolo")));
            Assert.False(bad.Success);
            Assert.Equal("manual", _db.GetRichProject(p.Id).ClaudePermissionMode);

            var cleared = _service.Save(UpdateFor(p, ("claudeModel", ""), ("claudeHelperModel", "  "), ("claudeSubagentModel", ""), ("claudePermissionMode", "")));
            Assert.True(cleared.Success, cleared.Error);
            row = _db.GetRichProject(p.Id);
            Assert.Null(row.ClaudeModel);
            Assert.Null(row.ClaudeHelperModel);
            Assert.Null(row.ClaudeSubagentModel);
            Assert.Null(row.ClaudePermissionMode);
        }

        /// <summary>Ticket 6294c8d9: Max helpers at once round-trips, blank clears it to NULL (use global).</summary>
        [Fact]
        public void Max_helpers_round_trips_and_blank_returns_to_the_global_setting()
        {
            var p = Seed();
            Assert.Null(_db.GetRichProject(p.Id).MaxHelpers);

            var set = _service.Save(UpdateFor(p, ("maxHelpers", " 7 ")));
            Assert.True(set.Success, set.Error);
            Assert.Equal(7, _db.GetRichProject(p.Id).MaxHelpers);
            Assert.Contains("maxHelpers", set.ChangedFields);
            Assert.False(set.AppliesAtNextLaunch); // read at the next spawn, not at launch

            var cleared = _service.Save(UpdateFor(p, ("maxHelpers", "  ")));
            Assert.True(cleared.Success, cleared.Error);
            Assert.Null(_db.GetRichProject(p.Id).MaxHelpers);
        }

        /// <summary>
        /// Ticket 6294c8d9: Max helpers at once limits the agents that call PATCH /api/projects/{id}
        /// (update_project), so every value is refused there, valid or blank, and the stored value is kept.
        /// UpdateProjectField itself, which the settings form's save uses, still refuses a bad value.
        /// </summary>
        [Theory]
        [InlineData("maxHelpers", "32")]
        [InlineData("maxHelpers", "1")]
        [InlineData("max_helpers", "8")]
        [InlineData("MaxHelpers", "")]
        [InlineData("maxHelpers", "0")]
        [InlineData("maxHelpers", "abc")]
        public void Patch_path_refuses_every_max_helpers_value_and_keeps_the_stored_value(string field, string value)
        {
            var p = Seed();
            Assert.True(_db.UpdateProjectField(p.Id, "maxHelpers", "5"));

            var controller = new MultiTerminal.API.Controllers.ProjectContextController(null, _db, null);
            var request = new MultiTerminal.API.Controllers.ProjectContextController.UpdateProjectRequest
            {
                Fields = new Dictionary<string, string> { [field] = value, ["buildCommand"] = "dotnet build" },
            };

            controller.UpdateProject(p.Id, request);

            var row = _db.GetRichProject(p.Id);
            Assert.Equal(5, row.MaxHelpers);
            Assert.Equal("dotnet build", row.BuildCommand); // the other field in the same request still saves
        }

        [Fact]
        public void Patch_path_names_where_max_helpers_is_set_when_it_refuses_it()
        {
            var p = Seed();
            var controller = new MultiTerminal.API.Controllers.ProjectContextController(null, _db, null);
            var request = new MultiTerminal.API.Controllers.ProjectContextController.UpdateProjectRequest
            {
                Fields = new Dictionary<string, string> { ["maxHelpers"] = "12" },
            };

            var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.UpdateProject(p.Id, request));
            var rejected = (System.Collections.Generic.IEnumerable<string>)ok.Value!.GetType().GetProperty("rejected")!.GetValue(ok.Value)!;
            string reason = Assert.Single(rejected);
            Assert.StartsWith("maxHelpers (", reason, StringComparison.Ordinal);
            Assert.Contains("project's settings", reason, StringComparison.Ordinal);
            Assert.Contains("New Project window", reason, StringComparison.Ordinal);
            Assert.Null(MultiTerminal.API.Controllers.ProjectContextController.MaxHelpersFieldError("name"));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(33)]
        [InlineData(-1)]
        public void SetMaxHelpers_refuses_an_out_of_range_value_and_keeps_the_stored_one(int value)
        {
            var p = Seed();
            Assert.True(_db.SetMaxHelpers(p.Id, 6));

            Assert.False(_db.SetMaxHelpers(p.Id, value));
            Assert.Equal(6, _db.GetRichProject(p.Id).MaxHelpers);

            Assert.True(_db.SetMaxHelpers(p.Id, null));
            Assert.Null(_db.GetRichProject(p.Id).MaxHelpers);
        }

        [Fact]
        public void The_settings_save_path_still_clears_max_helpers_with_blank_and_accepts_1_to_32()
        {
            var p = Seed();
            Assert.False(_db.UpdateProjectField(p.Id, "maxHelpers", "33"));

            Assert.True(_db.UpdateProjectField(p.Id, "maxHelpers", "32"));
            Assert.Equal(32, _db.GetRichProject(p.Id).MaxHelpers);
            Assert.True(_db.UpdateProjectField(p.Id, "maxHelpers", ""));
            Assert.Null(_db.GetRichProject(p.Id).MaxHelpers);
            Assert.True(_db.UpdateProjectField(p.Id, "max_helpers", "1"));
            Assert.True(_db.UpdateProjectField(p.Id, "max_helpers", null));
            Assert.Null(_db.GetRichProject(p.Id).MaxHelpers);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("33")]
        [InlineData("-1")]
        [InlineData("four")]
        [InlineData("2.5")]
        public void Max_helpers_outside_1_to_32_is_refused_and_nothing_is_saved(string value)
        {
            var p = Seed();
            _db.SetMaxHelpers(p.Id, 6);

            var result = _service.Save(UpdateFor(p, ("description", "changed"), ("maxHelpers", value)));

            Assert.False(result.Success);
            Assert.Contains("Max helpers at once", result.Error, StringComparison.Ordinal);
            var row = _db.GetRichProject(p.Id);
            Assert.Equal(6, row.MaxHelpers);
            Assert.NotEqual("changed", row.Description);
        }

        [Theory]
        [InlineData("opus; calc")]
        [InlineData("a b")]
        [InlineData("$(calc)")]
        [InlineData("x'y")]
        public void A_hostile_model_name_saves_nothing(string name)
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("buildCommand", "dotnet build"), ("claudeModel", name)));

            Assert.False(result.Success);
            Assert.Null(_db.GetRichProject(p.Id).ClaudeModel);
            Assert.NotEqual("dotnet build", _db.GetRichProject(p.Id).BuildCommand);
        }

        /// <summary>Ticket 053f575d: the name check covers the helper and subagent fields, not only claudeModel.</summary>
        [Theory]
        [InlineData("claudeHelperModel")]
        [InlineData("claudeSubagentModel")]
        public void A_hostile_name_in_either_other_model_field_saves_nothing(string field)
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("buildCommand", "dotnet build"), (field, "opus; calc")));

            Assert.False(result.Success);
            var row = _db.GetRichProject(p.Id);
            Assert.Null(row.ClaudeHelperModel);
            Assert.Null(row.ClaudeSubagentModel);
            Assert.NotEqual("dotnet build", row.BuildCommand);
        }

        [Fact]
        public void An_unchanged_stored_invalid_name_does_not_block_an_unrelated_save()
        {
            var p = Seed();
            Assert.True(_db.UpdateProjectField(p.Id, "claudeModel", "bad name"));

            var result = _service.Save(UpdateFor(p, ("claudeModel", "bad name"), ("buildCommand", "dotnet build")));

            Assert.True(result.Success, result.Error);
            Assert.Equal("dotnet build", _db.GetRichProject(p.Id).BuildCommand);
        }

        // The raw stored launch_mode, so a test can tell the explicit 'ask' SetLaunchMode writes from NULL.
        private string RawLaunchMode(string projectId)
        {
            using var raw = new SQLiteConnection($"Data Source={_testDbPath}");
            raw.Open();
            using var cmd = new SQLiteCommand("SELECT launch_mode FROM projects WHERE id = @id", raw);
            cmd.Parameters.AddWithValue("@id", projectId);
            var value = cmd.ExecuteScalar();
            return value == null || value is DBNull ? null : (string)value;
        }

        /// <summary>
        /// The Launch mode field (ec2ed636 + e20e2ce0) saves through ProjectDatabase.SetLaunchMode, the
        /// column's only writer, and says it applies at the next launch. Choosing Ask stores the explicit
        /// 'ask' SetLaunchMode writes, not NULL. Falsified: sending launchMode through UpdateProjectField like
        /// the other scalars made the save fail ("Saving 'launchMode' failed", red at the first assertion),
        /// because UpdateProjectField does not whitelist launch_mode.
        /// </summary>
        [Fact]
        public void Launch_mode_saves_through_SetLaunchMode_and_applies_at_next_launch()
        {
            var p = Seed();

            var toContinue = _service.Save(UpdateFor(p, ("launchMode", "continue")));
            Assert.True(toContinue.Success, toContinue.Error);
            Assert.True(toContinue.AppliesAtNextLaunch);
            Assert.Equal(ProjectLaunchMode.Continue, _db.GetRichProject(p.Id).LaunchMode);

            var backToAsk = _service.Save(UpdateFor(p, ("launchMode", "ask")));
            Assert.True(backToAsk.Success, backToAsk.Error);
            Assert.Equal(ProjectLaunchMode.Ask, _db.GetRichProject(p.Id).LaunchMode);
            Assert.Equal("ask", RawLaunchMode(p.Id));
        }

        /// <summary>
        /// The launch mode is written inside the save's transaction, so a save that fails later rolls it back
        /// with everything else. Falsified: taking the BeginTransaction/Commit out of
        /// ProjectDatabase.RunInTransaction left launch_mode at 'new' (red at the LaunchMode assertion).
        /// </summary>
        [Fact]
        public void A_failed_save_rolls_back_the_launch_mode_too()
        {
            var p = Seed();
            using (var raw = new SQLiteConnection($"Data Source={_testDbPath}"))
            {
                raw.Open();
                using var trigger = new SQLiteCommand(
                    "CREATE TRIGGER refuse_prompts BEFORE INSERT ON project_prompts BEGIN SELECT RAISE(ABORT, 'refused by test'); END;", raw);
                trigger.ExecuteNonQuery();
            }

            var u = UpdateFor(p, ("launchMode", "new"));
            u.Prompts = new List<ProjectPromptEntry> { new ProjectPromptEntry { PromptType = "start", PromptText = "hello" } };
            var result = _service.Save(u);

            Assert.False(result.Success);
            Assert.Equal(ProjectLaunchMode.Ask, _db.GetRichProject(p.Id).LaunchMode);
            Assert.Null(RawLaunchMode(p.Id));
        }

        [Theory]
        [InlineData("continue", "continue")]
        [InlineData("NEW", "new")]
        [InlineData("", "ask")]
        [InlineData("sometimes", "ask")]
        public void An_unknown_launch_mode_reads_as_ask(string sent, string normalized)
        {
            Assert.Equal(normalized, ProjectSettingsService.NormalizeValue("launchMode", sent));
        }

        // ── Extra Claude flags (ticket 5380b6fb) ─────────────────────────────

        [Fact]
        public void Extra_Claude_flags_save_to_the_row_and_apply_at_next_launch()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("claudeExtraArgs", "  --plugin-dir \"C:\\dolly\"  ")));

            Assert.True(result.Success, result.Error);
            Assert.True(result.AppliesAtNextLaunch);
            Assert.Equal("--plugin-dir \"C:\\dolly\"", _db.GetRichProject(p.Id).ClaudeExtraArgs);

            var cleared = _service.Save(UpdateFor(p, ("claudeExtraArgs", "")));
            Assert.True(cleared.Success, cleared.Error);
            Assert.Null(_db.GetRichProject(p.Id).ClaudeExtraArgs);
        }

        [Fact]
        public void An_invalid_extra_flag_refuses_the_whole_save_with_the_reason()
        {
            var p = Seed();
            var result = _service.Save(UpdateFor(p, ("buildCommand", "dotnet build"), ("claudeExtraArgs", "--resume x")));

            Assert.False(result.Success);
            Assert.Contains("--resume", result.Error);
            Assert.Null(_db.GetRichProject(p.Id).BuildCommand);
            Assert.Null(_db.GetRichProject(p.Id).ClaudeExtraArgs);
        }

        [Fact]
        public void An_agents_extra_flags_round_trip_and_an_invalid_one_refuses_the_save()
        {
            var p = Seed();
            var u = UpdateFor(p);
            u.Agents = new List<ProjectAgent> { new ProjectAgent { AgentName = "Vella-2", Role = "dev", ExtraArgs = "--plugin-dir \"C:\\dolly\"" } };
            var saved = _service.Save(u);

            Assert.True(saved.Success, saved.Error);
            Assert.True(saved.AgentExtraArgsChanged);
            Assert.True(saved.AppliesAtNextLaunch);
            Assert.Equal("--plugin-dir \"C:\\dolly\"", _db.GetProjectAgents(p.Id).Single().ExtraArgs);

            var bad = UpdateFor(p);
            bad.Agents = new List<ProjectAgent> { new ProjectAgent { AgentName = "Vella-2", Role = "dev", ExtraArgs = "--model fable" } };
            var refused = _service.Save(bad);
            Assert.False(refused.Success);
            Assert.Contains("Vella-2", refused.Error);
            Assert.Equal("--plugin-dir \"C:\\dolly\"", _db.GetProjectAgents(p.Id).Single().ExtraArgs);

            var roleOnly = UpdateFor(p);
            roleOnly.Agents = new List<ProjectAgent> { new ProjectAgent { AgentName = "Vella-2", Role = "lead", ExtraArgs = "--plugin-dir \"C:\\dolly\"" } };
            var roleSaved = _service.Save(roleOnly);
            Assert.True(roleSaved.Success, roleSaved.Error);
            Assert.False(roleSaved.AgentExtraArgsChanged);
        }

        /// <summary>
        /// The REST agent endpoint (what agents reach through add_project_agent) must not clear or set an
        /// agent's extra flags: <c>SaveProjectAgent(..., writeExtraArgs: false)</c>. Falsified: passing true
        /// clears the Owner's flags and turns the first assertion red.
        /// </summary>
        [Fact]
        public void The_agent_upsert_agents_reach_keeps_the_owners_extra_flags()
        {
            var p = Seed();
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Vella", ExtraArgs = "--plugin-dir C:\\dolly" });
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Vella", Role = "dev", ExtraArgs = "--evil" }, writeExtraArgs: false);
            _db.SaveProjectAgent(new ProjectAgent { ProjectId = p.Id, AgentName = "Quinn", ExtraArgs = "--evil" }, writeExtraArgs: false);

            var rows = _db.GetProjectAgents(p.Id);
            Assert.Equal("--plugin-dir C:\\dolly", rows.Single(r => r.AgentName == "Vella").ExtraArgs);
            Assert.Equal("dev", rows.Single(r => r.AgentName == "Vella").Role);
            Assert.Null(rows.Single(r => r.AgentName == "Quinn").ExtraArgs);
        }

        /// <summary>
        /// PATCH /api/projects/{id} (what agents reach through update_project) refuses the extra flags in
        /// both spellings and still writes the other fields. Falsified: removing the refusal in
        /// UpdateProject writes the row and turns the null assertions red.
        /// </summary>
        [Theory]
        [InlineData("claudeExtraArgs")]
        [InlineData("CLAUDE_EXTRA_ARGS")]
        public void The_PATCH_endpoint_agents_reach_refuses_the_extra_flags(string field)
        {
            var p = Seed();
            var controller = new MultiTerminal.API.Controllers.ProjectContextController(null, _db, null);
            var request = new MultiTerminal.API.Controllers.ProjectContextController.UpdateProjectRequest
            {
                Fields = new Dictionary<string, string> { [field] = "--plugin-dir C:\\evil", ["buildCommand"] = "dotnet build" },
            };

            controller.UpdateProject(p.Id, request);

            var row = _db.GetRichProject(p.Id);
            Assert.Null(row.ClaudeExtraArgs);
            Assert.Equal("dotnet build", row.BuildCommand);
        }

        private sealed class StubHost : IProjectSettingsHost
        {
            public List<(string Id, string PreviousName)> Renames { get; } = new List<(string, string)>();
            public List<ISet<string>> GatewaySyncs { get; } = new List<ISet<string>>();
            public int NotifyCount { get; private set; }

            public Exception ThrowOnRename { get; set; }

            public void ProjectRenamed(string projectId, string previousName, string committedName)
            {
                Renames.Add((projectId, previousName));
                if (ThrowOnRename != null) throw ThrowOnRename;
            }

            public void NotifyProjectsChanged() => NotifyCount++;

            public void SyncGatewayProfile(string projectId, string projectName, ISet<string> enabledServerNames) =>
                GatewaySyncs.Add(enabledServerNames);
        }
    }
}
