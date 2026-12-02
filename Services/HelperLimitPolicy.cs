using System;
using System.Collections.Generic;

namespace MultiTerminal.Services
{
    /// <summary>
    /// "Max helpers at once" (ticket 6294c8d9). Pure: how many helpers a spawn counts against the limit,
    /// and the refusal spawn_helper returns at the limit. Which limit applies is
    /// <see cref="MaxHelpersSetting.Effective"/>, the one rule the settings pages use too.
    /// MainForm.OnSpawnRequested calls this inside the same UI-thread call that creates the pane.
    /// </summary>
    public static class HelperLimitPolicy
    {
        /// <summary>
        /// The refusal text when <paramref name="openCount"/> helpers are open and the limit is
        /// <paramref name="limit"/>, or null when another may be spawned. Only spawn_helper asks: helpers
        /// resumed with their PM are not refused, so <paramref name="openCount"/> may already exceed the limit.
        /// With no project the count is per spawner name, which the caller supplies (see
        /// <see cref="CountOpenHelpers"/>), so that case is cooperative.
        /// </summary>
        public static string RefusalOrNull(int openCount, int limit, string projectLabel)
        {
            if (openCount < limit)
                return null;

            string helpers = openCount == 1 ? "1 helper is" : $"{openCount} helpers are";
            string where = string.IsNullOrWhiteSpace(projectLabel)
                ? "with no project"
                : $"for project '{projectLabel}'";
            return $"{helpers} already running {where} (the limit is {limit}). "
                + "An idle helper still counts until its pane is closed. Close one you no longer need with close_helper "
                + "(only for helpers you spawned), or ask the Owner, then spawn again. "
                + "The limit is 'Max helpers at once' in the project's settings or MultiTerminal's Settings. No pane was created.";
        }

        /// <summary>One open pane, as the counting rule sees it.</summary>
        /// <param name="IsHelper">The pane's current launch was a helper launch (it had a spawner).</param>
        /// <param name="IsRunning">The pane's launch is running or still booting (not back on its start screen).</param>
        /// <param name="ProjectId">The project the launch was started for, or null.</param>
        /// <param name="SpawnerName">The spawner name the launch was started with, or null.</param>
        public sealed record OpenPane(bool IsHelper, bool IsRunning, string ProjectId, string SpawnerName);

        /// <summary>
        /// How many open helpers a new spawn for <paramref name="projectId"/> counts against the limit.
        /// With a project: every running helper launched for that project, whoever spawned it. With no
        /// project: running helpers with no project that <paramref name="spawnerName"/> spawned.
        /// Panes that are not helpers, and helper panes whose process has ended, do not count.
        /// <para>Limits of this rule, by design:</para>
        /// <list type="bullet">
        /// <item>The no-project case is per SPAWNER NAME, and that name is whatever the caller typed, so it is
        /// cooperative: an agent spawning under several names gets an allowance for each.</item>
        /// <item>Helpers resumed with their PM (MainForm.ResumeHelpersFor) are counted here but never
        /// checked: a resume reopens every helper the PM had, so it can leave a project over its limit until
        /// helpers finish. Only spawn_helper is refused.</item>
        /// </list>
        /// </summary>
        public static int CountOpenHelpers(IEnumerable<OpenPane> panes, string projectId, string spawnerName)
        {
            ArgumentNullException.ThrowIfNull(panes);

            bool hasProject = !string.IsNullOrWhiteSpace(projectId);
            int count = 0;
            foreach (var pane in panes)
            {
                if (pane == null || !pane.IsHelper || !pane.IsRunning)
                    continue;

                if (hasProject)
                {
                    if (string.Equals(pane.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                else if (string.IsNullOrWhiteSpace(pane.ProjectId)
                    && !string.IsNullOrWhiteSpace(spawnerName)
                    && string.Equals(pane.SpawnerName?.Trim(), spawnerName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>A registered project as the limit-project rule sees it: one of its folders.</summary>
        /// <param name="Id">The project's id.</param>
        /// <param name="Name">The project's name, for the refusal text.</param>
        /// <param name="Path">A folder registered for the project (its path or its source path).</param>
        public sealed record RegisteredProject(string Id, string Name, string Path);

        /// <summary>
        /// Which registered project a helper spawned into <paramref name="workingDir"/> counts against: the
        /// one whose folder is the longest path-segment prefix of it (the folder itself, a subfolder, or a
        /// task worktree under <c>.claude\worktrees</c>). Paths are compared full, with trailing separators
        /// trimmed, ignoring case; <c>C:\a\proj</c> does not own <c>C:\a\project2</c>. Null when no project's
        /// folder contains it, or the folder is unusable. MainForm uses this only when DiscoverProject found
        /// no project.json in the folder itself; it never changes the project the pane is launched with.
        /// </summary>
        public static RegisteredProject FindLimitProject(string workingDir, IEnumerable<RegisteredProject> projects)
        {
            ArgumentNullException.ThrowIfNull(projects);

            string dir = NormalizeFolder(workingDir);
            if (dir == null)
                return null;

            RegisteredProject best = null;
            int bestLength = -1;
            foreach (var project in projects)
            {
                if (project == null || string.IsNullOrWhiteSpace(project.Id))
                    continue;
                string root = NormalizeFolder(project.Path);
                if (root == null || root.Length <= bestLength)
                    continue;

                bool owns = dir.Length == root.Length
                    ? string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)
                    : dir.Length > root.Length
                        && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        && (dir[root.Length] == System.IO.Path.DirectorySeparatorChar || root.EndsWith(System.IO.Path.DirectorySeparatorChar));
                if (owns)
                {
                    best = project;
                    bestLength = root.Length;
                }
            }

            return best;
        }

        // Full path with trailing separators trimmed (a drive root keeps its one separator), or null.
        private static string NormalizeFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                string full = System.IO.Path.GetFullPath(path.Trim());
                string root = System.IO.Path.GetPathRoot(full) ?? string.Empty;
                string trimmed = full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                return trimmed.Length < root.Length ? root : trimmed;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is System.IO.PathTooLongException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }
    }
}
