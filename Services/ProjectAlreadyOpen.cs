using System;
using System.Collections.Generic;
using System.Linq;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Terminal;

namespace MultiTerminal.Services
{
    /// <summary>What <see cref="ProjectAlreadyOpen"/> needs to know about one open pane.</summary>
    /// <param name="DocId">The pane's document id.</param>
    /// <param name="LaunchProjectId">The project the pane's current launch was for; null when it was not a project launch.</param>
    /// <param name="Role">The role that launch was given (<see cref="TerminalRoles.Resolve"/>).</param>
    /// <param name="IsRunning">Whether the pane's process is running.</param>
    /// <param name="OnStartScreen">Whether the pane is showing its start screen.</param>
    /// <param name="Title">The pane's tab text, for the question.</param>
    /// <param name="Kind">The <see cref="PaneLaunchKind"/> of the pane's current launch; null when not known.
    /// Required, with no default, on purpose: a call site that forgot it would still compile and silently
    /// count PowerShell panes as open again, and a merge that keeps an older call site is the likely way
    /// to forget it.</param>
    internal sealed record OpenPaneFacts(string DocId, string LaunchProjectId, TerminalRole Role, bool IsRunning, bool OnStartScreen, string Title, string Kind);

    /// <summary>
    /// GitHub #95: launching a project that is already open in another pane used to open a second one
    /// with no word, giving the project a second PM (with a suffixed name) that the Owner might not
    /// know about. The launch now asks first; this is the pure rule for when.
    /// </summary>
    internal static class ProjectAlreadyOpen
    {
        /// <summary>
        /// The panes that already have <paramref name="projectId"/> open, in the order given.
        /// A pane counts only when its current launch was the Owner opening that project (its role is
        /// <see cref="TerminalRole.ProjectManager"/>: a helper a PM spawned is the PM's business, not a
        /// second copy of the project), it runs an agent rather than a plain shell (a Claude or Codex pane
        /// can be the project's PM; a PowerShell pane cannot, so it never counts; ClarionLive#96 review),
        /// its process is running, it is not back on its start screen, and it is not the pane being
        /// launched. A launch whose kind is unknown still counts: asking is the safe answer. Project ids
        /// are compared exactly, as the database stores them.
        /// </summary>
        internal static IReadOnlyList<OpenPaneFacts> FindOpenPanes(string projectId, string launchingDocId, IEnumerable<OpenPaneFacts> panes)
        {
            if (string.IsNullOrEmpty(projectId) || panes == null)
                return Array.Empty<OpenPaneFacts>();

            return panes
                .Where(p => p != null
                    && p.Role == TerminalRole.ProjectManager
                    && !string.Equals(p.Kind, PaneLaunchKind.PowerShell, StringComparison.Ordinal)
                    && p.IsRunning
                    && !p.OnStartScreen
                    && string.Equals(p.LaunchProjectId, projectId, StringComparison.Ordinal)
                    && !string.Equals(p.DocId, launchingDocId, StringComparison.Ordinal))
                .ToList();
        }

        /// <summary>
        /// Every project that <see cref="FindOpenPanes"/> would call open, with its pane count, in the order
        /// the projects first appear (<c>GET /api/projects/open-state</c>). The same rule, so a caller's
        /// "Switch to" or "Open" label agrees with what the open itself will do.
        /// </summary>
        internal static IReadOnlyList<ProjectOpenState> OpenState(IEnumerable<OpenPaneFacts> panes)
        {
            if (panes == null)
                return Array.Empty<ProjectOpenState>();

            var list = panes.Where(p => p != null).ToList();
            return list
                .Select(p => p.LaunchProjectId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.Ordinal)
                .Select(id => new ProjectOpenState(id, FindOpenPanes(id, null, list).Count))
                .Where(s => s.OpenPanes > 0)
                .ToList();
        }

        /// <summary>
        /// The question's body: which pane holds the project and where it is, and what the choices do.
        /// <paramref name="floating"/> says whether that pane is in a floating window.
        /// </summary>
        internal static string Describe(IReadOnlyList<OpenPaneFacts> open, bool floating)
        {
            if (open == null || open.Count == 0) return string.Empty;
            string where = floating ? " (in a floating window)" : string.Empty;
            string text = $"It is running in \"{open[0].Title}\"{where}.";
            if (open.Count > 1)
                text += $" {open.Count - 1} more pane{(open.Count == 2 ? " has" : "s have")} it open too.";
            return text + "\n\nOpening another pane gives the project a second Project Manager on the same board.";
        }
    }
}
