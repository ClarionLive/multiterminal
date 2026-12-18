namespace MultiTerminal.Services
{
    /// <summary>
    /// Whether a terminal's tab closes after its session ended by itself (ticket ec017bcb). Pure; MainForm's
    /// <c>CloseTabAfterExit</c> supplies the facts and does the closing.
    /// </summary>
    internal static class SessionExitTab
    {
        /// <param name="closeTabOnExit">The Settings > General option.</param>
        /// <param name="shuttingDown">MT is exiting; its shutdown pass owns every pane.</param>
        /// <param name="sessionRunning">The pane was started again before the posted close ran.</param>
        /// <param name="otherPanesStaying">Other terminal panes, docked or floating, not counting this pane's own
        /// open helpers, which may close with it. With none, the pane stays, on Home.</param>
        internal static bool ShouldClose(bool closeTabOnExit, bool shuttingDown, bool sessionRunning, int otherPanesStaying) =>
            closeTabOnExit && !shuttingDown && !sessionRunning && otherPanesStaying > 0;
    }
}
