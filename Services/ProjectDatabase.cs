using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
// Use fully-qualified names to distinguish two Project classes:
//   MultiTerminal.MCPServer.Models.Project  — lightweight kanban-grouping model used by MessageBroker
//   MultiTerminal.Models.Project            — rich file-based project model with all new fields

namespace MultiTerminal.Services
{
    /// <summary>
    /// SQLite database service for persisting Projects.
    /// Uses the same database as TaskDatabase at %APPDATA%\multiterminal\multiterminal.db
    ///
    /// Supports two Project models:
    ///  - MCPServer.Models.Project  (lightweight, used by MessageBroker cache)
    ///  - Models.Project            (rich model, used by ProjectContextService / new features)
    /// </summary>
    public class ProjectDatabase : IDisposable
    {
        private readonly string _databasePath;
        private SQLiteConnection _connection;
        private bool _isDisposed;

        // G9: serializes access to the shared _connection THROUGH THIS CLASS'S METHODS. After the G8
        // ProjectService unification this one ProjectDatabase is reachable concurrently from the UI
        // thread, Kestrel REST threads (CreateProject), gateway threads, and the CodeGraphWatcher timer
        // — concurrent ExecuteReader/ExecuteNonQuery on one System.Data.SQLite connection throws
        // 'database is locked'/busy. Mirrors TaskDatabase._dbLock: every public connection-touching
        // method below wraps its body in lock (_dbLock). Private reader helpers stay lock-free (they
        // run inside a locked block); the migration/schema methods run once in the ctor before any
        // concurrency. NOTE: this does NOT GLOBALLY serialize the connection — callers that borrow the
        // exposed Connection property (below) run commands the lock never sees (same escape hatch as
        // TaskDatabase). Closing that hole is a separate cross-service-serialization concern.
        private readonly object _dbLock = new object();

        // The Connection property was DELETED in ticket bb2b0104 (same close-out as TaskDatabase.Connection).
        // Callers that used to borrow this handle to read sibling tables (e.g. source_control_accounts via
        // SourceControlAccountService) now open their OWN connection through MultiterminalDb.Open(). Invariant:
        // one owner per connection; no class touches another's handle.

        /// <summary>
        /// Creates a new ProjectDatabase instance.
        /// </summary>
        public ProjectDatabase()
        {
            _databasePath = TaskDatabase.GetDatabasePath();
            InitializeDatabase();
        }

        private void InitializeDatabase()
        {
            // Open through the one factory (bb2b0104 condition 2) — same WAL / pooling / busy_timeout
            // as every other owner. ProjectDatabase owns this connection and serializes its own access
            // via _dbLock; no other class touches this handle (the Connection escape hatch was deleted).
            _connection = MultiterminalDb.Open();

            CreateSchema();

            // Run migrations for schema changes (additive, non-destructive)
            MigrateAddNewProjectColumns();
            MigrateAddAssociationTables();
            MigrateAddProjectAgentExtraArgs();

            // Drop the mcp_registry table — gateway is now the source of truth for server catalog
            MigrateDropMcpRegistry();

            // One-time repair: heal any projects.path that points at a git-worktree directory
            // (written before the canonical-path write-guard existed). Task 19d0d867.
            MigrateRepairOrphanedWorktreePaths();
        }

        /// <summary>
        /// One-time, idempotent repair (task 19d0d867): rewrite any <c>projects.path</c> that points
        /// at a git-worktree directory back to its stable repo root. A worktree path is ephemeral —
        /// once the worktree is pruned the project becomes invisible to <see cref="CodeGraphWatcher"/>
        /// and every other path-dependent feature (the watcher's <c>Directory.Exists</c> gate skipped
        /// it silently). The write-guard (<see cref="CanonicalizeProjectPath"/>) stops new worktree
        /// paths from being persisted; this sweep heals rows written before that guard existed.
        ///
        /// <para>Idempotent: re-running finds nothing once paths are canonical. Only rewrites when a
        /// stable repo root is resolvable (validated to contain <c>.git</c>); a worktree whose repo
        /// root is also gone is left untouched and logged rather than guessed at.</para>
        /// </summary>
        private void MigrateRepairOrphanedWorktreePaths()
        {
            try
            {
                var rows = new List<(string Id, string Name, string Path, string SourcePath)>();
                using (var sel = new SQLiteCommand(
                    "SELECT id, name, path, source_path FROM projects WHERE path IS NOT NULL AND path <> ''", _connection))
                using (var r = sel.ExecuteReader())
                {
                    while (r.Read())
                        rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2),
                            r.IsDBNull(3) ? null : r.GetString(3)));
                }
                if (rows.Count == 0) return;

