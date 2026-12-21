using System;
using System.Collections.Generic;
using System.Linq;
using MultiTerminal.Models;

namespace MultiTerminal.Services
{
    /// <summary>
    /// What <see cref="ProjectSettingsService"/> needs from outside the project tables (ticket e20e2ce0).
    /// Narrow on purpose, like the broker-extraction hosts: it is the census of everything a project
    /// settings save touches beyond <see cref="ProjectDatabase"/> and <see cref="ProjectService"/>.
    /// </summary>
    public interface IProjectSettingsHost
    {
        /// <summary>
        /// Called after a save COMMITTED a new name and/or description to the project row. Brings the broker's
        /// cached project, the folder's project.json and the activity feed in line with the stored row. It
        /// reads the row and writes nothing to the database, so it cannot put back a value older than the row
        /// (a rename made elsewhere since the commit wins) and a failure here never undoes the save.
        /// <paramref name="committedName"/> is the name this save wrote, or null when it changed only the
        /// description; the activity entry records that, not whatever the row holds by the time it is read.
        /// </summary>
        void ProjectRenamed(string projectId, string previousName, string committedName);

        /// <summary>Tells every listener the project list changed (MessageBroker.ProjectsUpdated).</summary>
        void NotifyProjectsChanged();

        /// <summary>Pushes the project's enabled MCP server names to the gateway profile, if one is installed.</summary>
        void SyncGatewayProfile(string projectId, string projectName, ISet<string> enabledServerNames);
    }

    /// <summary>One save of the project settings form. A null list leaves that table untouched.</summary>
    public sealed class ProjectSettingsUpdate
    {
        public string ProjectId { get; set; }

        /// <summary>
        /// Scalar fields by their camelCase name (the names <see cref="ProjectDatabase.UpdateProjectField"/>
        /// accepts). Only fields in <see cref="ProjectSettingsService.EditableFields"/> are allowed. A field
        /// that is absent is left as it is; a blank value clears it.
        /// </summary>
        public Dictionary<string, string> Fields { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public List<ProjectAgent> Agents { get; set; }
        public List<ProjectSpecialistAgent> SpecialistAgents { get; set; }
        public List<ProjectMcpServer> McpServers { get; set; }
        public List<ProjectSkill> Skills { get; set; }
        public List<ProjectPath> Paths { get; set; }
        public List<ProjectPromptEntry> Prompts { get; set; }

        /// <summary>
        /// What the form showed when it loaded, so the save can tell the user's edits from changes made
        /// elsewhere since. Null means no baseline: every sent value counts as the user's (the unit tests
        /// and any caller that just loaded the project).
        /// </summary>
        public ProjectSettingsBaseline Baseline { get; set; }
    }

    /// <summary>
    /// The stored project and lists a settings form was loaded from. With it, a save writes only what the
    /// user changed, and refuses (writing nothing) when one of those settings was also changed elsewhere
    /// after the form loaded, instead of silently putting the form's stale copy back.
    /// </summary>
    public sealed class ProjectSettingsBaseline
    {
        public Project Project { get; set; }
        public List<ProjectAgent> Agents { get; set; }
        public List<ProjectSpecialistAgent> SpecialistAgents { get; set; }
        public List<ProjectMcpServer> McpServers { get; set; }
        public List<ProjectSkill> Skills { get; set; }
        public List<ProjectPath> Paths { get; set; }
        public List<ProjectPromptEntry> Prompts { get; set; }
    }

    /// <summary>What a save did. <see cref="Warnings"/> are things that saved but not everywhere.</summary>
    public sealed class ProjectSettingsSaveResult
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>The camelCase names of the scalar fields whose stored value changed.</summary>
        public List<string> ChangedFields { get; } = new List<string>();

        public bool McpServersChanged { get; set; }

        /// <summary>
        /// True when the save was refused because a setting the user edited was changed elsewhere after the
        /// form loaded. Nothing was written; the form offers to reload.
        /// </summary>
        public bool Conflict { get; set; }

        /// <summary>
        /// The scalar fields a terminal reads only when it starts. Changing one does nothing to a terminal
        /// that is already running, so the form says so after the save.
        /// </summary>
        public static readonly IReadOnlyCollection<string> LaunchTimeFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "claudeProfile", "launchMode", "defaultTerminal", "quietStart", "launchCommand",
            "claudeModel", "claudeHelperModel", "claudeSubagentModel", "claudeExtraArgs", "claudePermissionMode",
        };

        /// <summary>True when this save changed something running terminals will not pick up until they restart.</summary>
        public bool AppliesAtNextLaunch => McpServersChanged || AgentExtraArgsChanged || ChangedFields.Exists(LaunchTimeFields.Contains);

        /// <summary>True when an agent row's extra Claude flags changed (ticket 5380b6fb); read at launch only.</summary>
        public bool AgentExtraArgsChanged { get; set; }

