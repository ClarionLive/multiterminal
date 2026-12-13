#nullable enable
using System;
using System.Collections.Generic;
using MultiTerminal.Services;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// Which spawned helper pane was given which brief block versions (task 744d5641), so that saving a new
    /// version can tell the helpers still working from an old one. The PM's pain this answers: two rule
    /// changes mid-wave, each messaged to every live helper by hand.
    ///
    /// <para>Keyed by the helper's DocId, not its name: a name can be reused by a later pane, and that pane
    /// was never given the old text. In memory, like <see cref="SpawnedPaneRegistry"/>; MainForm forgets a
    /// pane when it leaves the dock.</para>
    /// </summary>
    public sealed class BriefBlockUsageRegistry
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, Entry> _byHelperDocId = new(StringComparer.Ordinal);

        /// <summary>One helper pane and the block versions its job was expanded from.</summary>
        public sealed record Entry(string HelperDocId, string HelperName, string ProjectId, IReadOnlyList<BriefBlockUse> Blocks);

        /// <summary>One helper that holds an older version of a block than the one just saved.</summary>
        public sealed record StaleUser(string HelperDocId, string HelperName, int VersionHeld);

        /// <summary>Records the blocks a helper's job used. Does nothing when there were none.</summary>
        public void Record(string? helperDocId, string? helperName, string? projectId, IReadOnlyList<BriefBlockUse>? blocks)
        {
            if (string.IsNullOrEmpty(helperDocId) || string.IsNullOrEmpty(helperName) || string.IsNullOrEmpty(projectId)
                || blocks == null || blocks.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                _byHelperDocId[helperDocId] = new Entry(helperDocId, helperName, projectId, blocks);
            }
        }

        /// <summary>
        /// Helpers in <paramref name="projectId"/> whose job used block <paramref name="name"/> at a version
        /// below <paramref name="newVersion"/> through a LATEST reference (<c>{{block:name}}</c>). A pinned use
        /// (<c>{{block:name@N}}</c>) was a deliberate choice of that version and is never stale (pipeline Run 1,
        /// code-reviewer + debugger). A helper holding several latest uses is listed once, with the highest.
        /// </summary>
        public IReadOnlyList<StaleUser> FindStale(string? projectId, string? name, int newVersion)
        {
            var found = new List<StaleUser>();
            if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(name))
                return found;

            lock (_lock)
            {
                foreach (var e in _byHelperDocId.Values)
                {
                    if (!string.Equals(e.ProjectId, projectId, StringComparison.Ordinal))
                        continue;

                    int held = 0;
                    foreach (var b in e.Blocks)
                    {
                        if (!b.Pinned && string.Equals(b.Name, name, StringComparison.Ordinal) && b.Version > held)
                            held = b.Version;
                    }

                    if (held > 0 && held < newVersion)
                        found.Add(new StaleUser(e.HelperDocId, e.HelperName, held));
                }
            }

            return found;
        }

        /// <summary>Marks that a helper now holds <paramref name="version"/> of a block (it was sent the new text).</summary>
        public void MarkUpdated(string? helperDocId, string? name, int version)
        {
            if (string.IsNullOrEmpty(helperDocId) || string.IsNullOrEmpty(name))
                return;

            lock (_lock)
            {
                if (_byHelperDocId.TryGetValue(helperDocId, out var e))
                {
                    var blocks = new List<BriefBlockUse>(e.Blocks) { new BriefBlockUse(name, version) };
                    _byHelperDocId[helperDocId] = e with { Blocks = blocks };
                }
            }
        }

        /// <summary>Drops a helper pane's entry. Returns whether one was removed.</summary>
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