                int repaired = 0;
                foreach (var row in rows)
                {
                    // CanonicalizeProjectPath returns the input unchanged for non-worktree paths and
                    // for worktree paths with no resolvable target (it logs the latter as a warning).
                    string target = CanonicalizeProjectPath(row.Path, row.SourcePath, row.Id, row.Name);
                    if (string.Equals(target, row.Path, StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var upd = new SQLiteCommand(
                        "UPDATE projects SET path = @p, updated_at = @u WHERE id = @id", _connection);
                    upd.Parameters.AddWithValue("@p", target);
                    upd.Parameters.AddWithValue("@u", DateTime.UtcNow);
                    upd.Parameters.AddWithValue("@id", row.Id);
                    upd.ExecuteNonQuery();
                    repaired++;
                }

                if (repaired > 0)
                    System.Diagnostics.Debug.WriteLine(
                        $"[ProjectDatabase] Worktree-path migration: repaired {repaired} of {rows.Count} project path(s).");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ProjectDatabase] MigrateRepairOrphanedWorktreePaths failed: {ex.Message}");
            }
        }

        private void CreateSchema()
        {
            const string schema = @"
                -- Projects table
                CREATE TABLE IF NOT EXISTS projects (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT,
                    path TEXT,
                    created_by TEXT,
                    created_at DATETIME NOT NULL,
                    updated_at DATETIME NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_projects_name ON projects(name);
                CREATE INDEX IF NOT EXISTS idx_projects_created_by ON projects(created_by);
            ";

            using var command = new SQLiteCommand(schema, _connection);
            command.ExecuteNonQuery();
        }

        /// <summary>
        /// Migration to add enhanced project columns to the projects table.
        /// Adds: source_path, deploy_path, build_output_path, build_command, deploy_command,
        /// launch_command, project_type, current_version, change_log, is_pinned, icon, icon_color,
        /// last_opened_at, git_repo_url, git_default_branch, git_auto_commit
        /// </summary>
        private void MigrateAddNewProjectColumns()
        {
            const string checkSql = "PRAGMA table_info(projects)";
            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var command = new SQLiteCommand(checkSql, _connection))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    existingColumns.Add(reader.GetString(1));
                }
            }

            var newColumns = new List<(string name, string definition)>
            {
                // 'path' is created by ProjectDatabase's own CREATE TABLE, but TaskDatabase
                // (constructed FIRST — MessageBroker builds _taskDb before _projectDb) also does
                // CREATE TABLE IF NOT EXISTS projects with a 6-column subset that OMITS 'path'.
                // On a clean install TaskDatabase wins the IF-NOT-EXISTS race, so ProjectDatabase's
                // CREATE no-ops and 'path' is never created — then GetAllRichProjects' SELECT of
                // 'path' throws "no such column", the Home screen's project push is swallowed, and
                // the skeleton cards hang forever. Adding it to this idempotent list heals every
                // fresh/already-broken DB on next launch (no-op where 'path' already exists). task df1f521f
                ("path",               "TEXT"),
                ("source_path",        "TEXT"),
                ("deploy_path",        "TEXT"),
                ("build_output_path",  "TEXT"),
                ("build_command",      "TEXT"),
                ("deploy_command",     "TEXT"),
                ("launch_command",     "TEXT"),
                ("project_type",       "TEXT"),
                ("current_version",    "TEXT"),
                ("change_log",         "TEXT"),
                ("is_pinned",          "INTEGER DEFAULT 0"),
                ("icon",               "TEXT"),
                ("icon_color",         "TEXT"),
                ("last_opened_at",     "DATETIME"),
                ("git_repo_url",       "TEXT"),
                ("git_default_branch", "TEXT"),
                ("git_auto_commit",    "INTEGER DEFAULT 0"),
                ("team_lead",          "TEXT"),
                ("default_terminal",   "TEXT NOT NULL DEFAULT 'claude-code'"),
                ("source_control_account_id", "TEXT"),
                ("status",             "TEXT DEFAULT 'active'"),
                // No DEFAULT: NULL reads as off, so every existing project keeps today's startup
                // (Owner decision, GitHub #34 / task e0fa9d90). Project.QuietStart explains why null.
                ("quiet_start",        "INTEGER"),
                // Claude Code config profile NAME (ticket c8ee0eec, GitHub #21). NULL = the implicit
                // Default profile, so every existing project keeps launching as it does today.
                ("claude_profile",     "TEXT"),
                // No DEFAULT: NULL reads as 'ask' (task ec2ed636), so every existing project keeps
                // prompting. Project.ParseLaunchMode maps NULL/unknown to Ask.
                ("launch_mode",        "TEXT"),
                // GitHub watch (task 92eeeb47). No DEFAULTs: NULL reads as off, so no existing
                // project starts calling GitHub. SQLite-only, like launch_mode.
                ("github_watch_mode",     "TEXT"),
                ("github_check_on_start", "INTEGER"),
                ("github_check_interval", "TEXT"),
                // Per-project Claude model (ticket b0d2f090). No DEFAULT: NULL = use the global setting
                // (Settings > General), so every existing project keeps the machine-wide choice.
                ("claude_model",          "TEXT"),
                ("claude_helper_model",   "TEXT"),
                ("claude_subagent_model", "TEXT"),
                // Extra GitHub repositories to watch besides git_repo_url (ticket a923589f): one per line,
                // free text. NULL = none. SQLite-only, not in project.json or the SaveRichProject UPSERT.
                ("github_extra_repos",    "TEXT"),
                // Folders the project lived in before a Move Project (ticket 6f879683), newline-separated,
                // oldest first. Written only by ProjectRelocationStore; read so old Claude sessions stay
                // resumable. SQLite-only, not in project.json or the SaveRichProject UPSERT.
                ("previous_paths",        "TEXT"),
                // Extra Claude Code flags (ticket 5380b6fb). NULL = none.
                ("claude_extra_args",     "TEXT"),
                // Max helpers at once for this project (ticket 6294c8d9). No DEFAULT: NULL = use the
                // global setting (Settings > General), so every existing project follows it.
                ("max_helpers",           "INTEGER NULL"),
                // Permission mode of this project's Claude terminals (ticket f5ba0186): bypass, auto or manual.
                // NULL = use the global setting. SQLite-only, not in project.json or the SaveRichProject UPSERT.
                ("claude_permission_mode", "TEXT")
            };

            foreach (var (colName, colDef) in newColumns)
            {
                if (!existingColumns.Contains(colName))
                {
                    string alterSql = $"ALTER TABLE projects ADD COLUMN {colName} {colDef}";
                    // CA2100: colName/colDef come from the hardcoded newColumns tuple list above — no user input reaches this SQL.
                    #pragma warning disable CA2100
                    using var alterCommand = new SQLiteCommand(alterSql, _connection);
                    #pragma warning restore CA2100
                    alterCommand.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Adds <c>project_agents.extra_args</c> (ticket 5380b6fb): extra Claude Code flags for one agent's
        /// terminals. Nullable, no DEFAULT: NULL = none, so every existing agent row launches as before.
        /// </summary>
        private void MigrateAddProjectAgentExtraArgs()
        {
            bool has = false;
            using (var info = new SQLiteCommand("PRAGMA table_info(project_agents)", _connection))
            using (var reader = info.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "extra_args", StringComparison.OrdinalIgnoreCase))
                        has = true;
                }
            }

            if (!has)
            {
                using var alter = new SQLiteCommand("ALTER TABLE project_agents ADD COLUMN extra_args TEXT", _connection);
                alter.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Migration to create the 6 association tables for project-related entities.
        /// All tables use foreign keys referencing projects.id with ON DELETE CASCADE.
        /// </summary>
        private void MigrateAddAssociationTables()
        {
            const string createSql = @"
                -- Agents assigned to a project
                CREATE TABLE IF NOT EXISTS project_agents (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    agent_name TEXT NOT NULL,
                    role TEXT,
                    preferred_model TEXT,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE,
                    UNIQUE(project_id, agent_name)
                );
                CREATE INDEX IF NOT EXISTS idx_project_agents_project ON project_agents(project_id);

                -- MCP servers configured for a project
                CREATE TABLE IF NOT EXISTS project_mcp_servers (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    server_name TEXT NOT NULL,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE,
                    UNIQUE(project_id, server_name)
                );
                CREATE INDEX IF NOT EXISTS idx_project_mcp_servers_project ON project_mcp_servers(project_id);

                -- Specialist agents for a project (devils-advocate, verifier, etc.)
                CREATE TABLE IF NOT EXISTS project_specialist_agents (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    agent_type TEXT NOT NULL,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    custom_prompt TEXT,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE,
                    UNIQUE(project_id, agent_type)
                );
                CREATE INDEX IF NOT EXISTS idx_project_specialist_agents_project ON project_specialist_agents(project_id);

                -- Projects deleted in MT (GitHub #102, ticket da0fcff8): a leftover .claude/project.json
                -- carrying one of these ids is never re-adopted silently; New Project offers Restore or New.
                CREATE TABLE IF NOT EXISTS deleted_projects (
                    id TEXT PRIMARY KEY COLLATE NOCASE, -- the reads also say COLLATE NOCASE, whatever this table was created with
                    name TEXT,
                    path TEXT,
                    deleted_at DATETIME NOT NULL
                );

                -- Important paths for a project
                CREATE TABLE IF NOT EXISTS project_paths (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    path_type TEXT NOT NULL,
                    path_value TEXT NOT NULL,
                    description TEXT,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_project_paths_project ON project_paths(project_id);

                -- Prompts/instructions for a project
                CREATE TABLE IF NOT EXISTS project_prompts (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    prompt_type TEXT NOT NULL,
                    prompt_text TEXT NOT NULL,
                    display_order INTEGER DEFAULT 0,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS idx_project_prompts_project ON project_prompts(project_id);

                -- Skills enabled for a project
                CREATE TABLE IF NOT EXISTS project_skills (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    skill_name TEXT NOT NULL,
                    is_enabled INTEGER NOT NULL DEFAULT 1,
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE,
                    UNIQUE(project_id, skill_name)
                );
                CREATE INDEX IF NOT EXISTS idx_project_skills_project ON project_skills(project_id);

                -- GitHub watch (task 92eeeb47): per project and repo, the newest issue/PR number
                -- already accounted for. GitHub numbers issues and PRs from one rising sequence, so
                -- anything above the baseline is new.
                CREATE TABLE IF NOT EXISTS github_watch_state (
                    project_id TEXT NOT NULL,
                    repo TEXT NOT NULL,
                    -- NULL until a check SUCCEEDS: a failed first check must not invent a baseline
                    -- (0 would make the whole backlog new; pipeline Run 1).
                    baseline_number INTEGER,
                    last_checked_at DATETIME,
                    last_success_at DATETIME,
                    last_error TEXT,
                    -- Open issue and PR counts at the last check that could read them (task e4924065),
                    -- shown in each of the project's terminal headers. NULL = not known yet.
                    open_issues INTEGER,
                    open_prs INTEGER,
                    counts_at DATETIME,
                    PRIMARY KEY (project_id, repo)
                );

                -- New issues/PRs waiting to be told to the project's agent (task e4924065). A row is
                -- deleted once delivered; it waits while no agent pane for the project is open or the
                -- agent is mid-turn.
                CREATE TABLE IF NOT EXISTS github_watch_pending (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    project_id TEXT NOT NULL,
                    repo TEXT NOT NULL,
                    number INTEGER NOT NULL,
                    is_pr INTEGER NOT NULL DEFAULT 0,
                    task_id TEXT,
                    url TEXT,
                    created_at DATETIME NOT NULL,
                    UNIQUE (project_id, repo, number)
                );

                -- One row per issue/PR the watcher reported; the INSERT OR IGNORE on it is what
                -- makes a card at most once, even if two checks overlap.
                CREATE TABLE IF NOT EXISTS github_watch_seen (
                    project_id TEXT NOT NULL,
                    repo TEXT NOT NULL,
                    number INTEGER NOT NULL,
                    is_pr INTEGER NOT NULL DEFAULT 0,
                    task_id TEXT,
                    seen_at DATETIME NOT NULL,
                    PRIMARY KEY (project_id, repo, number)
                );
            ";

            // A github_watch_state from an unreleased build of task 92eeeb47 has a NOT NULL baseline and
            // no last_success_at, and CREATE TABLE IF NOT EXISTS would keep it. Nothing in it is worth
            // keeping (it only holds baselines), so drop it and let the CREATE below make it again.
            using (var probe = new SQLiteCommand(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'github_watch_state' " +
                "AND NOT EXISTS (SELECT 1 FROM pragma_table_info('github_watch_state') WHERE name = 'last_success_at')", _connection))
            {
                if (Convert.ToInt64(probe.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
                {
                    using var drop = new SQLiteCommand("DROP TABLE github_watch_state", _connection);
                    drop.ExecuteNonQuery();
                }
            }

            using var command = new SQLiteCommand(createSql, _connection);
            command.ExecuteNonQuery();

            // The open counts (task e4924065) came after the table shipped (task 92eeeb47).
            var stateColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = new SQLiteCommand("SELECT name FROM pragma_table_info('github_watch_state')", _connection))
            using (var reader = info.ExecuteReader())
            {
                while (reader.Read()) stateColumns.Add(reader.GetString(0));
            }
            foreach (var (name, definition) in new[] { ("open_issues", "INTEGER"), ("open_prs", "INTEGER"), ("counts_at", "DATETIME") })
            {
                if (stateColumns.Contains(name)) continue;
                // CA2100: name/definition come from the literal list above; no input reaches this SQL.
#pragma warning disable CA2100
                using var alter = new SQLiteCommand($"ALTER TABLE github_watch_state ADD COLUMN {name} {definition}", _connection);
#pragma warning restore CA2100
                alter.ExecuteNonQuery();
            }

            // The typed-case repository name of a queued notice (ticket a923589f, pipeline Run 1): the key
            // columns are lowercase, the notice text keeps the case the Owner typed.
            bool hasDisplay = false;
            using (var info = new SQLiteCommand("SELECT name FROM pragma_table_info('github_watch_pending')", _connection))
            using (var reader = info.ExecuteReader())
            {
                while (reader.Read()) hasDisplay |= string.Equals(reader.GetString(0), "repo_display", StringComparison.OrdinalIgnoreCase);
            }
            if (!hasDisplay)
            {
                using var alter = new SQLiteCommand("ALTER TABLE github_watch_pending ADD COLUMN repo_display TEXT", _connection);
                alter.ExecuteNonQuery();
            }

            MigrateGitHubWatchRepoKeys();
        }

        /// <summary>
        /// The one key every github_watch_* table is read and written under (ticket a923589f, pipeline
        /// Run 1): the repository name in invariant lowercase. GitHub treats owner and name in any case as
        /// the same repository, and the watch list already compares that way, so the state must too. A
        /// typed-case name is kept separately where text needs it (github_watch_pending.repo_display).
        /// </summary>
        internal static string RepoKey(string repo) => repo?.ToLowerInvariant();

        /// <summary>
        /// Lowercases <c>repo</c> in github_watch_state, _seen and _pending, merging rows that differ only
        /// in case, in ONE transaction. Safe to run again: it only touches a group that has a row whose
        /// repo is not already its lowercase form, so a migrated database does nothing. State keeps the
        /// highest baseline and the newest times, error and counts; seen and pending keep one row per
        /// item and never lose a task id.
        /// </summary>
        internal void MigrateGitHubWatchRepoKeys()
        {
            // GATE BEFORE _dbLock, the SqliteWriteGate lock-ordering rule. It runs once at startup, so
            // holding the gate across the cheap probe below costs nothing.
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.MigrateGitHubWatchRepoKeys", null);
            lock (_dbLock)
            {
                // Cheap exit for the normal case (already migrated): no row with an upper-case letter in repo.
                bool needed = false;
                foreach (string table in new[] { "github_watch_state", "github_watch_pending", "github_watch_seen" })
                {
                    // CA2100: the table name comes from the literal list above.
#pragma warning disable CA2100
                    using var probe = new SQLiteCommand($"SELECT COUNT(*) FROM {table} WHERE repo <> lower(repo) OR repo GLOB '*[A-Z]*'", _connection);
#pragma warning restore CA2100
                    if (Convert.ToInt64(probe.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0) { needed = true; break; }
                }
                if (!needed) return;

                using var tx = _connection.BeginTransaction();
                try
                {
                    MigrateStateRepoKeys(tx);
                    MigrateSeenRepoKeys(tx);
                    MigratePendingRepoKeys(tx);
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
        }

        private static string LowerOf(string repo) => repo.ToLowerInvariant();

        private void MigrateStateRepoKeys(SQLiteTransaction tx)
        {
            var rows = new List<(string Project, string Repo, int? Baseline, DateTime? Checked, DateTime? Success, string Error, int? Issues, int? Prs, DateTime? CountsAt)>();
            using (var read = new SQLiteCommand(
                "SELECT project_id, repo, baseline_number, last_checked_at, last_success_at, last_error, open_issues, open_prs, counts_at FROM github_watch_state", _connection, tx))
            using (var r = read.ExecuteReader())
            {
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetString(1),
                        r.IsDBNull(2) ? (int?)null : r.GetInt32(2),
                        r.IsDBNull(3) ? (DateTime?)null : r.GetDateTime(3),
                        r.IsDBNull(4) ? (DateTime?)null : r.GetDateTime(4),
                        r.IsDBNull(5) ? null : r.GetString(5),
                        r.IsDBNull(6) ? (int?)null : r.GetInt32(6),
                        r.IsDBNull(7) ? (int?)null : r.GetInt32(7),
                        r.IsDBNull(8) ? (DateTime?)null : r.GetDateTime(8)));
            }

            foreach (var group in rows.GroupBy(x => (x.Project, Key: LowerOf(x.Repo))))
            {
                if (group.All(x => x.Repo == group.Key.Key)) continue;   // already canonical, nothing to merge

                int? baseline = group.Where(x => x.Baseline.HasValue).Select(x => x.Baseline).DefaultIfEmpty(null).Max();
                DateTime? checkedAt = group.Where(x => x.Checked.HasValue).Select(x => x.Checked).DefaultIfEmpty(null).Max();
                DateTime? success = group.Where(x => x.Success.HasValue).Select(x => x.Success).DefaultIfEmpty(null).Max();
                // The error and the counts come from the newest row that has them.
                var newest = group.OrderByDescending(x => x.Checked ?? DateTime.MinValue).First();
                var counted = group.Where(x => x.Issues.HasValue && x.Prs.HasValue)
                                   .OrderByDescending(x => x.CountsAt ?? DateTime.MinValue).ToList();
                bool hasCounts = counted.Count > 0;

                using (var del = new SQLiteCommand("DELETE FROM github_watch_state WHERE project_id = @p AND lower(repo) = @k", _connection, tx))
                {
                    del.Parameters.AddWithValue("@p", group.Key.Project);
                    del.Parameters.AddWithValue("@k", group.Key.Key);
                    del.ExecuteNonQuery();
                }
                using var ins = new SQLiteCommand(@"
                    INSERT INTO github_watch_state (project_id, repo, baseline_number, last_checked_at, last_success_at, last_error, open_issues, open_prs, counts_at)
                    VALUES (@p, @k, @b, @c, @s, @e, @i, @pr, @ca)", _connection, tx);
                ins.Parameters.AddWithValue("@p", group.Key.Project);
                ins.Parameters.AddWithValue("@k", group.Key.Key);
                ins.Parameters.AddWithValue("@b", baseline.HasValue ? (object)baseline.Value : DBNull.Value);
                ins.Parameters.AddWithValue("@c", checkedAt.HasValue ? (object)checkedAt.Value : DBNull.Value);
                ins.Parameters.AddWithValue("@s", success.HasValue ? (object)success.Value : DBNull.Value);
                ins.Parameters.AddWithValue("@e", (object)newest.Error ?? DBNull.Value);
                ins.Parameters.AddWithValue("@i", hasCounts ? (object)counted[0].Issues.Value : DBNull.Value);
                ins.Parameters.AddWithValue("@pr", hasCounts ? (object)counted[0].Prs.Value : DBNull.Value);
                ins.Parameters.AddWithValue("@ca", hasCounts && counted[0].CountsAt.HasValue ? (object)counted[0].CountsAt.Value : DBNull.Value);
                ins.ExecuteNonQuery();
            }
        }

        private void MigrateSeenRepoKeys(SQLiteTransaction tx)
        {
            var rows = new List<(string Project, string Repo, int Number, int IsPr, string TaskId, DateTime SeenAt)>();
            using (var read = new SQLiteCommand("SELECT project_id, repo, number, is_pr, task_id, seen_at FROM github_watch_seen", _connection, tx))
            using (var r = read.ExecuteReader())
            {
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetDateTime(5)));
            }

            foreach (var group in rows.GroupBy(x => (x.Project, Key: LowerOf(x.Repo), x.Number)))
            {
                if (group.All(x => x.Repo == group.Key.Key)) continue;

                string taskId = group.Select(x => x.TaskId).FirstOrDefault(t => !string.IsNullOrEmpty(t));
                int isPr = group.Max(x => x.IsPr);
                DateTime seenAt = group.Min(x => x.SeenAt);

                using (var del = new SQLiteCommand("DELETE FROM github_watch_seen WHERE project_id = @p AND lower(repo) = @k AND number = @n", _connection, tx))
                {
                    del.Parameters.AddWithValue("@p", group.Key.Project);
                    del.Parameters.AddWithValue("@k", group.Key.Key);
                    del.Parameters.AddWithValue("@n", group.Key.Number);
                    del.ExecuteNonQuery();
                }
                using var ins = new SQLiteCommand(
                    "INSERT INTO github_watch_seen (project_id, repo, number, is_pr, task_id, seen_at) VALUES (@p, @k, @n, @pr, @t, @at)", _connection, tx);
                ins.Parameters.AddWithValue("@p", group.Key.Project);
                ins.Parameters.AddWithValue("@k", group.Key.Key);
                ins.Parameters.AddWithValue("@n", group.Key.Number);
                ins.Parameters.AddWithValue("@pr", isPr);
                ins.Parameters.AddWithValue("@t", (object)taskId ?? DBNull.Value);
                ins.Parameters.AddWithValue("@at", seenAt);
                ins.ExecuteNonQuery();
            }
        }

        private void MigratePendingRepoKeys(SQLiteTransaction tx)
        {
            var rows = new List<(long Id, string Project, string Repo, string Display, int Number, int IsPr, string TaskId, string Url, DateTime CreatedAt)>();
            using (var read = new SQLiteCommand("SELECT id, project_id, repo, repo_display, number, is_pr, task_id, url, created_at FROM github_watch_pending", _connection, tx))
            using (var r = read.ExecuteReader())
            {
                while (r.Read())
                    rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4), r.GetInt32(5),
                        r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetDateTime(8)));
            }

            foreach (var group in rows.GroupBy(x => (x.Project, Key: LowerOf(x.Repo), x.Number)))
            {
                if (group.All(x => x.Repo == group.Key.Key)) continue;

                // The lowest id stays (a delivery already counted by id keeps matching it); it takes any task id / url / typed name the others had.
                var keep = group.OrderBy(x => x.Id).First();
                string taskId = group.Select(x => x.TaskId).FirstOrDefault(t => !string.IsNullOrEmpty(t));
                string url = group.Select(x => x.Url).FirstOrDefault(u => !string.IsNullOrEmpty(u));
                string display = group.Select(x => x.Display ?? (x.Repo != group.Key.Key ? x.Repo : null)).FirstOrDefault(d => !string.IsNullOrEmpty(d));
                int isPr = group.Max(x => x.IsPr);
                DateTime created = group.Min(x => x.CreatedAt);

                foreach (var other in group.Where(x => x.Id != keep.Id))
                {
                    using var del = new SQLiteCommand("DELETE FROM github_watch_pending WHERE id = @id", _connection, tx);
                    del.Parameters.AddWithValue("@id", other.Id);
                    del.ExecuteNonQuery();
                }
                using var upd = new SQLiteCommand(
                    "UPDATE github_watch_pending SET repo = @k, repo_display = @d, is_pr = @pr, task_id = @t, url = @u, created_at = @at WHERE id = @id", _connection, tx);
                upd.Parameters.AddWithValue("@k", group.Key.Key);
                upd.Parameters.AddWithValue("@d", (object)display ?? DBNull.Value);
                upd.Parameters.AddWithValue("@pr", isPr);
                upd.Parameters.AddWithValue("@t", (object)taskId ?? DBNull.Value);
                upd.Parameters.AddWithValue("@u", (object)url ?? DBNull.Value);
                upd.Parameters.AddWithValue("@at", created);
                upd.Parameters.AddWithValue("@id", keep.Id);
                upd.ExecuteNonQuery();
            }
        }

        #region Project Operations (MCPServer.Models.Project — used by MessageBroker)

        /// <summary>
        /// Get a project by ID. Returns the lightweight MCPServer.Models.Project used by MessageBroker.
        /// </summary>
        public MultiTerminal.MCPServer.Models.Project GetProject(string projectId)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, name, description, path, created_by, created_at, updated_at
                    FROM projects
                    WHERE id = @id
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", projectId);
                using var reader = command.ExecuteReader();

                if (reader.Read())
                {
                    return ReadProject(reader);
                }

                return null;
            }
        }

        /// <summary>
        /// Get all projects. Returns lightweight MCPServer.Models.Project list used by MessageBroker.
        /// </summary>
        public List<MultiTerminal.MCPServer.Models.Project> GetAllProjects()
        {
            var projects = new List<MultiTerminal.MCPServer.Models.Project>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, name, description, path, created_by, created_at, updated_at
                    FROM projects
                    ORDER BY created_at DESC
                ";

                using var command = new SQLiteCommand(sql, _connection);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    projects.Add(ReadProject(reader));
                }
            }

            return projects;
        }

        /// <summary>
        /// Save a project (insert or update) using the lightweight MCPServer.Models.Project.
        /// Used by MessageBroker.
        /// </summary>
        public void SaveProject(MultiTerminal.MCPServer.Models.Project project)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    INSERT INTO projects (id, name, description, path, created_by, created_at, updated_at)
                    VALUES (@id, @name, @description, @path, @createdBy, @createdAt, @updatedAt)
                    ON CONFLICT(id) DO UPDATE SET
                        name = @name,
                        description = @description,
                        path = @path,
                        updated_at = @updatedAt
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", project.Id);
                command.Parameters.AddWithValue("@name", project.Name);
                command.Parameters.AddWithValue("@description", (object)project.Description ?? DBNull.Value);
                // 5-column model carries no source_path; repo-root derivation is the only signal.
                command.Parameters.AddWithValue("@path",
                    (object)CanonicalizeProjectPath(project.Path, null, project.Id, project.Name) ?? DBNull.Value);
                command.Parameters.AddWithValue("@createdBy", (object)project.CreatedBy ?? DBNull.Value);
                command.Parameters.AddWithValue("@createdAt", project.CreatedAt);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);

                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Update a project's name and description.
        /// </summary>
        /// <returns>True if a project was updated, false if project not found.</returns>
        public bool UpdateProject(string projectId, string name, string description)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    UPDATE projects
                    SET name = COALESCE(@name, name),
                        description = COALESCE(@description, description),
                        updated_at = @updatedAt
                    WHERE id = @id
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", projectId);
                command.Parameters.AddWithValue("@name", (object)name ?? DBNull.Value);
                command.Parameters.AddWithValue("@description", (object)description ?? DBNull.Value);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);

                return command.ExecuteNonQuery() > 0;
            }
        }

        // Whitelist of project columns that are safe to update via UpdateProjectField.
        // Boolean fields are stored as INTEGER 0/1 in SQLite.
        // "path" is deliberately absent (ticket 6f879683): it is the project's identity folder, and notes,
        // sessions, worktrees and Claude history are filed under it, so it changes only through Move
        // Project (ProjectRelocationService), which repoints all of them. A raw write here left them behind.
        private static readonly HashSet<string> _allowedProjectFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "name", "description", "source_path", "deploy_path", "build_output_path",
            "build_command", "deploy_command", "launch_command", "project_type", "current_version",
            "change_log", "icon", "icon_color", "git_repo_url", "git_default_branch", "git_auto_commit",
            "is_pinned", "status", "created_by", "last_opened_at", "team_lead", "default_terminal",
            "source_control_account_id", "quiet_start", "claude_profile",
            "github_watch_mode", "github_check_on_start", "github_check_interval",
            "claude_model", "claude_helper_model", "github_extra_repos", "claude_extra_args",
            "claude_subagent_model", "max_helpers", "claude_permission_mode"
        };

        // Map camelCase JS field names to snake_case SQLite column names.
        // JS sends data-field attributes in camelCase; SQLite columns are snake_case.
        private static readonly Dictionary<string, string> _fieldNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = "name", ["description"] = "description",
            ["sourcePath"] = "source_path", ["deployPath"] = "deploy_path",
            ["buildOutputPath"] = "build_output_path", ["buildCommand"] = "build_command",
            ["deployCommand"] = "deploy_command", ["launchCommand"] = "launch_command",
            ["projectType"] = "project_type", ["currentVersion"] = "current_version",
            ["changeLog"] = "change_log", ["icon"] = "icon", ["iconColor"] = "icon_color",
            ["gitRepoUrl"] = "git_repo_url", ["gitDefaultBranch"] = "git_default_branch",
            ["gitAutoCommit"] = "git_auto_commit", ["isPinned"] = "is_pinned",
            ["status"] = "status", ["createdBy"] = "created_by", ["lastOpenedAt"] = "last_opened_at",
            ["teamLead"] = "team_lead", ["defaultTerminal"] = "default_terminal",
            ["sourceControlAccountId"] = "source_control_account_id",
            ["quietStart"] = "quiet_start",
            ["claudeProfile"] = "claude_profile",
            ["gitHubWatchMode"] = "github_watch_mode",
            ["gitHubCheckOnStart"] = "github_check_on_start",
            ["gitHubCheckInterval"] = "github_check_interval",
            ["claudeModel"] = "claude_model",
            ["claudeHelperModel"] = "claude_helper_model",
            ["claudeSubagentModel"] = "claude_subagent_model",
            ["gitHubExtraRepos"] = "github_extra_repos",
            ["claudeExtraArgs"] = "claude_extra_args",
            ["maxHelpers"] = "max_helpers",
            ["claudePermissionMode"] = "claude_permission_mode",
        };

        // Fields that map to INTEGER 0/1 booleans in the database.
        private static readonly HashSet<string> _booleanProjectFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "git_auto_commit", "is_pinned", "quiet_start", "github_check_on_start"
        };

        /// <summary>
        /// Update a single project field by column name.
        /// Uses a whitelist to prevent SQL injection via field name.
        /// Boolean fields ("git_auto_commit", "is_pinned") accept "true"/"false" strings
        /// or "1"/"0" and convert to INTEGER automatically.
        /// </summary>
        /// <returns>True if updated, false if project not found or field not allowed.</returns>
        public bool UpdateProjectField(string projectId, string fieldName, string value) =>
            UpdateProjectField(projectId, fieldName, value, pruneWatchList: true);

        /// <param name="pruneWatchList">False only for a caller that writes several watch-list fields in one
        /// save (ProjectSettingsService): it prunes once afterwards with <see cref="PruneGitHubWatchList"/>, so
        /// a repo that moves between Repository URL and Also watch is not dropped by the half-way state.</param>
        internal bool UpdateProjectField(string projectId, string fieldName, string value, bool pruneWatchList)
        {
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(fieldName))
                return false;

            // Normalize camelCase from JS to snake_case for SQLite
            if (_fieldNameMap.TryGetValue(fieldName, out var mapped))
                fieldName = mapped;

            // Enforce column whitelist — fieldName is embedded directly in SQL so it MUST be validated
            if (!_allowedProjectFields.TryGetValue(fieldName, out var canonicalField))
            {
                System.Diagnostics.Debug.WriteLine($"[ProjectDatabase] UpdateProjectField rejected disallowed field: {fieldName}");
                return false;
            }
            // The whitelist ignores case; everything after it compares exactly, so carry on with the
            // whitelist's own spelling. "GIT_REPO_URL" would otherwise be written while skipping the
            // GitHub watch reset below (task 92eeeb47, pipeline Run 3).
            fieldName = canonicalField;

            // Determine the parameter value — booleans are stored as 0/1 INTEGER
            object paramValue;
            if (_booleanProjectFields.Contains(fieldName))
            {
                bool boolVal = value == "true" || value == "1";
                paramValue = boolVal ? 1 : 0;
            }
            else if (string.Equals(fieldName, "claude_profile", StringComparison.OrdinalIgnoreCase))
            {
                // Blank or "Default" clears the column, the same as SetClaudeProfile.
                paramValue = (object)NormalizeClaudeProfileName(value) ?? DBNull.Value;
            }
            else if (string.Equals(fieldName, "max_helpers", StringComparison.OrdinalIgnoreCase))
            {
                // INTEGER NULL (ticket 6294c8d9): blank stores NULL ("use the global setting"); anything
                // that is not a whole number 1..32 is refused, so text never reaches the column.
                int? maxHelpers = MaxHelpersSetting.Parse(value);
                if (!maxHelpers.HasValue && !string.IsNullOrWhiteSpace(value))
                {
                    System.Diagnostics.Debug.WriteLine($"[ProjectDatabase] UpdateProjectField rejected max_helpers value: {value}");
                    return false;
                }
                paramValue = maxHelpers.HasValue ? maxHelpers.Value : DBNull.Value;
            }
            else
            {
                paramValue = (object)value ?? DBNull.Value;
            }

            // Safe to interpolate fieldName here because it passed the whitelist check above
            string sql = $"UPDATE projects SET {fieldName} = @value, updated_at = @updatedAt WHERE id = @id";

            lock (_dbLock)
            {
                bool listField = fieldName == "git_repo_url" || fieldName == "github_extra_repos";
                bool watchField = fieldName == "github_watch_mode";
                string oldValue = watchField ? ReadProjectText(projectId, fieldName) : null;
                // The watch list as it was, for the repos this write takes off it (ticket a923589f).
                var listBefore = listField && pruneWatchList ? ReadWatchList(projectId) : null;

                // CA2100 / CA3001: fieldName is whitelist-validated against _allowedProjectFields above (rejected if not present);
                // all user-supplied values (projectId, paramValue) flow through SQLiteParameter.
                #pragma warning disable CA2100
                #pragma warning disable CA3001
                using var command = new SQLiteCommand(sql, _connection);
                #pragma warning restore CA3001
                #pragma warning restore CA2100
                command.Parameters.AddWithValue("@id", projectId);
                command.Parameters.AddWithValue("@value", paramValue);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);

                bool updated = command.ExecuteNonQuery() > 0;
                // Here, not in one caller: the form, PATCH /api/projects/{id} and the MCP update_project
                // tool all write through this method (task 92eeeb47, pipeline Run 2).
                if (updated && watchField && ShouldResetGitHubWatch(fieldName, oldValue, value))
                    ResetGitHubWatchState(projectId);
                // Only a repo that LEFT the list loses its baseline; the others keep theirs, and an edit that
                // leaves a repo on the list (the ssh form of the same one, another line) changes nothing.
                if (updated && listBefore != null)
                    PruneGitHubWatchList(projectId, listBefore);
                // Watching turned off: the Owner no longer wants to hear, so drop what was waiting for
                // the agent (task e4924065, pipeline Run 1).
                if (updated && fieldName == "github_watch_mode"
                    && MultiTerminal.Models.GitHubWatchSettings.ParseMode(value) == MultiTerminal.Models.GitHubWatchMode.Off)
                {
                    using var drop = new SQLiteCommand("DELETE FROM github_watch_pending WHERE project_id = @id", _connection);
                    drop.Parameters.AddWithValue("@id", projectId);
                    drop.ExecuteNonQuery();
                }
                return updated;
            }
        }

        /// <summary>
        /// Whether a write to a GitHub watch field starts EVERY repository from a fresh baseline (task
        /// 92eeeb47): watching turned on from Off. A baseline left from before covers a gap nobody
        /// watched, and everything created in it would become cards. A change to the watch LIST is not
        /// decided here: a repository that leaves it loses only its own state (<see cref="PruneGitHubWatchList"/>). Pure.
        /// </summary>
        internal static bool ShouldResetGitHubWatch(string column, string oldValue, string newValue)
        {
            if (column == "github_watch_mode")
                return MultiTerminal.Models.GitHubWatchSettings.ParseMode(oldValue) == MultiTerminal.Models.GitHubWatchMode.Off
                    && MultiTerminal.Models.GitHubWatchSettings.ParseMode(newValue) != MultiTerminal.Models.GitHubWatchMode.Off;
            return false;
        }

        /// <summary>A project's stored GitHub watch mode or Repository URL, or null.</summary>
        private string ReadProjectText(string projectId, string column)
        {
            // Fixed statements, not an interpolated column: nothing a caller passes reaches the SQL text.
            string sql = column switch
            {
                "github_watch_mode" => "SELECT github_watch_mode FROM projects WHERE id = @id",
                "git_repo_url" => "SELECT git_repo_url FROM projects WHERE id = @id",
                "github_extra_repos" => "SELECT github_extra_repos FROM projects WHERE id = @id",
                _ => throw new ArgumentOutOfRangeException(nameof(column), column, "Not a GitHub watch column."),
            };
            // Re-entrant: both callers already hold _dbLock.
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", projectId);
                var result = command.ExecuteScalar();
                return result == null || result is DBNull ? null : Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        /// <summary>The project's stored watch list: Repository URL plus Also watch (ticket a923589f).</summary>
        internal GitHubWatchList ReadWatchList(string projectId)
        {
            lock (_dbLock)
            {
                return GitHubWatchList.Of(ReadProjectText(projectId, "git_repo_url"), ReadProjectText(projectId, "github_extra_repos"));
            }
        }

        /// <summary>
        /// Drops the watch state of every repository that was on <paramref name="before"/> and is no longer
        /// on the project's stored list (ticket a923589f), so adding it back later is a baseline-only check
        /// and a stale row cannot let it dump its backlog. Repositories still on the list keep their
        /// baselines. Its queued notices go too. Claims (github_watch_seen) are kept, as in <see cref="ResetGitHubWatchState"/>.
        /// </summary>
        internal void PruneGitHubWatchList(string projectId, GitHubWatchList before)
        {
            if (before == null || string.IsNullOrEmpty(projectId)) return;
            lock (_dbLock)
            {
                var after = ReadWatchList(projectId);
                foreach (string repo in GitHubWatchList.Removed(before, after))
                {
                    // State and queued notices go; claims (github_watch_seen) stay.
                    foreach (string table in new[] { "github_watch_state", "github_watch_pending" })
                    {
                        // CA2100: the table name comes from the literal list above.
#pragma warning disable CA2100
                        using var command = new SQLiteCommand($"DELETE FROM {table} WHERE project_id = @p AND repo = @r", _connection);
#pragma warning restore CA2100
                        command.Parameters.AddWithValue("@p", projectId);
                        command.Parameters.AddWithValue("@r", RepoKey(repo));
                        command.ExecuteNonQuery();
                    }
                }
            }
        }

        /// <summary>Remembers that a project was deleted in MT (GitHub #102). A later delete of the same id replaces it.</summary>
        public void RecordDeletedProject(string projectId, string name, string path)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return;
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.RecordDeletedProject", projectId);
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "INSERT OR REPLACE INTO deleted_projects (id, name, path, deleted_at) VALUES (@id, @name, @path, @at)", _connection);
                command.Parameters.AddWithValue("@id", projectId);
                command.Parameters.AddWithValue("@name", (object)name ?? DBNull.Value);
                command.Parameters.AddWithValue("@path", (object)path ?? DBNull.Value);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>When the project with this id was deleted in MT (UTC), or null if it never was.</summary>
        public DateTime? GetDeletedAt(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return null;
            lock (_dbLock)
            {
                using var command = new SQLiteCommand("SELECT deleted_at FROM deleted_projects WHERE id = @id COLLATE NOCASE", _connection);
                command.Parameters.AddWithValue("@id", projectId);
                var value = command.ExecuteScalar();
                // deleted_at is only ever written as DateTime.UtcNow (RecordDeletedProject), so it is UTC.
                return value == null || value == DBNull.Value ? null : DateTime.SpecifyKind(Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
            }
        }

        /// <summary>Forgets a deletion: the project with this id was restored (GitHub #102).</summary>
        public void ForgetDeletedProject(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return;
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.ForgetDeletedProject", projectId);
            lock (_dbLock)
            {
                using var command = new SQLiteCommand("DELETE FROM deleted_projects WHERE id = @id COLLATE NOCASE", _connection);
                command.Parameters.AddWithValue("@id", projectId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Delete a project by ID.
        /// </summary>
        public bool DeleteProject(string projectId)
        {
            // One transaction: the child rows, then the project row (task 9f95ab0c Run 4). The child tables
            // declare ON DELETE CASCADE, but SQLite enforces foreign keys only with PRAGMA foreign_keys=ON,
            // which MultiterminalDb.Open never sets, so the cascade never ran and every delete left orphans.
            // Deleted explicitly rather than enabling foreign keys globally: existing data may already hold
            // dangling references that enforcement would start rejecting elsewhere.
            // GATE BEFORE _dbLock, the SqliteWriteGate lock-ordering rule.
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.DeleteProject", projectId);
            lock (_dbLock)
            {
                using var tx = _connection.BeginTransaction();
                foreach (var table in ProjectChildTables)
                {
#pragma warning disable CA2100 // table names come from the constant ProjectChildTables list; the id is a parameter
                    using var child = new SQLiteCommand($"DELETE FROM {table} WHERE project_id = @id", _connection, tx);
#pragma warning restore CA2100
                    child.Parameters.AddWithValue("@id", projectId);
                    child.ExecuteNonQuery();
                }

                // A deleted project's queued GitHub notices could never be delivered (task e4924065).
                using (var pending = new SQLiteCommand("DELETE FROM github_watch_pending WHERE project_id = @id", _connection, tx))
                {
                    pending.Parameters.AddWithValue("@id", projectId);
                    pending.ExecuteNonQuery();
                }

                using var command = new SQLiteCommand("DELETE FROM projects WHERE id = @id", _connection, tx);
                command.Parameters.AddWithValue("@id", projectId);
                bool deleted = command.ExecuteNonQuery() > 0;
                tx.Commit();
                return deleted;
            }
        }

        /// <summary>
        /// Runs <paramref name="body"/> as one transaction on this class's connection: every write the body
        /// makes through this class's public methods commits together or not at all (ticket e20e2ce0, so a
        /// project settings save cannot leave half its lists written). _dbLock is held throughout and is
        /// re-entrant, so those methods run inside it unchanged; other threads wait for the commit.
        /// The body must not touch another connection owner: that owner's write would wait on this
        /// transaction's file lock while this thread waits on it.
        /// </summary>
        public void RunInTransaction(string operation, string projectId, Action body)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            // GATE BEFORE _dbLock, the SqliteWriteGate lock-ordering rule.
            using var writeGate = SqliteWriteGate.EnterWrite(operation, projectId);
            lock (_dbLock)
            {
                using var tx = _connection.BeginTransaction();
                body();
                tx.Commit();
            }
        }

        /// <summary>Every table whose rows belong to a project (project_id REFERENCES projects(id)).</summary>
        internal static readonly string[] ProjectChildTables =
        {
            "project_agents",
            "project_mcp_servers",
            "project_specialist_agents",
            "project_paths",
            "project_prompts",
            "project_skills",
        };

        /// <summary>
        /// Get task count for a project.
        /// </summary>
        public int GetProjectTaskCount(string projectId)
        {
            lock (_dbLock)
            {
                const string sql = "SELECT COUNT(*) FROM tasks WHERE project_id = @projectId";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);

                var result = command.ExecuteScalar();
                return result != null ? Convert.ToInt32(result) : 0;
            }
        }

        /// <summary>
        /// Delete all projects (for testing/reset).
        /// </summary>
        public void DeleteAllProjects()
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM projects";

                using var command = new SQLiteCommand(sql, _connection);
                command.ExecuteNonQuery();
            }
        }

        private MultiTerminal.MCPServer.Models.Project ReadProject(SQLiteDataReader reader)
        {
            return new MultiTerminal.MCPServer.Models.Project
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                Description = reader.IsDBNull(2) ? null : reader.GetString(2),
                Path = reader.IsDBNull(3) ? null : reader.GetString(3),
                CreatedBy = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAt = reader.GetDateTime(5),
                UpdatedAt = reader.GetDateTime(6)
            };
        }

        #endregion

        #region Rich Project Operations (Models.Project — used by ProjectContextService)

        /// <summary>
        /// Get the full rich project record including all new enhanced columns.
        /// Returns MultiTerminal.Models.Project used by ProjectContextService.
        /// </summary>
        public MultiTerminal.Models.Project GetRichProject(string projectId)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, name, description, path, created_by, created_at, updated_at,
                           source_path, deploy_path, build_output_path, build_command, deploy_command,
                           launch_command, project_type, current_version, change_log, is_pinned,
                           icon, icon_color, last_opened_at, git_repo_url, git_default_branch, git_auto_commit,
                           team_lead, default_terminal, source_control_account_id, status, quiet_start,
                           claude_profile, launch_mode,
                           github_watch_mode, github_check_on_start, github_check_interval,
                           claude_model, claude_helper_model, github_extra_repos, claude_extra_args,
                           claude_subagent_model, max_helpers, claude_permission_mode
                    FROM projects
                    WHERE id = @id
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", projectId);
                using var reader = command.ExecuteReader();

                if (reader.Read())
                {
                    return ReadRichProject(reader);
                }

                return null;
            }
        }

        /// <summary>
        /// Get all projects as rich model records ordered by pinned first, then created_at desc.
        /// </summary>
        public List<MultiTerminal.Models.Project> GetAllRichProjects()
        {
            var projects = new List<MultiTerminal.Models.Project>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, name, description, path, created_by, created_at, updated_at,
                           source_path, deploy_path, build_output_path, build_command, deploy_command,
                           launch_command, project_type, current_version, change_log, is_pinned,
                           icon, icon_color, last_opened_at, git_repo_url, git_default_branch, git_auto_commit,
                           team_lead, default_terminal, source_control_account_id, status, quiet_start,
                           claude_profile, launch_mode,
                           github_watch_mode, github_check_on_start, github_check_interval,
                           claude_model, claude_helper_model, github_extra_repos, claude_extra_args,
                           claude_subagent_model, max_helpers, claude_permission_mode
                    FROM projects
                    ORDER BY is_pinned DESC, created_at DESC
                ";

                using var command = new SQLiteCommand(sql, _connection);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    projects.Add(ReadRichProject(reader));
                }
            }

            return projects;
        }

        /// <summary>
        /// Save (upsert) the full rich project record including all new enhanced columns.
        /// Used by ProjectContextService and ProjectJsonMigrationService.
        /// </summary>
        /// <summary>
        /// Guards the canonical <c>projects.path</c> column: when <paramref name="path"/> is a
        /// git-worktree directory (current <c>.../.claude/worktrees/&lt;id&gt;</c> or a legacy
        /// layout), rewrite it to a STABLE path — preferring <paramref name="sourcePath"/>, else the
        /// derived repo root (see <see cref="WorktreeLayout.TryResolveStableProjectPath"/>). A
        /// worktree path is ephemeral — once the worktree is pruned (e.g. on task completion) the
        /// project silently becomes invisible to every path-dependent feature (CodeGraphWatcher's
        /// <c>Directory.Exists</c> eligibility gate, etc.). The canonical path must always be the
        /// durable project root; the active worktree is tracked separately by the broker
        /// (<c>get_active_worktree</c>). A correction is logged (not silent) so the original
        /// injecting caller can be traced. Task 19d0d867.
        /// </summary>
        private static string CanonicalizeProjectPath(string path, string sourcePath, string projectId, string projectName)
        {
            if (WorktreeLayout.TryResolveStableProjectPath(path, sourcePath, out var stable))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ProjectDatabase] Canonicalized worktree path for project '{projectName}' ({projectId}): '{path}' -> '{stable}'");
                return stable;
            }

            // A worktree path we couldn't resolve to a stable target — surface it rather than
            // persisting a vanishing path silently.
            if (WorktreeLayout.LooksLikeWorktreePath(path))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ProjectDatabase] WARNING: project '{projectName}' ({projectId}) path is a worktree path with no resolvable stable root; persisting as-is: '{path}'");
            }
            return path;
        }

        public void SaveRichProject(MultiTerminal.Models.Project project)
        {
            // COALESCE preserves existing non-null values when the incoming project has nulls.
            // This prevents code paths that load from project.json (which lacks SQLite-only
            // fields like team_lead, icon, project_type, etc.) from wiping those values.
            // source_control_account_id is ALSO COALESCE-ed: several callers re-save via the
            // SaveProject -> SaveRichProject wrapper from a project.json that doesn't carry the
            // binding (ChangelogService task-done, VersioningService bump), so a null here must
            // NOT erase the SQLite binding. The deliberate "(None)"/clear is applied out-of-band by
            // UpdateProjectField (ProjectSettingsService, ticket e20e2ce0; SetSourceControlAccount
            // does the same but lost its last caller with EditProjectDialog), never via this UPSERT.
            // claude_profile is stricter still: it is written on INSERT only and the ON CONFLICT
            // branch leaves it alone. project.json DOES carry the profile name, so a COALESCE would
            // let a stale file value replace a profile changed since (the re-savers above), and a
            // terminal would then launch under the wrong account with nothing said. An existing
            // row's profile changes only through SetClaudeProfile / UpdateProjectField.
            lock (_dbLock)
            {
                const string sql = @"
                    INSERT INTO projects (id, name, description, path, created_by, created_at, updated_at,
                           source_path, deploy_path, build_output_path, build_command, deploy_command,
                           launch_command, project_type, current_version, change_log, is_pinned,
                           icon, icon_color, last_opened_at, git_repo_url, git_default_branch, git_auto_commit,
                           team_lead, default_terminal, source_control_account_id, status, quiet_start,
                           claude_profile)
                    VALUES (@id, @name, @description, @path, @createdBy, @createdAt, @updatedAt,
                           @sourcePath, @deployPath, @buildOutputPath, @buildCommand, @deployCommand,
                           @launchCommand, @projectType, @currentVersion, @changeLog, @isPinned,
                           @icon, @iconColor, @lastOpenedAt, @gitRepoUrl, @gitDefaultBranch, @gitAutoCommit,
                           @teamLead, @defaultTerminal, @sourceControlAccountId, @status, @quietStart,
                           @claudeProfile)
                    ON CONFLICT(id) DO UPDATE SET
                        name = COALESCE(@name, projects.name),
                        description = COALESCE(@description, projects.description),
                        path = COALESCE(@path, projects.path),
                        updated_at = @updatedAt,
                        source_path = COALESCE(@sourcePath, projects.source_path),
                        deploy_path = COALESCE(@deployPath, projects.deploy_path),
                        build_output_path = COALESCE(@buildOutputPath, projects.build_output_path),
                        build_command = COALESCE(@buildCommand, projects.build_command),
                        deploy_command = COALESCE(@deployCommand, projects.deploy_command),
                        launch_command = COALESCE(@launchCommand, projects.launch_command),
                        project_type = COALESCE(@projectType, projects.project_type),
                        current_version = COALESCE(@currentVersion, projects.current_version),
                        change_log = COALESCE(@changeLog, projects.change_log),
                        is_pinned = @isPinned,
                        icon = COALESCE(@icon, projects.icon),
                        icon_color = COALESCE(@iconColor, projects.icon_color),
                        last_opened_at = COALESCE(@lastOpenedAt, projects.last_opened_at),
                        git_repo_url = COALESCE(@gitRepoUrl, projects.git_repo_url),
                        git_default_branch = COALESCE(@gitDefaultBranch, projects.git_default_branch),
                        git_auto_commit = @gitAutoCommit,
                        team_lead = COALESCE(@teamLead, projects.team_lead),
                        default_terminal = COALESCE(@defaultTerminal, projects.default_terminal),
                        source_control_account_id = COALESCE(@sourceControlAccountId, projects.source_control_account_id),
                        status = COALESCE(@status, projects.status),
                        quiet_start = COALESCE(@quietStart, projects.quiet_start)
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", project.Id);
                command.Parameters.AddWithValue("@name", project.Name);
                command.Parameters.AddWithValue("@description", (object)project.Description ?? DBNull.Value);
                command.Parameters.AddWithValue("@path",
                    (object)CanonicalizeProjectPath(project.Path, project.SourcePath, project.Id, project.Name) ?? DBNull.Value);
                command.Parameters.AddWithValue("@createdBy", (object)project.CreatedBy ?? DBNull.Value);
                command.Parameters.AddWithValue("@createdAt", project.CreatedAt == default ? DateTime.UtcNow : project.CreatedAt);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@sourcePath", (object)project.SourcePath ?? DBNull.Value);
                command.Parameters.AddWithValue("@deployPath", (object)project.DeployPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@buildOutputPath", (object)project.BuildOutputPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@buildCommand", (object)project.BuildCommand ?? DBNull.Value);
                command.Parameters.AddWithValue("@deployCommand", (object)project.DeployCommand ?? DBNull.Value);
                command.Parameters.AddWithValue("@launchCommand", (object)project.LaunchCommand ?? DBNull.Value);
                command.Parameters.AddWithValue("@projectType", (object)project.ProjectType ?? DBNull.Value);
                command.Parameters.AddWithValue("@currentVersion", (object)project.CurrentVersion ?? DBNull.Value);
                command.Parameters.AddWithValue("@changeLog", (object)project.ChangeLog ?? DBNull.Value);
                command.Parameters.AddWithValue("@isPinned", project.IsPinned ? 1 : 0);
                command.Parameters.AddWithValue("@icon", (object)project.Icon ?? DBNull.Value);
                command.Parameters.AddWithValue("@iconColor", (object)project.IconColor ?? DBNull.Value);
                command.Parameters.AddWithValue("@lastOpenedAt", project.LastOpenedAt == default ? (object)DBNull.Value : project.LastOpenedAt);
                command.Parameters.AddWithValue("@gitRepoUrl", (object)project.GitRepoUrl ?? DBNull.Value);
                command.Parameters.AddWithValue("@gitDefaultBranch", (object)project.GitDefaultBranch ?? DBNull.Value);
                command.Parameters.AddWithValue("@gitAutoCommit", project.GitAutoCommit ? 1 : 0);
                command.Parameters.AddWithValue("@teamLead", (object)project.TeamLead ?? DBNull.Value);
                // Normalize on write so an unrecognized string can never persist — callers
                // always see a canonical value on read.
                command.Parameters.AddWithValue("@defaultTerminal",
                    (object)MultiTerminal.Models.TerminalKindHelper.Normalize(project.DefaultTerminal) ?? DBNull.Value);
                command.Parameters.AddWithValue("@sourceControlAccountId", (object)project.SourceControlAccountId ?? DBNull.Value);
                // NULL when the caller didn't set a status (e.g. a project.json re-save) so the
                // COALESCE preserves an existing Parked/Archived — mirrors team_lead. When set,
                // normalize to the lowercased canonical form so an unrecognized string can never
                // persist; readers re-normalize to the capitalized display form.
                command.Parameters.AddWithValue("@status",
                    string.IsNullOrWhiteSpace(project.Status)
                        ? (object)DBNull.Value
                        : MultiTerminal.Models.Project.NormalizeStatus(project.Status).ToLowerInvariant());
                // NULL when unset so the COALESCE keeps the stored value (see Project.QuietStart).
                command.Parameters.AddWithValue("@quietStart",
                    project.QuietStart.HasValue ? (object)(project.QuietStart.Value ? 1 : 0) : DBNull.Value);
                // Used by the INSERT only; the ON CONFLICT branch never mentions claude_profile.
                command.Parameters.AddWithValue("@claudeProfile",
                    (object)NormalizeClaudeProfileName(project.ClaudeProfile) ?? DBNull.Value);

                // A null URL keeps the stored one (COALESCE), so only a non-null one can repoint the
                // watch; the same reset rule as UpdateProjectField (task 92eeeb47, pipeline Run 2).
                var listBefore = project.GitRepoUrl != null ? ReadWatchList(project.Id) : null;

                command.ExecuteNonQuery();

                if (listBefore != null)
                    PruneGitHubWatchList(project.Id, listBefore);
            }
        }

        /// <summary>
        /// Updates ONLY <c>last_opened_at</c> for a project (93ad8184). Deliberately NOT the
        /// SaveRichProject UPSERT: the recency stamp is written best-effort from a background
        /// thread, and a deferred full-row snapshot could resurrect a deleted project (the
        /// UPSERT inserts) or revert a concurrent edit (the snapshot's non-null fields win the
        /// per-column COALESCE). A plain single-column UPDATE can do neither — it touches no
        /// other field and affects zero rows if the project was deleted in the interim.
        /// Monotonic: an out-of-order deferred stamp (two fire-and-forget opens completing in
        /// reverse) can never move the timestamp backwards.
        /// </summary>
        public void UpdateLastOpened(string projectId, DateTime lastOpenedAt)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return;
            lock (_dbLock)
            {
                const string sql = @"UPDATE projects SET last_opened_at = @lastOpenedAt
                                     WHERE id = @id AND (last_opened_at IS NULL OR last_opened_at < @lastOpenedAt)";
                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@lastOpenedAt", lastOpenedAt);
                command.Parameters.AddWithValue("@id", projectId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Sets (or clears) a project's source control account binding directly, out-of-band
        /// from the COALESCE-ing SaveRichProject UPSERT. A null/empty accountId CLEARS the
        /// binding ("(None)"). This is the only SaveRichProject-independent path that can erase
        /// the binding, so a stale project.json re-save can never wipe it accidentally.
        /// </summary>
        /// <returns>True if a row was updated, false if the project was not found.</returns>
        public bool SetSourceControlAccount(string projectId, string accountId)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return false;

            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE projects SET source_control_account_id = @accountId, updated_at = @updatedAt WHERE id = @id",
                    _connection);
                command.Parameters.AddWithValue("@accountId",
                    string.IsNullOrEmpty(accountId) ? (object)DBNull.Value : accountId);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@id", projectId);

                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Sets a project's quiet-start flag (GitHub #34, task e0fa9d90) out-of-band from the
        /// COALESCE-ing SaveRichProject UPSERT, for the same reason as
        /// <see cref="SetSourceControlAccount"/>: an explicit "off" must be writable, and a
        /// project.json re-save must not be able to reset it.
        /// </summary>
        /// <returns>True if a row was updated, false if the project was not found.</returns>
        public bool SetQuietStart(string projectId, bool quietStart)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return false;

            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE projects SET quiet_start = @quietStart, updated_at = @updatedAt WHERE id = @id",
                    _connection);
                command.Parameters.AddWithValue("@quietStart", quietStart ? 1 : 0);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@id", projectId);

                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Sets a project's Max helpers at once (ticket 6294c8d9) out-of-band from the SaveRichProject
        /// UPSERT, like <see cref="SetQuietStart"/>. Null stores NULL: the project follows the global setting.
        /// A value outside 1..32 is refused and nothing is written (the caller passes validated values; a bad
        /// one must not silently clear an override).
        /// </summary>
        /// <returns>True if a row was updated; false if the value is out of range or the project was not found.</returns>
        public bool SetMaxHelpers(string projectId, int? maxHelpers)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return false;
            if (maxHelpers.HasValue && !MaxHelpersSetting.IsValid(maxHelpers.Value))
            {
                System.Diagnostics.Debug.WriteLine($"[ProjectDatabase] SetMaxHelpers rejected value: {maxHelpers.Value}");
                return false;
            }

            object value = maxHelpers.HasValue ? maxHelpers.Value : DBNull.Value;
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE projects SET max_helpers = @maxHelpers, updated_at = @updatedAt WHERE id = @id",
                    _connection);
                command.Parameters.AddWithValue("@maxHelpers", value);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@id", projectId);

                return command.ExecuteNonQuery() > 0;
            }
        }

        // projects.max_helpers as the model holds it: a stored value outside 1..32 (or not a number) reads
        // as null, i.e. the global setting, so a bad row can never raise or zero the limit. Read through text,
        // not GetInt32: SQLite's column affinity does not stop a TEXT value being stored in an INTEGER column
        // (an older build, a hand edit), and GetInt32 on such a row would throw and fail the whole project read.
        private static int? ReadMaxHelpers(SQLiteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return null;
            return MaxHelpersSetting.Parse(Convert.ToString(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Sets a project's Claude Code config profile by NAME (ticket c8ee0eec, GitHub #21), or clears
        /// it: null, blank or "Default" stores NULL, which reads as the implicit Default profile. This
        /// and <see cref="UpdateProjectField"/> are the only writers for an existing row; the
        /// SaveRichProject UPSERT deliberately leaves the column alone on update.
        /// </summary>
        /// <returns>True if a row was updated, false if the project was not found.</returns>
        public bool SetClaudeProfile(string projectId, string profileName)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return false;

            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE projects SET claude_profile = @claudeProfile, updated_at = @updatedAt WHERE id = @id",
                    _connection);
                command.Parameters.AddWithValue("@claudeProfile",
                    (object)NormalizeClaudeProfileName(profileName) ?? DBNull.Value);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@id", projectId);

                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// The stored form of a profile name. A forwarder: the rule itself is
        /// <see cref="MultiTerminal.Models.ClaudeProfile.NormalizeName"/>.
        /// </summary>
        internal static string NormalizeClaudeProfileName(string profileName) =>
            MultiTerminal.Models.ClaudeProfile.NormalizeName(profileName);

        /// <summary>One project's watch state for one repo (task 92eeeb47).</summary>
        public sealed class GitHubWatchStateRow
        {
            /// <summary>Newest number accounted for; null = never checked for this project.</summary>
            public int? Baseline { get; set; }

            /// <summary>Last attempt, successful or not.</summary>
            public DateTime? LastCheckedUtc { get; set; }

            /// <summary>Last check that worked; the interval is counted from this (pipeline Run 1).</summary>
            public DateTime? LastSuccessUtc { get; set; }

            /// <summary>The last attempt's error; null when it worked.</summary>
            public string LastError { get; set; }

            /// <summary>Open issues (not PRs) at the last count; null = not known (task e4924065).</summary>
            public int? OpenIssues { get; set; }

            /// <summary>Open pull requests at the last count; null = not known.</summary>
            public int? OpenPullRequests { get; set; }
        }

        /// <summary>One new issue/PR waiting to be told to the project's agent (task e4924065).</summary>
        public sealed class GitHubPendingNotice
        {
            public long Id { get; set; }
            public string Repo { get; set; }
            public int Number { get; set; }
            public bool IsPullRequest { get; set; }

            /// <summary>The To Do ticket made for it (Board mode), or null (Notify mode).</summary>
            public string TaskId { get; set; }

            /// <summary>An https://github.com/ link, or null.</summary>
            public string Url { get; set; }
        }

        /// <summary>
        /// The GitHub watch state for a project's repo (task 92eeeb47). It survives a restart, so a
        /// daily check is not reset by one.
        /// </summary>
        public GitHubWatchStateRow GetGitHubWatchState(string projectId, string repo)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "SELECT baseline_number, last_checked_at, last_success_at, last_error, open_issues, open_prs FROM github_watch_state WHERE project_id = @p AND repo = @r",
                    _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                using var reader = command.ExecuteReader();
                var row = new GitHubWatchStateRow();
                if (!reader.Read()) return row;
                row.Baseline = reader.IsDBNull(0) ? (int?)null : reader.GetInt32(0);
                // ToUniversalTime, not SpecifyKind: System.Data.SQLite hands the stored UTC value back
                // as LOCAL wall time (TaskDatabase reads its DATETIMEs the same way; pipeline Run 1).
                row.LastCheckedUtc = reader.IsDBNull(1) ? (DateTime?)null : reader.GetDateTime(1).ToUniversalTime();
                row.LastSuccessUtc = reader.IsDBNull(2) ? (DateTime?)null : reader.GetDateTime(2).ToUniversalTime();
                row.LastError = reader.IsDBNull(3) ? null : reader.GetString(3);
                row.OpenIssues = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4);
                row.OpenPullRequests = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5);
                return row;
            }
        }

        /// <summary>
        /// Stores a repo's open issue and PR counts (task e4924065) on the state row a check has just
        /// recorded. No row (the check never recorded one) changes nothing.
        /// </summary>
        public void RecordGitHubOpenCounts(string projectId, string repo, int openIssues, int openPullRequests)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE github_watch_state SET open_issues = @i, open_prs = @pr, counts_at = @at WHERE project_id = @p AND repo = @r",
                    _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                command.Parameters.AddWithValue("@i", openIssues);
                command.Parameters.AddWithValue("@pr", openPullRequests);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Queues new issues/PRs to be told to the project's agent (task e4924065). An item already
        /// queued is not queued twice, and nothing is queued while the project's watch is off: a check
        /// that started before the Owner turned it off must not refill the queue the Off just emptied
        /// (pipeline Run 2). The test is in the INSERT itself, so it cannot race the Off write. It reads
        /// the stored mode the way GitHubWatchSettings.ParseMode does (trimmed, any case, anything but
        /// notify or board is off), because a REST or MCP write stores the value as given (Run 3).
        /// </summary>
        public void AddGitHubPendingNotices(string projectId, string repo, IEnumerable<GitHubPendingNotice> notices)
        {
            if (notices == null) return;
            // GATE BEFORE _dbLock, the SqliteWriteGate lock-ordering rule.
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.AddGitHubPendingNotices", projectId);
            lock (_dbLock)
            {
                using var tx = _connection.BeginTransaction();
                foreach (var n in notices)
                {
                    using var command = new SQLiteCommand(@"
                        INSERT OR IGNORE INTO github_watch_pending (project_id, repo, repo_display, number, is_pr, task_id, url, created_at)
                        SELECT @p, @r, @d, @n, @pr, @t, @u, @at
                        WHERE EXISTS (SELECT 1 FROM projects WHERE id = @p AND lower(trim(github_watch_mode)) IN ('notify', 'board'))", _connection, tx);
                    command.Parameters.AddWithValue("@p", projectId);
                    command.Parameters.AddWithValue("@r", RepoKey(repo));
                    command.Parameters.AddWithValue("@d", (object)repo ?? DBNull.Value);   // typed case, for the notice text
                    command.Parameters.AddWithValue("@n", n.Number);
                    command.Parameters.AddWithValue("@pr", n.IsPullRequest ? 1 : 0);
                    command.Parameters.AddWithValue("@t", (object)n.TaskId ?? DBNull.Value);
                    command.Parameters.AddWithValue("@u", (object)n.Url ?? DBNull.Value);
                    command.Parameters.AddWithValue("@at", DateTime.UtcNow);
                    command.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        /// <summary>The project's queued notices, oldest first.</summary>
        public List<GitHubPendingNotice> GetGitHubPendingNotices(string projectId)
        {
            var list = new List<GitHubPendingNotice>();
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "SELECT id, COALESCE(repo_display, repo), number, is_pr, task_id, url FROM github_watch_pending WHERE project_id = @p ORDER BY repo, number",
                    _connection);
                command.Parameters.AddWithValue("@p", projectId);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new GitHubPendingNotice
                    {
                        Id = reader.GetInt64(0),
                        Repo = reader.GetString(1),
                        Number = reader.GetInt32(2),
                        IsPullRequest = reader.GetInt32(3) != 0,
                        TaskId = reader.IsDBNull(4) ? null : reader.GetString(4),
                        Url = reader.IsDBNull(5) ? null : reader.GetString(5),
                    });
                }
            }
            return list;
        }

        /// <summary>The projects that have queued notices.</summary>
        public List<string> GetProjectsWithGitHubPendingNotices()
        {
            var list = new List<string>();
            lock (_dbLock)
            {
                using var command = new SQLiteCommand("SELECT DISTINCT project_id FROM github_watch_pending", _connection);
                using var reader = command.ExecuteReader();
                while (reader.Read()) list.Add(reader.GetString(0));
            }
            return list;
        }

        /// <summary>Removes notices that were delivered, by id, so ones queued meanwhile stay.</summary>
        public void DeleteGitHubPendingNotices(IEnumerable<long> ids)
        {
            if (ids == null) return;
            // GATE BEFORE _dbLock, the SqliteWriteGate lock-ordering rule.
            using var writeGate = SqliteWriteGate.EnterWrite("ProjectDatabase.DeleteGitHubPendingNotices", null);
            lock (_dbLock)
            {
                using var tx = _connection.BeginTransaction();
                foreach (long id in ids)
                {
                    using var command = new SQLiteCommand("DELETE FROM github_watch_pending WHERE id = @id", _connection, tx);
                    command.Parameters.AddWithValue("@id", id);
                    command.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        /// <summary>
        /// Forgets a project's watch baselines (task 92eeeb47, pipeline Run 1), so the next check is a
        /// baseline-only check again. Called when watching is turned back on or the repository URL
        /// changes: a baseline left from before covers a gap nobody watched, and would turn everything
        /// created in it into cards. Claims are kept, so an item already reported is never re-reported.
        /// </summary>
        public void ResetGitHubWatchState(string projectId)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand("DELETE FROM github_watch_state WHERE project_id = @p", _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Releases a claim whose card could not be made, so the next check offers the item again
        /// (pipeline Run 1). Only an unlinked claim is released.
        /// </summary>
        public void ReleaseGitHubItemClaim(string projectId, string repo, int number)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "DELETE FROM github_watch_seen WHERE project_id = @p AND repo = @r AND number = @n AND task_id IS NULL", _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                command.Parameters.AddWithValue("@n", number);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Records a check. <paramref name="baseline"/> is the newest number now accounted for, or
        /// null when this check learned nothing (it failed): a null never creates or replaces one, so
        /// a failed FIRST check leaves the repo un-baselined and the next good check is still a
        /// baseline-only check (pipeline Run 1). A baseline only ever rises. The outcome (null error =
        /// it worked) is kept for the form; <c>last_success_at</c> moves only on success, or when
        /// <paramref name="fetched"/> says GitHub answered and only a card failed: the interval then
        /// keeps its pace and the card is tried at the next check, instead of every retry delay
        /// (pipeline Run 2).
        /// </summary>
        public void RecordGitHubWatchCheck(string projectId, string repo, int? baseline, string error, bool fetched = false)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(@"
                    INSERT INTO github_watch_state (project_id, repo, baseline_number, last_checked_at, last_success_at, last_error)
                    VALUES (@p, @r, @b, @at, CASE WHEN @err IS NULL OR @fetched = 1 THEN @at END, @err)
                    ON CONFLICT(project_id, repo) DO UPDATE SET
                        baseline_number = CASE
                            WHEN excluded.baseline_number IS NULL THEN github_watch_state.baseline_number
                            WHEN github_watch_state.baseline_number IS NULL THEN excluded.baseline_number
                            ELSE MAX(github_watch_state.baseline_number, excluded.baseline_number) END,
                        last_checked_at = excluded.last_checked_at,
                        last_success_at = COALESCE(excluded.last_success_at, github_watch_state.last_success_at),
                        last_error = excluded.last_error", _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                command.Parameters.AddWithValue("@b", baseline.HasValue ? (object)baseline.Value : DBNull.Value);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow);
                command.Parameters.AddWithValue("@err", (object)error ?? DBNull.Value);
                command.Parameters.AddWithValue("@fetched", fetched ? 1 : 0);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Claims an issue/PR for reporting: true the first time, false if it was claimed before. The
        /// one place that decides "new", so overlapping checks cannot both report one item.
        /// </summary>
        public bool TryClaimGitHubItem(string projectId, string repo, int number, bool isPullRequest)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(@"
                    INSERT OR IGNORE INTO github_watch_seen (project_id, repo, number, is_pr, seen_at)
                    VALUES (@p, @r, @n, @pr, @at)", _connection);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                command.Parameters.AddWithValue("@n", number);
                command.Parameters.AddWithValue("@pr", isPullRequest ? 1 : 0);
                command.Parameters.AddWithValue("@at", DateTime.UtcNow);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>Links a claimed issue/PR to the board card made for it.</summary>
        public void SetGitHubItemTask(string projectId, string repo, int number, string taskId)
        {
            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE github_watch_seen SET task_id = @t WHERE project_id = @p AND repo = @r AND number = @n", _connection);
                command.Parameters.AddWithValue("@t", taskId);
                command.Parameters.AddWithValue("@p", projectId);
                command.Parameters.AddWithValue("@r", RepoKey(repo));
                command.Parameters.AddWithValue("@n", number);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// The folders the project lived in before a Move Project, oldest first (ticket 6f879683,
        /// <c>previous_paths</c>). Empty when it never moved or the project is unknown.
        /// </summary>
        public IReadOnlyList<string> GetPreviousPaths(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return Array.Empty<string>();
            lock (_dbLock)
            {
                return ProjectRelocationStore.GetPreviousPaths(_connection, projectId);
            }
        }

        /// <summary>
        /// Sets a project's launch mode (task ec2ed636): ask / new / continue. The only writer of
        /// <c>launch_mode</c>; the SaveRichProject UPSERT does not name the column, so a
        /// project.json re-save can never reset it.
        /// <para>Ask is written as the string "ask", not NULL. Both read as Ask today, but an
        /// explicit "ask" records that the user CHOSE it, so a future change of the default for
        /// unset (NULL) projects cannot silently override that choice.</para>
        /// </summary>
        /// <returns>True if a row was updated, false if the project was not found.</returns>
        public bool SetLaunchMode(string projectId, MultiTerminal.Models.ProjectLaunchMode mode)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return false;

            lock (_dbLock)
            {
                using var command = new SQLiteCommand(
                    "UPDATE projects SET launch_mode = @launchMode, updated_at = @updatedAt WHERE id = @id",
                    _connection);
                command.Parameters.AddWithValue("@launchMode", MultiTerminal.Models.Project.LaunchModeToStorage(mode));
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow);
                command.Parameters.AddWithValue("@id", projectId);

                return command.ExecuteNonQuery() > 0;
            }
        }

        private MultiTerminal.Models.Project ReadRichProject(SQLiteDataReader reader)
        {
            return new MultiTerminal.Models.Project
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                Description = reader.IsDBNull(2) ? null : reader.GetString(2),
                Path = reader.IsDBNull(3) ? null : reader.GetString(3),
                CreatedBy = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAt = reader.GetDateTime(5),
                UpdatedAt = reader.GetDateTime(6),
                SourcePath = reader.IsDBNull(7) ? null : reader.GetString(7),
                DeployPath = reader.IsDBNull(8) ? null : reader.GetString(8),
                BuildOutputPath = reader.IsDBNull(9) ? null : reader.GetString(9),
                BuildCommand = reader.IsDBNull(10) ? null : reader.GetString(10),
                DeployCommand = reader.IsDBNull(11) ? null : reader.GetString(11),
                LaunchCommand = reader.IsDBNull(12) ? null : reader.GetString(12),
                ProjectType = reader.IsDBNull(13) ? null : reader.GetString(13),
                CurrentVersion = reader.IsDBNull(14) ? "0.1.0" : reader.GetString(14),
                ChangeLog = reader.IsDBNull(15) ? null : reader.GetString(15),
                IsPinned = !reader.IsDBNull(16) && reader.GetInt32(16) == 1,
                Icon = reader.IsDBNull(17) ? null : reader.GetString(17),
                IconColor = reader.IsDBNull(18) ? null : reader.GetString(18),
                LastOpenedAt = reader.IsDBNull(19) ? default : reader.GetDateTime(19),
                GitRepoUrl = reader.IsDBNull(20) ? null : reader.GetString(20),
                GitDefaultBranch = reader.IsDBNull(21) ? null : reader.GetString(21),
                GitAutoCommit = !reader.IsDBNull(22) && reader.GetInt32(22) == 1,
                TeamLead = reader.IsDBNull(23) ? null : reader.GetString(23),
                DefaultTerminal = MultiTerminal.Models.TerminalKindHelper.Normalize(
                    reader.IsDBNull(24) ? null : reader.GetString(24)),
                SourceControlAccountId = reader.IsDBNull(25) ? null : reader.GetString(25),
                Status = MultiTerminal.Models.Project.NormalizeStatus(
                    reader.IsDBNull(26) ? null : reader.GetString(26)),
                QuietStart = reader.IsDBNull(27) ? (bool?)null : reader.GetInt32(27) == 1,
                ClaudeProfile = reader.IsDBNull(28) ? null : reader.GetString(28),
                LaunchMode = MultiTerminal.Models.Project.ParseLaunchMode(
                    reader.IsDBNull(29) ? null : reader.GetString(29)),
                GitHubWatchMode = MultiTerminal.Models.GitHubWatchSettings.ParseMode(
                    reader.IsDBNull(30) ? null : reader.GetString(30)),
                GitHubCheckOnStart = !reader.IsDBNull(31) && reader.GetInt32(31) == 1,
                GitHubCheckInterval = MultiTerminal.Models.GitHubWatchSettings.ParseInterval(
                    reader.IsDBNull(32) ? null : reader.GetString(32)),
                ClaudeModel = reader.IsDBNull(33) ? null : reader.GetString(33),
                ClaudeHelperModel = reader.IsDBNull(34) ? null : reader.GetString(34),
                GitHubExtraRepos = reader.IsDBNull(35) ? null : reader.GetString(35),
                ClaudeExtraArgs = reader.IsDBNull(36) ? null : reader.GetString(36),
                ClaudeSubagentModel = reader.IsDBNull(37) ? null : reader.GetString(37),
                MaxHelpers = ReadMaxHelpers(reader, 38),
                ClaudePermissionMode = reader.IsDBNull(39) ? null : reader.GetString(39)
            };
        }

        /// <summary>
        /// Get all team member profiles that have is_team_lead = 1.
        /// Returns a list of lightweight profile summaries (id, displayName, avatarUrl)
        /// for populating a team lead dropdown.
        /// ProjectDatabase shares the same multiterminal.db file as TaskDatabase, so it can
        /// query team_member_profiles directly.
        /// </summary>
        public List<(string Id, string DisplayName, string AvatarUrl)> GetTeamLeadProfiles()
        {
            var result = new List<(string Id, string DisplayName, string AvatarUrl)>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, display_name, avatar_url
                    FROM team_member_profiles
                    WHERE is_team_lead = 1
                    ORDER BY COALESCE(display_name, id) ASC
                ";

                using var command = new SQLiteCommand(sql, _connection);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    string id = reader.GetString(0);
                    string displayName = reader.IsDBNull(1) ? id : reader.GetString(1);
                    string avatarUrl = reader.IsDBNull(2) ? null : reader.GetString(2);
                    result.Add((id, displayName, avatarUrl));
                }
            }

            return result;
        }

        /// <summary>
        /// Get all team member profiles as lightweight summaries for picker UIs.
        /// Returns (id, displayName, role, preferredModel) for each profile.
        /// </summary>
        public List<(string Id, string DisplayName, string Role, string PreferredModel)> GetAllProfileSummaries()
        {
            var result = new List<(string Id, string DisplayName, string Role, string PreferredModel)>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, display_name, role, preferred_model
                    FROM team_member_profiles
                    ORDER BY COALESCE(display_name, id) ASC
                ";

                using var command = new SQLiteCommand(sql, _connection);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    string id = reader.GetString(0);
                    string displayName = reader.IsDBNull(1) ? id : reader.GetString(1);
                    string role = reader.IsDBNull(2) ? null : reader.GetString(2);
                    string preferredModel = reader.IsDBNull(3) ? null : reader.GetString(3);
                    result.Add((id, displayName, role, preferredModel));
                }
            }

            return result;
        }

        #endregion

        #region Project Agents

        /// <summary>
        /// Get all agents for a project.
        /// </summary>
        public List<MultiTerminal.Models.ProjectAgent> GetProjectAgents(string projectId)
        {
            var agents = new List<MultiTerminal.Models.ProjectAgent>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, agent_name, role, preferred_model, extra_args
                    FROM project_agents
                    WHERE project_id = @projectId
                    ORDER BY agent_name
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    agents.Add(new MultiTerminal.Models.ProjectAgent
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        AgentName = reader.GetString(2),
                        Role = reader.IsDBNull(3) ? null : reader.GetString(3),
                        PreferredModel = reader.IsDBNull(4) ? null : reader.GetString(4),
                        ExtraArgs = reader.IsDBNull(5) ? null : reader.GetString(5)
                    });
                }
            }

            return agents;
        }

        /// <summary>
        /// Save (upsert) a project agent. Updates role and preferred_model if already present.
        /// <paramref name="writeExtraArgs"/> false (the REST endpoint agents reach) leaves an existing row's
        /// <c>extra_args</c> as it is and gives a new row none: only the Owner's settings form sets them
        /// (ticket 5380b6fb).
        /// </summary>
        public void SaveProjectAgent(MultiTerminal.Models.ProjectAgent agent, bool writeExtraArgs = true)
        {
            lock (_dbLock)
            {
                string sql = writeExtraArgs
                    ? @"
                    INSERT INTO project_agents (project_id, agent_name, role, preferred_model, extra_args)
                    VALUES (@projectId, @agentName, @role, @preferredModel, @extraArgs)
                    ON CONFLICT(project_id, agent_name) DO UPDATE SET
                        role = @role,
                        preferred_model = @preferredModel,
                        extra_args = @extraArgs
                "
                    : @"
                    INSERT INTO project_agents (project_id, agent_name, role, preferred_model)
                    VALUES (@projectId, @agentName, @role, @preferredModel)
                    ON CONFLICT(project_id, agent_name) DO UPDATE SET
                        role = @role,
                        preferred_model = @preferredModel
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", agent.ProjectId);
                command.Parameters.AddWithValue("@agentName", agent.AgentName);
                command.Parameters.AddWithValue("@role", (object)agent.Role ?? DBNull.Value);
                command.Parameters.AddWithValue("@preferredModel", (object)agent.PreferredModel ?? DBNull.Value);
                if (writeExtraArgs)
                    command.Parameters.AddWithValue("@extraArgs", string.IsNullOrWhiteSpace(agent.ExtraArgs) ? (object)DBNull.Value : agent.ExtraArgs.Trim());
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Delete an agent from a project.
        /// </summary>
        public bool DeleteProjectAgent(string projectId, string agentName)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_agents WHERE project_id = @projectId AND agent_name = @agentName";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                command.Parameters.AddWithValue("@agentName", agentName);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        #region Project MCP Servers

        /// <summary>
        /// Get all MCP servers for a project.
        /// </summary>
        public List<MultiTerminal.Models.ProjectMcpServer> GetProjectMcpServers(string projectId)
        {
            var servers = new List<MultiTerminal.Models.ProjectMcpServer>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, server_name, is_enabled
                    FROM project_mcp_servers
                    WHERE project_id = @projectId
                    ORDER BY server_name
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    servers.Add(new MultiTerminal.Models.ProjectMcpServer
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        ServerName = reader.GetString(2),
                        IsEnabled = reader.GetInt32(3) == 1
                    });
                }
            }

            return servers;
        }

        /// <summary>
        /// Save (upsert) an MCP server for a project.
        /// </summary>
        public void SaveProjectMcpServer(MultiTerminal.Models.ProjectMcpServer server)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    INSERT INTO project_mcp_servers (project_id, server_name, is_enabled)
                    VALUES (@projectId, @serverName, @isEnabled)
                    ON CONFLICT(project_id, server_name) DO UPDATE SET
                        is_enabled = @isEnabled
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", server.ProjectId);
                command.Parameters.AddWithValue("@serverName", server.ServerName);
                command.Parameters.AddWithValue("@isEnabled", server.IsEnabled ? 1 : 0);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Update only the is_enabled flag on an existing MCP server row by its id.
        /// </summary>
        public bool UpdateMcpServerEnabled(int id, bool isEnabled)
        {
            lock (_dbLock)
            {
                const string sql = "UPDATE project_mcp_servers SET is_enabled = @isEnabled WHERE id = @id";
                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@isEnabled", isEnabled ? 1 : 0);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Delete an MCP server from a project.
        /// </summary>
        public bool DeleteProjectMcpServer(string projectId, string serverName)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_mcp_servers WHERE project_id = @projectId AND server_name = @serverName";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                command.Parameters.AddWithValue("@serverName", serverName);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        #region Project Specialist Agents

        /// <summary>
        /// Get all specialist agents for a project.
        /// </summary>
        public List<MultiTerminal.Models.ProjectSpecialistAgent> GetProjectSpecialistAgents(string projectId)
        {
            var specialists = new List<MultiTerminal.Models.ProjectSpecialistAgent>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, agent_type, is_enabled, custom_prompt
                    FROM project_specialist_agents
                    WHERE project_id = @projectId
                    ORDER BY agent_type
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    specialists.Add(new MultiTerminal.Models.ProjectSpecialistAgent
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        AgentType = reader.GetString(2),
                        IsEnabled = reader.GetInt32(3) == 1,
                        CustomPrompt = reader.IsDBNull(4) ? null : reader.GetString(4)
                    });
                }
            }

            return specialists;
        }

        /// <summary>
        /// Save (upsert) a specialist agent for a project.
        /// </summary>
        public void SaveProjectSpecialistAgent(MultiTerminal.Models.ProjectSpecialistAgent specialist)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    INSERT INTO project_specialist_agents (project_id, agent_type, is_enabled, custom_prompt)
                    VALUES (@projectId, @agentType, @isEnabled, @customPrompt)
                    ON CONFLICT(project_id, agent_type) DO UPDATE SET
                        is_enabled = @isEnabled,
                        custom_prompt = @customPrompt
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", specialist.ProjectId);
                command.Parameters.AddWithValue("@agentType", specialist.AgentType);
                command.Parameters.AddWithValue("@isEnabled", specialist.IsEnabled ? 1 : 0);
                command.Parameters.AddWithValue("@customPrompt", (object)specialist.CustomPrompt ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Update only the is_enabled flag on an existing specialist agent row by its id.
        /// </summary>
        public bool UpdateSpecialistAgentEnabled(int id, bool isEnabled)
        {
            lock (_dbLock)
            {
                const string sql = "UPDATE project_specialist_agents SET is_enabled = @isEnabled WHERE id = @id";
                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@isEnabled", isEnabled ? 1 : 0);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Delete a specialist agent from a project.
        /// </summary>
        public bool DeleteProjectSpecialistAgent(string projectId, string agentType)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_specialist_agents WHERE project_id = @projectId AND agent_type = @agentType";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                command.Parameters.AddWithValue("@agentType", agentType);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        #region Project Paths

        /// <summary>
        /// Get all paths for a project.
        /// </summary>
        public List<MultiTerminal.Models.ProjectPath> GetProjectPaths(string projectId)
        {
            var paths = new List<MultiTerminal.Models.ProjectPath>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, path_type, path_value, description
                    FROM project_paths
                    WHERE project_id = @projectId
                    ORDER BY path_type
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    paths.Add(new MultiTerminal.Models.ProjectPath
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        PathType = reader.GetString(2),
                        PathValue = reader.GetString(3),
                        Description = reader.IsDBNull(4) ? null : reader.GetString(4)
                    });
                }
            }

            return paths;
        }

        /// <summary>
        /// Save a project path (insert or update by id).
        /// </summary>
        public int SaveProjectPath(MultiTerminal.Models.ProjectPath path)
        {
            lock (_dbLock)
            {
                if (path.Id > 0)
                {
                    const string updateSql = @"
                        UPDATE project_paths
                        SET path_type = @pathType, path_value = @pathValue, description = @description
                        WHERE id = @id AND project_id = @projectId
                    ";
                    using var updateCommand = new SQLiteCommand(updateSql, _connection);
                    updateCommand.Parameters.AddWithValue("@id", path.Id);
                    updateCommand.Parameters.AddWithValue("@projectId", path.ProjectId);
                    updateCommand.Parameters.AddWithValue("@pathType", path.PathType);
                    updateCommand.Parameters.AddWithValue("@pathValue", path.PathValue);
                    updateCommand.Parameters.AddWithValue("@description", (object)path.Description ?? DBNull.Value);
                    updateCommand.ExecuteNonQuery();
                    return path.Id;
                }
                else
                {
                    const string insertSql = @"
                        INSERT INTO project_paths (project_id, path_type, path_value, description)
                        VALUES (@projectId, @pathType, @pathValue, @description);
                        SELECT last_insert_rowid();
                    ";
                    using var insertCommand = new SQLiteCommand(insertSql, _connection);
                    insertCommand.Parameters.AddWithValue("@projectId", path.ProjectId);
                    insertCommand.Parameters.AddWithValue("@pathType", path.PathType);
                    insertCommand.Parameters.AddWithValue("@pathValue", path.PathValue);
                    insertCommand.Parameters.AddWithValue("@description", (object)path.Description ?? DBNull.Value);
                    return Convert.ToInt32(insertCommand.ExecuteScalar());
                }
            }
        }

        /// <summary>
        /// Delete a project path by id.
        /// </summary>
        public bool DeleteProjectPath(int pathId)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_paths WHERE id = @id";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", pathId);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        #region Project Prompts

        /// <summary>
        /// Get all prompts for a project, ordered by display_order.
        /// </summary>
        public List<MultiTerminal.Models.ProjectPromptEntry> GetProjectPrompts(string projectId)
        {
            var prompts = new List<MultiTerminal.Models.ProjectPromptEntry>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, prompt_type, prompt_text, display_order
                    FROM project_prompts
                    WHERE project_id = @projectId
                    ORDER BY display_order, id
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    prompts.Add(new MultiTerminal.Models.ProjectPromptEntry
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        PromptType = reader.GetString(2),
                        PromptText = reader.GetString(3),
                        DisplayOrder = reader.IsDBNull(4) ? 0 : reader.GetInt32(4)
                    });
                }
            }

            return prompts;
        }

        /// <summary>
        /// Save a project prompt (insert or update by id).
        /// </summary>
        public int SaveProjectPrompt(MultiTerminal.Models.ProjectPromptEntry prompt)
        {
            lock (_dbLock)
            {
                if (prompt.Id > 0)
                {
                    const string updateSql = @"
                        UPDATE project_prompts
                        SET prompt_type = @promptType, prompt_text = @promptText, display_order = @displayOrder
                        WHERE id = @id AND project_id = @projectId
                    ";
                    using var updateCommand = new SQLiteCommand(updateSql, _connection);
                    updateCommand.Parameters.AddWithValue("@id", prompt.Id);
                    updateCommand.Parameters.AddWithValue("@projectId", prompt.ProjectId);
                    updateCommand.Parameters.AddWithValue("@promptType", prompt.PromptType);
                    updateCommand.Parameters.AddWithValue("@promptText", prompt.PromptText);
                    updateCommand.Parameters.AddWithValue("@displayOrder", prompt.DisplayOrder);
                    updateCommand.ExecuteNonQuery();
                    return prompt.Id;
                }
                else
                {
                    const string insertSql = @"
                        INSERT INTO project_prompts (project_id, prompt_type, prompt_text, display_order)
                        VALUES (@projectId, @promptType, @promptText, @displayOrder);
                        SELECT last_insert_rowid();
                    ";
                    using var insertCommand = new SQLiteCommand(insertSql, _connection);
                    insertCommand.Parameters.AddWithValue("@projectId", prompt.ProjectId);
                    insertCommand.Parameters.AddWithValue("@promptType", prompt.PromptType);
                    insertCommand.Parameters.AddWithValue("@promptText", prompt.PromptText);
                    insertCommand.Parameters.AddWithValue("@displayOrder", prompt.DisplayOrder);
                    return Convert.ToInt32(insertCommand.ExecuteScalar());
                }
            }
        }

        /// <summary>
        /// Delete a project prompt by id.
        /// </summary>
        public bool DeleteProjectPrompt(int promptId)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_prompts WHERE id = @id";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", promptId);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        #region MCP Registry (removed — gateway is source of truth)

        /// <summary>
        /// Migration: drops the mcp_registry table if it still exists from a previous version.
        /// The gateway database (gateway.db) is now the authoritative server catalog.
        /// project_mcp_servers (per-project enablement preferences) is kept intact.
        /// </summary>
        private void MigrateDropMcpRegistry()
        {
            // Drop indexes first (SQLite auto-drops them with the table, but be explicit)
            using (var cmd = new SQLiteCommand("DROP INDEX IF EXISTS idx_mcp_registry_server_name", _connection))
                cmd.ExecuteNonQuery();
            using (var cmd = new SQLiteCommand("DROP INDEX IF EXISTS idx_mcp_registry_tier", _connection))
                cmd.ExecuteNonQuery();
            using (var cmd = new SQLiteCommand("DROP TABLE IF EXISTS mcp_registry", _connection))
                cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Get the set of server_names explicitly enabled in project_mcp_servers for a project.
        /// Used by GatewayIntegrationService.SyncProjectProfile to determine which gateway servers
        /// to include in the project's gateway profile.
        /// </summary>
        public HashSet<string> GetEnabledMcpServerNamesForProject(string projectId)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT server_name FROM project_mcp_servers
                    WHERE project_id = @projectId AND is_enabled = 1
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                    result.Add(reader.GetString(0));
            }

            return result;
        }

        #endregion

        #region Project Skills

        /// <summary>
        /// Get all skills for a project.
        /// </summary>
        public List<MultiTerminal.Models.ProjectSkill> GetProjectSkills(string projectId)
        {
            var skills = new List<MultiTerminal.Models.ProjectSkill>();

            lock (_dbLock)
            {
                const string sql = @"
                    SELECT id, project_id, skill_name, is_enabled
                    FROM project_skills
                    WHERE project_id = @projectId
                    ORDER BY skill_name
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    skills.Add(new MultiTerminal.Models.ProjectSkill
                    {
                        Id = reader.GetInt32(0),
                        ProjectId = reader.GetString(1),
                        SkillName = reader.GetString(2),
                        IsEnabled = reader.GetInt32(3) == 1
                    });
                }
            }

            return skills;
        }

        /// <summary>
        /// Save (upsert) a skill for a project.
        /// </summary>
        public void SaveProjectSkill(MultiTerminal.Models.ProjectSkill skill)
        {
            lock (_dbLock)
            {
                const string sql = @"
                    INSERT INTO project_skills (project_id, skill_name, is_enabled)
                    VALUES (@projectId, @skillName, @isEnabled)
                    ON CONFLICT(project_id, skill_name) DO UPDATE SET
                        is_enabled = @isEnabled
                ";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", skill.ProjectId);
                command.Parameters.AddWithValue("@skillName", skill.SkillName);
                command.Parameters.AddWithValue("@isEnabled", skill.IsEnabled ? 1 : 0);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Update only the is_enabled flag on an existing skill row by its id.
        /// </summary>
        public bool UpdateSkillEnabled(int id, bool isEnabled)
        {
            lock (_dbLock)
            {
                const string sql = "UPDATE project_skills SET is_enabled = @isEnabled WHERE id = @id";
                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@isEnabled", isEnabled ? 1 : 0);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Delete a skill from a project.
        /// </summary>
        public bool DeleteProjectSkill(string projectId, string skillName)
        {
            lock (_dbLock)
            {
                const string sql = "DELETE FROM project_skills WHERE project_id = @projectId AND skill_name = @skillName";

                using var command = new SQLiteCommand(sql, _connection);
                command.Parameters.AddWithValue("@projectId", projectId);
                command.Parameters.AddWithValue("@skillName", skillName);
                return command.ExecuteNonQuery() > 0;
            }
        }

        #endregion

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed) return;
            if (disposing)
            {
                _connection?.Close();
                _connection?.Dispose();
            }
            _isDisposed = true;
        }
    }
}
