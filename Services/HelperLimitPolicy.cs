using System;
using System.Collections.Generic;

namespace MultiTerminal.Services
{
    /// <summary>
    /// "Max helpers at once" (ticket 6294c8d9). Pure: which limit applies, how many helpers a spawn
    /// counts against it, and the refusal spawn_helper returns at the limit. MainForm.OnSpawnRequested
    /// calls it inside the same UI-thread call that creates the pane.
    /// </summary>
    public static class HelperLimitPolicy
    {
        /// <summary>The limit when neither the project nor Settings sets one.</summary>
        public const int DefaultLimit = 4;

        /// <summary>The smallest limit a setting may hold.</summary>
        public const int MinLimit = 1;

        /// <summary>The largest limit a setting may hold.</summary>
        public const int MaxLimit = 32;

        /// <summary>
        /// The limit that applies: the project's value when it is in range, else the global value when it
        /// is in range, else <see cref="DefaultLimit"/>. A value out of range is ignored, not clamped, so a
        /// stored 0 or 500 falls through to the next level.
        /// </summary>
        public static int Resolve(int? projectValue, int? globalValue)
        {
            if (IsInRange(projectValue))
                return projectValue.Value;
            if (IsInRange(globalValue))
                return globalValue.Value;
            return DefaultLimit;
        }

        private static bool IsInRange(int? value) => value is >= MinLimit and <= MaxLimit;

        /// <summary>
        /// The refusal text when <paramref name="openCount"/> helpers are open and the limit is
        /// <paramref name="limit"/>, or null when another may be spawned.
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
                + "Wait for one to finish, or close one with close_helper, then spawn again. "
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
    }
}
