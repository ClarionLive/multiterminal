#nullable enable
using System;
using System.Collections.Generic;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// Which open helper pane was spawned into which worktree (task dbb3165a), so <c>get_active_worktree</c>
    /// can answer for a helper that has a worktree but no active task (pipeline Run 1, cross-model adversary:
    /// without this the tool reported "no active worktree" for a helper standing in one).
    ///
    /// <para>Keyed by the helper's DocId, never its name: a name outlives its pane and can be reused by a
    /// later one that was not given this worktree. In memory; MainForm forgets a pane when it leaves the
    /// dock, like <see cref="SpawnedPaneRegistry"/>.</para>
    /// </summary>
    public sealed class HelperWorktreeRegistry
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, Entry> _byHelperDocId = new(StringComparer.Ordinal);

        /// <summary>One helper pane's worktree.</summary>
        public sealed record Entry(string HelperDocId, string WorktreePath, string Branch)
        {
            /// <summary>
            /// The main checkout. HelperWorktreeProvisioner only ever makes
            /// <c>&lt;main checkout&gt;/.claude/worktrees/&lt;name&gt;</c>, so it is three levels up.
            /// </summary>
            public string? RepoRoot =>
                System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(WorktreePath)));
        }

        /// <summary>Records a helper pane's worktree. Does nothing when any value is missing.</summary>
        public void Record(string? helperDocId, string? worktreePath, string? branch)
        {
            if (string.IsNullOrEmpty(helperDocId) || string.IsNullOrEmpty(worktreePath) || string.IsNullOrEmpty(branch))
                return;

            lock (_lock)
            {
                _byHelperDocId[helperDocId] = new Entry(helperDocId, worktreePath, branch);
            }
        }

        /// <summary>The worktree the pane <paramref name="helperDocId"/> was spawned into, or null.</summary>
        public Entry? Get(string? helperDocId)
        {
            if (string.IsNullOrEmpty(helperDocId))
                return null;

            lock (_lock)
            {
                return _byHelperDocId.TryGetValue(helperDocId, out var e) ? e : null;
            }
        }

        /// <summary>Drops a pane's entry. Returns whether one was removed.</summary>
        public bool Forget(string? helperDocId)
        {
            if (string.IsNullOrEmpty(helperDocId))
                return false;

            lock (_lock)
            {
                return _byHelperDocId.Remove(helperDocId);
            }
        }
    }
}