        internal static ProjectSettingsSaveResult Fail(string error) => new ProjectSettingsSaveResult { Success = false, Error = error };
    }

    /// <summary>
    /// The one save path for a project's settings (ticket e20e2ce0). The project settings form saves
    /// through it; it replaced EditProjectDialog's and the Project pane's separate writers, which covered
    /// different fields and told nothing else the project had changed.
    ///
    /// <para>Order: validate everything first, so a bad value writes nothing; then ONE transaction that, with a
    /// baseline, drops what the user did not change and refuses if what they did change was also changed
    /// elsewhere, then writes every changed scalar (name and description included) through
    /// <see cref="ProjectDatabase.UpdateProjectField"/> (its whitelist, worktree-path guard and Claude profile
    /// normalization) and diff-saves the six child tables; after the commit, the host brings the broker's
    /// cache, project.json and the activity feed in line with a new name; the project.json copy of the other
    /// fields that file carries; the gateway profile when MCP servers changed; then one change
    /// notification.</para>
    ///
    /// <para>The rename is written inside the transaction, not by the broker, so the conflict check covers it
    /// and a save either commits all of it or none of it. The broker has its own connection: asking it to
    /// write inside the transaction would wait on this transaction's lock, and asking it to write after the
    /// commit would reopen the window for a stale overwrite. So after the commit it only re-reads the row.</para>
    ///
    /// <para>project.json is written with <see cref="ProjectService.UpdateProjectJson"/>, never
    /// <see cref="ProjectService.SaveProject"/>. SaveProject re-upserts the row from the file, and the file
    /// has no gitAutoCommit, so it reset Auto-commit to off; that is what the retired Project Manager edit
    /// did after every save.</para>
    /// </summary>
    public sealed class ProjectSettingsService
    {
        /// <summary>
        /// Scalar fields the form may write. <c>path</c> is deliberately absent (the project's identity
        /// folder is not edited here) and so is <c>lastOpenedAt</c> (system-maintained). So is <c>gitAutoCommit</c>
        /// (GitHub #79): nothing reads it, MT commits a task's worktree when the task is done regardless, so its
        /// checkbox only misled; the column and update_project keep it.
        /// </summary>
        public static readonly IReadOnlyCollection<string> EditableFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "name", "description", "projectType", "status", "currentVersion", "icon", "iconColor",
            "isPinned", "createdBy", "claudeProfile", "launchMode", "defaultTerminal", "quietStart", "teamLead",
            "launchCommand", "sourcePath", "deployPath", "buildOutputPath", "buildCommand", "deployCommand",
            "gitRepoUrl", "gitDefaultBranch", "sourceControlAccountId", "changeLog",
            "gitHubWatchMode", "gitHubCheckOnStart", "gitHubCheckInterval", "gitHubExtraRepos",
            "claudeModel", "claudeHelperModel", "claudeSubagentModel", "claudeExtraArgs", "claudePermissionMode",
            "maxHelpers",
        };

        private static readonly HashSet<string> BooleanFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "isPinned", "quietStart", "gitHubCheckOnStart",
        };

        /// <summary>Whether a field is a checkbox (sent to the page as a bool).</summary>
        internal static bool IsBooleanField(string field) => BooleanFields.Contains(field);

        private readonly ProjectDatabase _db;
        private readonly ProjectService _projectService;
        private readonly IProjectSettingsHost _host;

        public ProjectSettingsService(ProjectDatabase db, ProjectService projectService, IProjectSettingsHost host)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public ProjectSettingsSaveResult Save(ProjectSettingsUpdate update)
        {
            if (update == null || string.IsNullOrWhiteSpace(update.ProjectId))
                return ProjectSettingsSaveResult.Fail("No project was given.");

            var current = _db.GetRichProject(update.ProjectId);
            if (current == null)
                return ProjectSettingsSaveResult.Fail($"Project not found: {update.ProjectId}");

            // ── Validate everything before writing anything ──────────────────────────
            var unknown = update.Fields.Keys.Where(k => !EditableFields.Contains(k)).ToList();
            if (unknown.Count > 0)
                return ProjectSettingsSaveResult.Fail($"These settings cannot be saved here: {string.Join(", ", unknown)}");

            var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in update.Fields)
                normalized[pair.Key] = NormalizeValue(pair.Key, pair.Value);

            if (normalized.TryGetValue("name", out var newName) && string.IsNullOrWhiteSpace(newName))
                return ProjectSettingsSaveResult.Fail("The project name cannot be blank.");

            foreach (var modelField in new[] { "claudeModel", "claudeHelperModel", "claudeSubagentModel" })
            {
                // Only a name the user changed is checked: a stored name this build rejects must not stop an
                // unrelated save (the launch policy launches such a project with no flag and logs it).
                if (normalized.TryGetValue(modelField, out var modelName) && modelName != null
                    && !SameValue(modelField, ReadField(current, modelField), modelName)
                    && !ClaudeModelLaunchPolicy.IsDefaultToken(modelName) && !ClaudeModelLaunchPolicy.IsValidModelName(modelName))
                    return ProjectSettingsSaveResult.Fail(
                        $"'{modelName}' is not a valid model name (letters, digits, dots and hyphens, with an optional [1m] suffix). Nothing was saved.");
            }

            // Icon and Icon colour (GitHub #77): a value the pages cannot show used to be saved silently. Only a
            // value the user changed is checked, so an old stored value does not block an unrelated save.
            if (normalized.TryGetValue("icon", out var icon) && !SameValue("icon", ReadField(current, "icon"), icon))
            {
                string iconError = ProjectIcon.ValidateIcon(icon);
                if (iconError != null)
                    return ProjectSettingsSaveResult.Fail(iconError + " Nothing was saved.");
            }
            if (normalized.TryGetValue("iconColor", out var iconColor) && !SameValue("iconColor", ReadField(current, "iconColor"), iconColor))
            {
                string colorError = ProjectIcon.ValidateColor(iconColor);
                if (colorError != null)
                    return ProjectSettingsSaveResult.Fail(colorError + " Nothing was saved.");
            }

            // Permission mode (ticket f5ba0186): blank = use the global setting, else one of the three.
            if (normalized.TryGetValue("claudePermissionMode", out var permissionMode) && permissionMode != null
                && !SameValue("claudePermissionMode", ReadField(current, "claudePermissionMode"), permissionMode)
                && !ClaudePermissionModePolicy.TryParse(permissionMode, out _))
                return ProjectSettingsSaveResult.Fail("The permission mode must be bypass, auto or manual. Nothing was saved.");

            // Max helpers at once (ticket 6294c8d9): blank = use the global setting, else 1..32.
            if (normalized.TryGetValue("maxHelpers", out var maxHelpers))
            {
                string maxError = MaxHelpersSetting.ValidateProjectValue(maxHelpers);
                if (maxError != null)
                    return ProjectSettingsSaveResult.Fail(maxError + " Nothing was saved.");
            }

            string watchListError = ValidateWatchList(current, normalized);
            if (watchListError != null)
                return ProjectSettingsSaveResult.Fail(watchListError);

            // Extra Claude flags (ticket 5380b6fb): refused with the reason, nothing written. Only text the user
            // changed is checked, as for the model names above.
            if (normalized.TryGetValue("claudeExtraArgs", out var extraArgs) && extraArgs != null
                && !SameValue("claudeExtraArgs", ReadField(current, "claudeExtraArgs"), extraArgs))
            {
                string extraError = ClaudeExtraArgsPolicy.Validate(extraArgs);
                if (extraError != null)
                    return ProjectSettingsSaveResult.Fail($"Extra Claude flags: {extraError} Nothing was saved.");
            }

            if (update.Agents != null)
            {
                var storedAgents = _db.GetProjectAgents(update.ProjectId);
                foreach (var agent in update.Agents.Where(a => !string.IsNullOrWhiteSpace(a.AgentName) && !string.IsNullOrWhiteSpace(a.ExtraArgs)))
                {
                    var stored = storedAgents.FirstOrDefault(s => string.Equals(s.AgentName, agent.AgentName, StringComparison.Ordinal));
                    if (stored != null && string.Equals(NormalizeExtraArgs(stored.ExtraArgs), NormalizeExtraArgs(agent.ExtraArgs), StringComparison.Ordinal))
                        continue;
                    string agentError = ClaudeExtraArgsPolicy.Validate(agent.ExtraArgs);
                    if (agentError != null)
                        return ProjectSettingsSaveResult.Fail($"Extra flags for agent '{agent.AgentName}': {agentError} Nothing was saved.");
                }
            }

            string listError = ValidateLists(update);
            if (listError != null)
                return ProjectSettingsSaveResult.Fail(listError);

            // ── Every changed scalar and the child tables: one transaction ────────────
            // The baseline check runs inside it too, so nothing written through ProjectDatabase can land
            // between the check and the writes.
            var result = new ProjectSettingsSaveResult { Success = true };
            Dictionary<string, string> changed = null;
            List<string> conflicts = null;
            string failedField = null;
            string previousName = current.Name;
            try
            {
                _db.RunInTransaction("ProjectSettingsService.Save", update.ProjectId, () =>
                {
                    current = _db.GetRichProject(update.ProjectId) ?? current;
                    previousName = current.Name;
                    if (update.Baseline?.Project != null)
                    {
                        conflicts = ApplyBaseline(update, current, normalized);
                        if (conflicts.Count > 0)
                            return;   // nothing written; the empty transaction commits harmlessly
                    }

                    changed = normalized.Where(p => !SameValue(p.Key, ReadField(current, p.Key), p.Value))
                                        .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

                    // The watch list is judged once, after both of its fields are written: a repo that moves between
                    // Repository URL and Also watch must not lose its baseline to the half-way state (a923589f).
                    var watchListBefore = changed.ContainsKey("gitRepoUrl") || changed.ContainsKey("gitHubExtraRepos")
                        ? GitHubWatchList.Of(current.GitRepoUrl, current.GitHubExtraRepos) : null;

                    foreach (var pair in changed)
                    {
                        // launch_mode has one writer, SetLaunchMode (task ec2ed636); UpdateProjectField does not
                        // whitelist it. SetLaunchMode takes the same re-entrant _dbLock on the same
                        // connection, so it runs inside this transaction like every other write here.
                        bool written = pair.Key == "launchMode"
                            ? _db.SetLaunchMode(update.ProjectId, Project.ParseLaunchMode(pair.Value))
                            : _db.UpdateProjectField(update.ProjectId, pair.Key, pair.Value,
                                pruneWatchList: pair.Key != "gitRepoUrl" && pair.Key != "gitHubExtraRepos");
                        if (!written)
                        {
                            failedField = pair.Key;
                            throw new InvalidOperationException($"Saving '{pair.Key}' failed.");
                        }
                    }

                    // Turning GitHub watch back on resets every baseline inside UpdateProjectField (task 92eeeb47).
                    // The two list fields were written above without their own prune; here, once, each repository
                    // that is no longer on the list loses its state and queued notices (ticket a923589f).
                    if (watchListBefore != null)
                        _db.PruneGitHubWatchList(update.ProjectId, watchListBefore);

                    result.AgentExtraArgsChanged = SaveAgents(update.ProjectId, update.Agents);
                    SaveSpecialists(update.ProjectId, update.SpecialistAgents);
                    result.McpServersChanged = SaveMcpServers(update.ProjectId, update.McpServers);
                    SaveSkills(update.ProjectId, update.Skills);
                    SavePaths(update.ProjectId, update.Paths);
                    SavePrompts(update.ProjectId, update.Prompts);
                });
            }
            catch (Exception ex) when (ex is System.Data.SQLite.SQLiteException || ex is InvalidOperationException)
            {
                string what = failedField != null ? $"Saving '{failedField}' failed." : $"Saving the settings failed: {ex.Message}";
                return ProjectSettingsSaveResult.Fail(what + " Nothing was saved.");
            }

            if (conflicts != null && conflicts.Count > 0)
            {
                var refused = ProjectSettingsSaveResult.Fail(
                    $"Nothing was saved: {string.Join(", ", conflicts)} changed somewhere else after this form was opened. " +
                    "Reload to see the current settings, then make your changes again.");
                refused.Conflict = true;
                return refused;
            }

            // ── A new name or description: broker cache, project.json, activity ───────
            // The save is durable by now: a failure here is a warning, never a failed save, and the steps
            // after it (project.json, gateway, the change notification) still run.
            bool renamed = changed.ContainsKey("name");
            if (renamed || changed.ContainsKey("description"))
            {
                try
                {
                    _host.ProjectRenamed(update.ProjectId, previousName, renamed ? changed["name"] : null);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"The new name was saved, but the open windows may show the old one until the next change: {ex.Message}");
                }
            }
            result.ChangedFields.AddRange(changed.Keys);

            // ── project.json copy of the fields that file carries ────────────────────
            SyncProjectJson(current, changed, result);

            // ── Gateway profile ──────────────────────────────────────────────────────
            if (result.McpServersChanged)
            {
                string projectName = renamed ? changed["name"] : current.Name;
                _host.SyncGatewayProfile(update.ProjectId, projectName, _db.GetEnabledMcpServerNamesForProject(update.ProjectId));
            }

            _host.NotifyProjectsChanged();
            return result;
        }

        // ── Baseline ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Drops from <paramref name="normalized"/> and <paramref name="update"/>'s lists everything the user
        /// left as it was loaded, so a stale copy never overwrites a newer value. Returns the settings the user
        /// changed that were ALSO changed elsewhere since loading (to a different value): the save is refused.
        /// </summary>
        private List<string> ApplyBaseline(ProjectSettingsUpdate update, Project current, Dictionary<string, string> normalized)
        {
            var b = update.Baseline;
            var conflicts = new List<string>();

            foreach (var key in normalized.Keys.ToList())
            {
                string loaded = NormalizeValue(key, ReadField(b.Project, key));
                string incoming = normalized[key];
                if (SameValue(key, loaded, incoming))
                {
                    normalized.Remove(key);   // untouched by the user
                    continue;
                }
                // Normalized like `loaded`: a blank stored Version reads as "0.1.0" there, and raw here it
                // would match neither side and refuse every Version edit as a conflict.
                string stored = NormalizeValue(key, ReadField(current, key));
                if (!SameValue(key, stored, loaded) && !SameValue(key, stored, incoming))
                    conflicts.Add(key);
            }

            update.Agents = ListEdit(update.Agents, b.Agents, _db.GetProjectAgents(update.ProjectId), AgentsKey, "agents", conflicts);
            update.SpecialistAgents = ListEdit(update.SpecialistAgents, b.SpecialistAgents, _db.GetProjectSpecialistAgents(update.ProjectId), SpecialistsKey, "specialist agents", conflicts);
            update.McpServers = ListEdit(update.McpServers, b.McpServers, _db.GetProjectMcpServers(update.ProjectId), McpServersKey, "MCP servers", conflicts);
            update.Skills = ListEdit(update.Skills, b.Skills, _db.GetProjectSkills(update.ProjectId), SkillsKey, "skills", conflicts);
            update.Paths = ListEdit(update.Paths, b.Paths, _db.GetProjectPaths(update.ProjectId), PathsKey, "project paths", conflicts);
            update.Prompts = ListEdit(update.Prompts, b.Prompts, _db.GetProjectPrompts(update.ProjectId), PromptsKey, "prompts", conflicts);
            return conflicts;
        }

        // A list the user did not change is not saved (null). One they changed is saved only if the stored
        // list is still what they loaded. A list the form could not load (null in the baseline) is never
        // saved: the page showed it empty, and saving that would delete every stored row.
        private static List<T> ListEdit<T>(List<T> incoming, List<T> loaded, List<T> stored, Func<IEnumerable<T>, string> key, string what, List<string> conflicts)
        {
            if (incoming == null || loaded == null)
                return null;
            string loadedKey = key(loaded);
            if (key(incoming) == loadedKey)
                return null;
            if (key(stored ?? new List<T>()) != loadedKey)
                conflicts.Add(what);
            return incoming;
        }

        // Each key is the list as the save would store it: blank-named rows dropped, null and "" the same,
        // order-independent where the table has no order of its own.
        private static string JoinRows(IEnumerable<string> rows) => string.Join("\u001e", rows.OrderBy(r => r, StringComparer.Ordinal));
        private static string Row(params object[] cells) => string.Join("\u001f", cells.Select(c => c?.ToString() ?? string.Empty));

        internal static string AgentsKey(IEnumerable<ProjectAgent> rows) =>
            JoinRows(rows.Where(r => !string.IsNullOrWhiteSpace(r.AgentName)).Select(r => Row(r.AgentName, r.Role, r.PreferredModel, NormalizeExtraArgs(r.ExtraArgs))));

        /// <summary>Extra Claude flags as stored (ticket 5380b6fb): trimmed, blank as null. The one rule for every compare.</summary>
        internal static string NormalizeExtraArgs(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        internal static string SpecialistsKey(IEnumerable<ProjectSpecialistAgent> rows) =>
            JoinRows(rows.Where(r => !string.IsNullOrWhiteSpace(r.AgentType)).Select(r => Row(r.AgentType, r.IsEnabled, r.CustomPrompt)));
        internal static string McpServersKey(IEnumerable<ProjectMcpServer> rows) =>
            JoinRows(rows.Where(r => !string.IsNullOrWhiteSpace(r.ServerName)).Select(r => Row(r.ServerName, r.IsEnabled)));
        internal static string SkillsKey(IEnumerable<ProjectSkill> rows) =>
            JoinRows(rows.Where(r => !string.IsNullOrWhiteSpace(r.SkillName)).Select(r => Row(r.SkillName, r.IsEnabled)));
        internal static string PathsKey(IEnumerable<ProjectPath> rows) =>
            JoinRows(rows.Select(r => Row(r.Id, r.PathType, r.PathValue, r.Description)));
        internal static string PromptsKey(IEnumerable<ProjectPromptEntry> rows) =>
            JoinRows(rows.Select(r => Row(r.Id, r.PromptType, r.PromptText, r.DisplayOrder)));

        // ── Scalars ────────────────────────────────────────────────────────────────

        internal static string NormalizeValue(string field, string value)
        {
            if (BooleanFields.Contains(field))
                return value == "true" || value == "1" ? "true" : "false";

            switch (field)
            {
                case "name":
                    return value ?? string.Empty;
                case "status":
                    return Project.NormalizeStatus(value).ToLowerInvariant();
                case "defaultTerminal":
                    return TerminalKindHelper.Normalize(value);
                case "claudeProfile":
                    return ClaudeProfile.NormalizeName(value);
                case "claudeModel":
                case "claudeHelperModel":
                case "claudeSubagentModel":
                    // Blank means "use the global setting" and is stored as NULL (ticket b0d2f090).
                    return ClaudeModelLaunchPolicy.Normalize(value);
                case "claudeExtraArgs":
                    return NormalizeExtraArgs(value);
                case "claudePermissionMode":
                    // Blank means "use the global setting" and is stored as NULL (ticket f5ba0186).
                    return ClaudePermissionModePolicy.Normalize(value);
                case "maxHelpers":
                    // Blank means "use the global setting" and is stored as NULL (ticket 6294c8d9).
                    return MaxHelpersSetting.NormalizeProjectValue(value);
                case "launchMode":
                    // Unknown or blank reads as ask, the same rule as the stored value (task ec2ed636).
                    return Project.LaunchModeToStorage(Project.ParseLaunchMode(value));
                case "gitHubWatchMode":
                    // Unknown or blank reads as off, the same rule as the stored value (task 92eeeb47).
                    return GitHubWatchSettings.ModeToStorage(GitHubWatchSettings.ParseMode(value));
                case "gitHubCheckInterval":
                    return GitHubWatchSettings.IntervalToStorage(GitHubWatchSettings.ParseInterval(value));
                case "gitHubExtraRepos":
                    return NormalizeExtraRepos(value);
                case "currentVersion":
                    return string.IsNullOrWhiteSpace(value) ? "0.1.0" : value;
                default:
                    // A blank optional field is stored as null, as EditProjectDialog did.
                    return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }

        /// <summary>
        /// The Also watch text as stored: one entry per line, blanks dropped (commas also split), null when
        /// empty, so the same list typed two ways compares equal.
        /// </summary>
        internal static string NormalizeExtraRepos(string value)
        {
            var lines = GitHubWatchList.Split(value);
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        /// <summary>
        /// Refuses a save that would put more than <see cref="GitHubWatchList.MaxRepos"/> repositories on a
        /// project's watch list, so a mistake cannot multiply API calls (ticket a923589f). Judged only when the
        /// save changes the Repository URL or Also watch. A line that cannot be read does not block the save:
        /// the form and the header say so instead.
        /// </summary>
        private static string ValidateWatchList(Project current, Dictionary<string, string> normalized)
        {
            bool urlChanged = normalized.TryGetValue("gitRepoUrl", out var url) && !SameValue("gitRepoUrl", current.GitRepoUrl, url);
            bool extraChanged = normalized.TryGetValue("gitHubExtraRepos", out var extra) && !SameValue("gitHubExtraRepos", ReadField(current, "gitHubExtraRepos"), extra);
            if (!urlChanged && !extraChanged) return null;

            var list = GitHubWatchList.Of(urlChanged ? url : current.GitRepoUrl, extraChanged ? extra : current.GitHubExtraRepos);
            if (list.OverLimit == 0) return null;
            return $"A project can watch at most {GitHubWatchList.MaxRepos} GitHub repositories (the Repository URL and Also watch together); " +
                   $"{list.OverLimit} too many are listed. Nothing was saved.";
        }

        private static bool SameValue(string field, string stored, string incoming)
        {
            if (field == "status" || field == "claudeProfile")
                return string.Equals(stored, incoming, StringComparison.OrdinalIgnoreCase);
            if (field == "name")
                return string.Equals(stored, incoming, StringComparison.Ordinal);
            // Null and blank are the same stored state for an optional text field.
            return string.Equals(string.IsNullOrEmpty(stored) ? null : stored, incoming, StringComparison.Ordinal);
        }

        /// <summary>The stored value of a field, in the same form <see cref="NormalizeValue"/> produces.</summary>
        internal static string ReadField(Project p, string field)
        {
            switch (field)
            {
                case "name": return p.Name;
                case "description": return p.Description;
                case "projectType": return p.ProjectType;
                case "status": return Project.NormalizeStatus(p.Status).ToLowerInvariant();
                case "currentVersion": return p.CurrentVersion;
                case "icon": return p.Icon;
                case "iconColor": return p.IconColor;
                case "isPinned": return p.IsPinned ? "true" : "false";
                case "createdBy": return p.CreatedBy;
                case "claudeProfile": return ClaudeProfile.NormalizeName(p.ClaudeProfile);
                case "launchMode": return Project.LaunchModeToStorage(p.LaunchMode);
                case "claudeModel": return ClaudeModelLaunchPolicy.Normalize(p.ClaudeModel);
                case "claudeHelperModel": return ClaudeModelLaunchPolicy.Normalize(p.ClaudeHelperModel);
                case "claudeSubagentModel": return ClaudeModelLaunchPolicy.Normalize(p.ClaudeSubagentModel);
                case "claudeExtraArgs": return NormalizeExtraArgs(p.ClaudeExtraArgs);
                case "claudePermissionMode": return ClaudePermissionModePolicy.Normalize(p.ClaudePermissionMode);
                case "maxHelpers": return p.MaxHelpers.HasValue && MaxHelpersSetting.IsValid(p.MaxHelpers.Value)
                    ? p.MaxHelpers.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                case "defaultTerminal": return TerminalKindHelper.Normalize(p.DefaultTerminal);
                case "quietStart": return p.IsQuietStart ? "true" : "false";
                case "teamLead": return p.TeamLead;
                case "launchCommand": return p.LaunchCommand;
                case "sourcePath": return p.SourcePath;
                case "deployPath": return p.DeployPath;
                case "buildOutputPath": return p.BuildOutputPath;
                case "buildCommand": return p.BuildCommand;
                case "deployCommand": return p.DeployCommand;
                case "gitRepoUrl": return p.GitRepoUrl;
                case "gitDefaultBranch": return p.GitDefaultBranch;
                case "gitAutoCommit": return p.GitAutoCommit ? "true" : "false";
                case "sourceControlAccountId": return p.SourceControlAccountId;
                case "changeLog": return p.ChangeLog;
                case "gitHubWatchMode": return GitHubWatchSettings.ModeToStorage(p.GitHubWatchMode);
                case "gitHubCheckOnStart": return p.GitHubCheckOnStart ? "true" : "false";
                case "gitHubCheckInterval": return GitHubWatchSettings.IntervalToStorage(p.GitHubCheckInterval);
                case "gitHubExtraRepos": return NormalizeExtraRepos(p.GitHubExtraRepos);
                default: throw new ArgumentOutOfRangeException(nameof(field), field, "Not an editable project field.");
            }
        }

        // ── project.json ───────────────────────────────────────────────────────────

        // project.json carries name and description (IProjectSettingsHost.ProjectRenamed syncs those), plus these.
        private static readonly string[] ProjectJsonFields = { "changeLog", "currentVersion", "isPinned", "defaultTerminal", "claudeProfile" };

        private void SyncProjectJson(Project current, Dictionary<string, string> changed, ProjectSettingsSaveResult result)
        {
            if (!ProjectJsonFields.Any(changed.ContainsKey) || string.IsNullOrWhiteSpace(current.Path))
                return;

            try
            {
                bool written = _projectService.UpdateProjectJson(current.Path, current.Id, file =>
                {
                    if (changed.TryGetValue("changeLog", out var log)) file.ChangeLog = log;
                    if (changed.TryGetValue("currentVersion", out var version)) file.CurrentVersion = version;
                    if (changed.TryGetValue("isPinned", out var pinned)) file.IsPinned = pinned == "true";
                    if (changed.TryGetValue("defaultTerminal", out var terminal)) file.DefaultTerminal = terminal;
                    if (changed.TryGetValue("claudeProfile", out var profile)) file.ClaudeProfile = profile;
                });
                // No project.json, or one answering to another id, is a folder this project does not
                // carry a portable copy in; only say so when the file exists and disagrees.
                if (!written && _projectService.IsProjectDirectory(current.Path))
                    result.Warnings.Add($"The project.json in '{current.Path}' was not updated: it belongs to a different project id or could not be read.");
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                result.Warnings.Add($"The project.json in '{current.Path}' was not updated: {ex.Message}");
            }
        }

        // ── Child tables ───────────────────────────────────────────────────────────

        private static string ValidateLists(ProjectSettingsUpdate u)
        {
            string dup =
                FirstDuplicate(u.Agents?.Select(a => a.AgentName), "agent") ??
                FirstDuplicate(u.SpecialistAgents?.Select(a => a.AgentType), "specialist agent") ??
                FirstDuplicate(u.McpServers?.Select(a => a.ServerName), "MCP server") ??
                FirstDuplicate(u.Skills?.Select(a => a.SkillName), "skill");
            if (dup != null) return dup;

            if (u.Paths != null && u.Paths.Any(p => string.IsNullOrWhiteSpace(p.PathValue)))
                return "Every project path needs a path.";
            if (u.Prompts != null && u.Prompts.Any(p => string.IsNullOrWhiteSpace(p.PromptText)))
                return "Every prompt needs text.";
            return null;
        }

        // Rows are keyed by name in these tables (UNIQUE(project_id, name)); a blank key is a row the
        // user left empty and is skipped, as the old grids did.
        private static string FirstDuplicate(IEnumerable<string> keys, string what)
        {
            if (keys == null) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in keys.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                if (!seen.Add(k)) return $"The {what} '{k}' is listed twice.";
            }
            return null;
        }

        /// <summary>Diff-saves the agent rows; true when any agent's extra Claude flags changed (ticket 5380b6fb).</summary>
        private bool SaveAgents(string projectId, List<ProjectAgent> rows)
        {
            if (rows == null) return false;
            var keep = rows.Where(r => !string.IsNullOrWhiteSpace(r.AgentName)).ToList();
            var keepNames = new HashSet<string>(keep.Select(r => r.AgentName), StringComparer.Ordinal);
            var storedRows = _db.GetProjectAgents(projectId);
            static string ExtraOf(IEnumerable<ProjectAgent> list) => JoinRows(list
                .Where(a => !string.IsNullOrWhiteSpace(a.AgentName) && NormalizeExtraArgs(a.ExtraArgs) != null)
                .Select(a => Row(a.AgentName, NormalizeExtraArgs(a.ExtraArgs))));
            bool extraChanged = !string.Equals(ExtraOf(storedRows), ExtraOf(keep), StringComparison.Ordinal);
            foreach (var stored in storedRows.Where(s => !keepNames.Contains(s.AgentName)))
                _db.DeleteProjectAgent(projectId, stored.AgentName);
            foreach (var r in keep)
                _db.SaveProjectAgent(new ProjectAgent { ProjectId = projectId, AgentName = r.AgentName, Role = r.Role, PreferredModel = r.PreferredModel, ExtraArgs = r.ExtraArgs });
            return extraChanged;
        }

        private void SaveSpecialists(string projectId, List<ProjectSpecialistAgent> rows)
        {
            if (rows == null) return;
            var keep = rows.Where(r => !string.IsNullOrWhiteSpace(r.AgentType)).ToList();
            var keepNames = new HashSet<string>(keep.Select(r => r.AgentType), StringComparer.Ordinal);
            foreach (var stored in _db.GetProjectSpecialistAgents(projectId).Where(s => !keepNames.Contains(s.AgentType)))
                _db.DeleteProjectSpecialistAgent(projectId, stored.AgentType);
            foreach (var r in keep)
                _db.SaveProjectSpecialistAgent(new ProjectSpecialistAgent { ProjectId = projectId, AgentType = r.AgentType, IsEnabled = r.IsEnabled, CustomPrompt = r.CustomPrompt });
        }

        /// <returns>True when the stored set of servers or any enabled flag changed.</returns>
        private bool SaveMcpServers(string projectId, List<ProjectMcpServer> rows)
        {
            if (rows == null) return false;
            var stored = _db.GetProjectMcpServers(projectId);
            var keep = rows.Where(r => !string.IsNullOrWhiteSpace(r.ServerName)).ToList();
            var keepNames = new HashSet<string>(keep.Select(r => r.ServerName), StringComparer.Ordinal);

            bool changed = false;
            foreach (var s in stored.Where(s => !keepNames.Contains(s.ServerName)))
            {
                _db.DeleteProjectMcpServer(projectId, s.ServerName);
                changed = true;
            }
            foreach (var r in keep)
            {
                var before = stored.FirstOrDefault(s => string.Equals(s.ServerName, r.ServerName, StringComparison.Ordinal));
                if (before != null && before.IsEnabled == r.IsEnabled)
                    continue;
                _db.SaveProjectMcpServer(new ProjectMcpServer { ProjectId = projectId, ServerName = r.ServerName, IsEnabled = r.IsEnabled });
                changed = true;
            }
            return changed;
        }

        private void SaveSkills(string projectId, List<ProjectSkill> rows)
        {
            if (rows == null) return;
            var keep = rows.Where(r => !string.IsNullOrWhiteSpace(r.SkillName)).ToList();
            var keepNames = new HashSet<string>(keep.Select(r => r.SkillName), StringComparer.Ordinal);
            foreach (var stored in _db.GetProjectSkills(projectId).Where(s => !keepNames.Contains(s.SkillName)))
                _db.DeleteProjectSkill(projectId, stored.SkillName);
            foreach (var r in keep)
                _db.SaveProjectSkill(new ProjectSkill { ProjectId = projectId, SkillName = r.SkillName, IsEnabled = r.IsEnabled });
        }

        // Paths and prompts are keyed by row id. An id the project does not own is treated as new, so a
        // save can never update or delete another project's row.
        private void SavePaths(string projectId, List<ProjectPath> rows)
        {
            if (rows == null) return;
            var storedIds = new HashSet<int>(_db.GetProjectPaths(projectId).Select(p => p.Id));
            var keepIds = new HashSet<int>(rows.Where(r => storedIds.Contains(r.Id)).Select(r => r.Id));
            foreach (var id in storedIds.Where(id => !keepIds.Contains(id)))
                _db.DeleteProjectPath(id);
            foreach (var r in rows)
            {
                _db.SaveProjectPath(new ProjectPath
                {
                    Id = storedIds.Contains(r.Id) ? r.Id : 0,
                    ProjectId = projectId,
                    PathType = r.PathType,
                    PathValue = r.PathValue,
                    Description = r.Description,
                });
            }
        }

        private void SavePrompts(string projectId, List<ProjectPromptEntry> rows)
        {
            if (rows == null) return;
            var storedIds = new HashSet<int>(_db.GetProjectPrompts(projectId).Select(p => p.Id));
            var keepIds = new HashSet<int>(rows.Where(r => storedIds.Contains(r.Id)).Select(r => r.Id));
            foreach (var id in storedIds.Where(id => !keepIds.Contains(id)))
                _db.DeleteProjectPrompt(id);
            foreach (var r in rows)
            {
                _db.SaveProjectPrompt(new ProjectPromptEntry
                {
                    Id = storedIds.Contains(r.Id) ? r.Id : 0,
                    ProjectId = projectId,
                    PromptType = r.PromptType,
                    PromptText = r.PromptText,
                    DisplayOrder = r.DisplayOrder,
                });
            }
        }
    }
}
