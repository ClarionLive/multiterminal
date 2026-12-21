using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MultiTerminal.Models;
using MultiTerminal.ProjectSettings;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The project settings form's JSON contract (ticket e20e2ce0): ProjectSettingsPayload in both
    /// directions, and the page/C# string contract no compiler checks.
    ///
    /// <para>Not covered: the WebView itself, the dropdown contents (live services) and whether the page's
    /// JS reads every field it is sent. The census facts read the source with comments stripped, so a
    /// comment naming a field or message type cannot satisfy or trip them.</para>
    /// </summary>
    public sealed class ProjectSettingsPayloadTests
    {
        private static string RepoRoot([CallerFilePath] string thisFile = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile) ?? ".", ".."));

        private static string ReadStripped(params string[] parts)
        {
            string path = Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray());
            Assert.True(File.Exists(path), $"Could not locate '{path}'.");
            string src = File.ReadAllText(path);
            src = Regex.Replace(src, @"<!--.*?-->", " ", RegexOptions.Singleline);
            src = Regex.Replace(src, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            return string.Join("\n", src.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        }

        private static string Page() => ReadStripped("ProjectSettings", "project-settings.html");

        private static Project SampleProject() => new Project
        {
            Id = "p-1", Name = "Sample", Path = @"C:\src\sample", GitAutoCommit = true, QuietStart = null,
            ClaudeProfile = "Work", Status = "parked",
        };

        [Fact]
        public void Load_carries_exactly_the_editable_fields_with_booleans_as_booleans()
        {
            var json = ProjectSettingsPayload.BuildLoad(SampleProject(), null, new ProjectSettingsOptions(), isDark: true);
            using var doc = JsonDocument.Parse(json);
            var fields = doc.RootElement.GetProperty("fields");

            var names = fields.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal);
            Assert.Equal(ProjectSettingsService.EditableFields.OrderBy(n => n, StringComparer.Ordinal), names);
            Assert.False(fields.TryGetProperty("gitAutoCommit", out _)); // GitHub #79: no longer on the form
            Assert.Equal(JsonValueKind.False, fields.GetProperty("quietStart").ValueKind); // null reads as off
            Assert.Equal("parked", fields.GetProperty("status").GetString());
            Assert.Equal("dark", doc.RootElement.GetProperty("theme").GetString());
        }

        /// <summary>
        /// Ticket 6294c8d9: Max helpers at once loads as text (blank for "use global"), the global value is
        /// sent as an option for the placeholder, and a blank or numeric field comes back as the string sent.
        /// </summary>
        [Fact]
        public void Max_helpers_loads_blank_or_its_number_and_parses_back()
        {
            var project = SampleProject();
            using (var doc = JsonDocument.Parse(ProjectSettingsPayload.BuildLoad(project, null, new ProjectSettingsOptions { GlobalMaxHelpers = 6 }, isDark: true)))
            {
                Assert.Equal(string.Empty, doc.RootElement.GetProperty("fields").GetProperty("maxHelpers").GetString());
                Assert.Equal(6, doc.RootElement.GetProperty("options").GetProperty("globalMaxHelpers").GetInt32());
            }

            project.MaxHelpers = 3;
            using (var doc = JsonDocument.Parse(ProjectSettingsPayload.BuildLoad(project, null, new ProjectSettingsOptions(), isDark: true)))
                Assert.Equal("3", doc.RootElement.GetProperty("fields").GetProperty("maxHelpers").GetString());

            using var save = JsonDocument.Parse("{\"type\":\"save\",\"fields\":{\"maxHelpers\":\"\"}}");
            Assert.Equal(string.Empty, ProjectSettingsPayload.ParseSave("p-1", save.RootElement).Fields["maxHelpers"]);
            Assert.Contains("data-field=\"maxHelpers\"", Page(), StringComparison.Ordinal);
            Assert.Contains("globalMaxHelpers", Page(), StringComparison.Ordinal);
        }

        /// <summary>
        /// Ticket b0d2f090. The two model dropdowns are fed by the <c>claudeModels</c> option and bound by
        /// <c>claudeModel</c> / <c>claudeHelperModel</c>; the page, the payload and the service must agree on
        /// those strings, which no compiler checks. The agents list still CARRIES each agent's stored
        /// preferredModel (so saving the form does not wipe it) although the page no longer shows it, and the
        /// agent suggestions no longer offer it.
        /// </summary>
        [Fact]
        public void Model_dropdowns_are_fed_and_the_unused_preferred_model_is_not_shown()
        {
            var project = SampleProject();
            project.ClaudeModel = "claude-opus-4-8";
            project.ClaudeHelperModel = null;
            project.ClaudeSubagentModel = "haiku";
            project.ClaudePermissionMode = "auto";
            var lists = new ProjectContext();
            lists.Agents.Add(new ProjectAgent { AgentName = "Bob", Role = "dev", PreferredModel = "haiku" });
            var options = new ProjectSettingsOptions
            {
                AvailableAgents = new[] { ("Bob", "dev", "haiku") },
            };

            using var doc = JsonDocument.Parse(ProjectSettingsPayload.BuildLoad(project, lists, options, isDark: false));
            var root = doc.RootElement;

            Assert.Equal("claude-opus-4-8", root.GetProperty("fields").GetProperty("claudeModel").GetString());
            Assert.Equal("", root.GetProperty("fields").GetProperty("claudeHelperModel").GetString());
            Assert.Equal("haiku", root.GetProperty("fields").GetProperty("claudeSubagentModel").GetString());
            Assert.Equal("auto", root.GetProperty("fields").GetProperty("claudePermissionMode").GetString());
            Assert.Equal(new[] { "bypass", "auto", "manual" }, root.GetProperty("options").GetProperty("claudePermissionModes").EnumerateArray().Select(o => o.GetProperty("value").GetString()));
            var values = root.GetProperty("options").GetProperty("claudeModels").EnumerateArray()
                .Select(o => o.GetProperty("value").GetString()).ToList();
            Assert.Contains("opus", values);
            Assert.Contains("default", values);

            Assert.Equal("haiku", root.GetProperty("lists").GetProperty("agents")[0].GetProperty("preferredModel").GetString());
            Assert.False(root.GetProperty("options").GetProperty("availableAgents")[0].TryGetProperty("preferredModel", out _));

            string page = Page();
            Assert.Matches(@"data-field=""claudeModel""[^>]*data-options=""claudeModels""", page);
            Assert.Matches(@"data-field=""claudeHelperModel""[^>]*data-options=""claudeModels""", page);
            Assert.Matches(@"data-field=""claudeSubagentModel""[^>]*data-options=""claudeModels""", page);
            Assert.Matches(@"data-field=""claudePermissionMode""[^>]*data-options=""claudePermissionModes""[^>]*data-none=""Use global""", page);
            Assert.DoesNotContain("label: 'Model'", page);
        }

        [Fact]
        public void Save_parses_booleans_lists_and_absent_lists()
        {
            const string json = @"{""type"":""save"",
                ""fields"":{""name"":""N"",""isPinned"":true,""quietStart"":false,""claudeProfile"":""""},
                ""paths"":[{""id"":7,""pathType"":""docs"",""pathValue"":""C:\\d"",""description"":""""}],
                ""mcpServers"":[]}";
            using var doc = JsonDocument.Parse(json);
            var u = ProjectSettingsPayload.ParseSave("p-1", doc.RootElement);

            Assert.Equal("p-1", u.ProjectId);
            Assert.Equal("true", u.Fields["isPinned"]);
            Assert.Equal("false", u.Fields["quietStart"]);
            Assert.Equal("", u.Fields["claudeProfile"]);
            Assert.Equal(7, u.Paths.Single().Id);
            Assert.Empty(u.McpServers);   // sent empty: clear the table
            Assert.Null(u.Agents);        // not sent: leave the table alone
        }

        /// <summary>
        /// Every data-field on the page must be a field the service accepts, or EVERY save is rejected
        /// ("cannot be saved here"); and every editable field must be on the page, or it is silently
        /// uneditable. Falsified both ways: adding data-field="path" to an input, and deleting the
        /// buildCommand input, each turned this red.
        /// </summary>
        [Fact]
        public void Page_fields_are_exactly_the_editable_fields()
        {
            var onPage = Regex.Matches(Page(), @"data-field=""([A-Za-z]+)""").Select(m => m.Groups[1].Value).ToList();
            Assert.True(onPage.Count > 10, "Extracted too few data-field attributes; the page was not read.");
            Assert.Equal(onPage.Count, onPage.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(ProjectSettingsService.EditableFields.OrderBy(n => n, StringComparer.Ordinal),
                         onPage.OrderBy(n => n, StringComparer.Ordinal));
        }

        /// <summary>
        /// Every message type the page posts has a handler case in the form, and the form handles nothing
        /// the page never sends. Falsified both ways: renaming the page's 'syncMcp' post, and adding a
        /// case "unused" to the form, each turned this red.
        /// </summary>
        [Fact]
        public void Page_messages_and_form_handlers_match()
        {
            var sent = Regex.Matches(Page(), @"post\(\{\s*type:\s*'([A-Za-z]+)'").Select(m => m.Groups[1].Value)
                .Concat(Regex.Matches(Page(), @"out = \{\s*type:\s*'([A-Za-z]+)'").Select(m => m.Groups[1].Value))
                .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();

            string form = ReadStripped("ProjectSettings", "ProjectSettingsForm.cs");
            int start = form.IndexOf("void OnWebMessageReceived", StringComparison.Ordinal);
            int end = form.IndexOf("private void Notice", start, StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start, "Could not find OnWebMessageReceived in the form.");
            var handled = Regex.Matches(form.Substring(start, end - start), @"case ""([A-Za-z]+)"":")
                .Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();

            Assert.True(sent.Count >= 8, $"Extracted too few page message types: {string.Join(", ", sent)}");
            Assert.Equal(handled, sent);
        }
    }
}
