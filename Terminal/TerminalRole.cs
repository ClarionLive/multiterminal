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

        /// <summary>
        /// Whether this launch is a quiet start (GitHub #34, task e0fa9d90): the project has Quiet start
        /// on AND the terminal is not a spawned helper. A helper is never quiet: it must get its first
        /// turn to collect its job (get_my_spawn_job), and nobody is waiting to type into it.
        ///
        /// <para>The one decision behind <c>MULTITERMINAL_QUIET_START</c> (the SessionStart hook's
        /// signal), MT's "initializing..." kick, and the post-/clear kick. If those disagreed, a
        /// terminal would get the menu despite the setting, or sit idle with the hook still asking
        /// for session-start.</para>
        ///
        /// <para><paramref name="launchQuietStart"/> is a launch that is quiet whatever its project says:
        /// "Just Claude", which has no project to carry the setting (Owner request 2026-10-04, ticket
        /// ae3d0193), and the Claude pane New Project opens, which MT types /new-project into
        /// (GitHub #91, <c>Services.NewProjectLaunch</c>). The helper rule still wins.</para>
        /// </summary>
        internal static bool IsQuietStart(bool projectQuietStart, string spawnerName, bool launchQuietStart = false) =>
            (projectQuietStart || launchQuietStart) && Resolve(null, spawnerName) != TerminalRole.Helper;

        /// <summary>
        /// The role a tab may actually SHOW, given the project it is currently naming.
        ///
        /// <para><see cref="Resolve"/> answers "what was this terminal granted at launch", and that answer
        /// never changes — <c>MULTITERMINAL_PROJECT_PM</c> is fixed in the child process env at launch and
        /// nothing rewrites it. But the project NAME beside the role does change: the statusline poll
        /// re-resolves it from the agent's current folder. Composing a launch-scoped role with a
        /// current-workspace project name is how a tab comes to read <c>"Alice - OtherProject (PM)"</c> for
        /// authority granted somewhere else entirely — the very "tab claims a role the hook withheld"
        /// failure this class exists to prevent, reached from the other side (task ad7f6721, pipeline Run 1;
        /// found independently by the debugger and the cross-model adversary gates).</para>
        ///
        /// <para>Only <see cref="TerminalRole.ProjectManager"/> is project-scoped, because only it is a claim
        /// ABOUT the named project. <see cref="TerminalRole.Helper"/> is a fact about who spawned this
        /// terminal, which stays true wherever the agent walks, so it is returned unchanged.</para>
        ///
        /// <para><paramref name="currentProjectKnown"/> is the distinction that makes this correct, and an
        /// earlier version of this method got it wrong by collapsing two different situations into one null:</para>
        /// <list type="bullet">
        /// <item>The lookup could not run — broker not ready, registry empty, the resolver threw. We do not
        /// know where the agent is, so we change nothing and KEEP the badge. Guessing "departed" here would
        /// stick: the poll only re-runs when the folder CHANGES, so a badge dropped on a transient failure
        /// stays dropped until the agent happens to move again.</item>
        /// <item>The lookup ran fine and matched nothing — the agent is positively outside every registered
        /// project. That IS a departure from the launch project, so the badge goes. Treating this as "unknown"
        /// is what produced <c>"Alice - Scratch (PM)"</c>: the project NAME beside the role is downgraded to
        /// the folder's leaf name whether or not a project resolved, so keeping the role there re-created the
        /// exact two-values-moving-at-different-rates fault this method exists to remove (pipeline Run 2,
        /// debugger + cross-model adversary, again independently).</item>
        /// </list>
        ///
        /// <para>Derived, not destructive: the caller's launch role is never overwritten, so walking back into
        /// the launch project restores the badge.</para>
        /// </summary>
        internal static TerminalRole ForDisplay(
            TerminalRole launchRole, string launchProjectId, string currentProjectId, bool currentProjectKnown)
        {
            if (launchRole != TerminalRole.ProjectManager)
                return launchRole;

            // Could not tell where the agent is — leave the label as it was.
            if (!currentProjectKnown)
                return launchRole;

            // Resolved, and the agent is in no registered project at all.
            if (string.IsNullOrEmpty(currentProjectId))
                return TerminalRole.None;

            return string.Equals(currentProjectId, launchProjectId, System.StringComparison.Ordinal)
                ? launchRole
                : TerminalRole.None;
        }
    }
}
