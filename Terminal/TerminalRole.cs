namespace MultiTerminal.Terminal
{
    /// <summary>
    /// What a terminal is to its project, decided once at launch from the two values the launch
    /// already carries (task ad7f6721).
    /// </summary>
    internal enum TerminalRole
    {
        /// <summary>No project, or nothing that makes this terminal a PM or a helper — Just Claude,
        /// Oracle, "Launch as…". These tabs show no role at all.</summary>
        None = 0,

        /// <summary>The Owner opened this terminal on a project: it is that project's Project Manager
        /// (task 760827ad).</summary>
        ProjectManager,

        /// <summary>Started by <c>spawn_helper</c> on behalf of another agent.</summary>
        Helper,

        /// <summary>Started from Home's "Launch Monitor" to watch other terminals read-only
        /// (task a54d93bd).</summary>
        Monitor,
    }

    /// <summary>
    /// What a launch was FOR, when the answer is not implied by the project and spawner it carries
    /// (task a54d93bd). Everything before Monitor was inferable from those two; watching is a purpose,
    /// so the caller has to say it.
    /// </summary>
    /// <remarks>Public, unlike <see cref="TerminalRole"/>: it is a parameter of the public launch path
    /// (<c>TerminalDocument.StartTerminal</c> → <c>TerminalControl.Start</c> → <c>ConPtyTerminal.Start</c>),
    /// so an internal enum there is a compile error. The ROLE stays internal because nothing outside
    /// decides it — callers state a purpose, the resolver answers with a role.</remarks>
    public enum TerminalLaunchKind
    {
        /// <summary>Every existing route. The role comes from the project and spawner alone.</summary>
        Normal = 0,

        /// <summary>Home's "Launch Monitor": this terminal exists to watch other runs.</summary>
        Monitor,
    }

    /// <summary>
    /// THE one place that decides a terminal's role. Both readers go through here:
    /// <see cref="ConPtyTerminal.BuildProjectPmEnvAssignment"/>, which sets the
    /// <c>MULTITERMINAL_PROJECT_PM</c> launch variable the session-start hook reads, and
    /// <c>TerminalDocument.UpdateTabTitle</c>, which labels the tab.
    ///
    /// <para>Kept as one resolver on purpose. A second copy of "project and no spawner" in the UI
    /// would drift from the launch variable, and the visible symptom is the worst kind: a tab that
    /// says PM while the agent inside was never given the role (or the reverse). The agreement is
    /// asserted in <c>TerminalRoleTests</c> rather than promised in a comment.</para>
    /// </summary>
    internal static class TerminalRoles
    {
        /// <summary>Suffix appended to a tab title, e.g. <c>Alice - MultiTerminal (PM)</c>. Empty for
        /// <see cref="TerminalRole.None"/>, which is what keeps non-project tabs exactly as they were.</summary>
        internal static string TabSuffix(TerminalRole role)
        {
            switch (role)
            {
                case TerminalRole.ProjectManager: return " (PM)";
                case TerminalRole.Helper: return " (Helper)";
                case TerminalRole.Monitor: return " (Monitor)";
                default: return string.Empty;
            }
        }

        /// <summary>
        /// An explicit Monitor launch wins outright: a terminal started to WATCH other runs is not the
        /// project's manager, however it was started (task a54d93bd). Then a spawned helper is a helper
        /// whether or not it has a project — the spawner is exactly what makes the hook withhold the PM
        /// role, so that test comes before the project one. A terminal with a project and no spawner is
        /// the project's PM. Everything else has no role.
        ///
        /// <para>Monitor is checked FIRST and suppresses the PM answer, not merely the label. Were it
        /// cosmetic, a monitor launched on a project would print "(Monitor)" while the session-start
        /// hook handed that same terminal the PM role — the exact divergence ad7f6721 was built to
        /// prevent, reintroduced one layer up. Today's button passes no project, so the case cannot
        /// arise from any caller; "no caller does that" is a fact about today's callers, not about this
        /// class, and the next caller does not have to re-derive it.</para>
        ///
        /// <para>Uses <see cref="string.IsNullOrEmpty(string)"/> for both, matching the
        /// <c>MULTITERMINAL_PROJECT_ID</c> and <c>MULTITERMINAL_SPAWNER</c> branches in
        /// <see cref="ConPtyTerminal.Start"/>: a whitespace-only value must not be a project for one
        /// reader and not for the other.</para>
        /// </summary>
        internal static TerminalRole Resolve(string projectId, string spawnerName, TerminalLaunchKind kind = TerminalLaunchKind.Normal)
        {
            if (kind == TerminalLaunchKind.Monitor)
                return TerminalRole.Monitor;

            if (!string.IsNullOrEmpty(spawnerName))
                return TerminalRole.Helper;

            return !string.IsNullOrEmpty(projectId)
                ? TerminalRole.ProjectManager
                : TerminalRole.None;
        }

        /// <summary>
        /// True when this launch gets <c>MULTITERMINAL_PROJECT_PM='true'</c>. The env variable and the
        /// tab label are then two renderings of one decision rather than two rules.
        /// </summary>
        internal static bool IsProjectManager(string projectId, string spawnerName, TerminalLaunchKind kind = TerminalLaunchKind.Normal) =>
            Resolve(projectId, spawnerName, kind) == TerminalRole.ProjectManager;
    }
}
