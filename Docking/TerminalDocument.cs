using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using MultiTerminal.Controls;
using MultiTerminal.Controls.Shared;
using MultiTerminal.Dialogs;
using MultiTerminal.Terminal;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.TasksPanel;
using MultiTerminal.Services;
using MultiTerminal.StartScreen;
using Microsoft.Web.WebView2.WinForms;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.Docking
{
    /// <summary>
    /// DockContent wrapper for a terminal control.
    /// Represents a single terminal instance in the docking framework.
    /// </summary>
    public class TerminalDocument : DockContent
    {
        // Controls nested inside inner container panels (_dropZone, _hudTabContainer, _terminalAgentSplitter);
        // disposed transitively via the respective container's Dispose() in the override below, or via
        // base DockContent.Controls for top-level children.
#pragma warning disable CA2213
        private TerminalControl _terminal;
        private TerminalStatusBarRenderer _statusBar;
        private Splitter _statusBarSplitter;
        private Panel _dropZone;
        private Label _dropZoneLabel;
        private Button _speakerButton;
        private ToolTip _speakerToolTip;
        private bool _speaksReplies;
        private string _speakerProblem;
        private bool _speakerOnDark = true;
        private string _speakerVoiceName;
        private System.Windows.Forms.Timer _speakerPulse;
        private bool _speakerPulseBright;
        private HudTabContainer _hudTabContainer;
        private HudDashboardRenderer _hudDashboard;
        private HudNotesRenderer _hudNotes;
        private HudKnowledgeRenderer _hudKnowledge;
        private HudGitRenderer _hudGit;
        private HudSessionsRenderer _hudSessions;
        private HudGraphRenderer _hudGraph;
        private SplitContainer _terminalAgentSplitter;
        private SplitContainer _terminalHudSplitter;
        private EmbeddedAgentPanel _embeddedAgentPanel;
#pragma warning restore CA2213
        private System.Windows.Forms.Timer _agentPanelSanityTimer;
        private MessageBroker _messageBroker;
        // Stable agent identity for broker-event filtering. Survives tab
        // renames (cycle-5 fix). Cycle-7: ONLY set via PromoteOriginalAgentName
        // from authoritative identity sources — StartTerminal (live launch
        // terminalName) and MainForm.OnMcpTerminalRegistered (broker-confirmed
        // registration). The CustomTitle setter no longer seeds this, because
        // restored sessionInfo.CustomTitle could otherwise lock a stale title
        // as the stable broker identity (codex-cross-model-adversary HIGH
        // Run 3 fix).
        private string _originalAgentName;
        // Latch so the empty-name diagnostic Trace fires at most once per
        // terminal lifetime instead of per-event. Volatile because broker
        // events can fire concurrently from broker threads; without it, two
        // simultaneous fires could race past the !_loggedEmptyAgentName check
        // and log twice (cycle-7 debugger LOW NIT, logging-only correctness).
        private volatile bool _loggedEmptyAgentName;
        private MultiTerminal.Services.CodeReviewService _codeReviewService;
        private DebugLogService _debugLogService;
        private static int _instanceCount = 0;
        private readonly string _docId = Guid.NewGuid().ToString("N").Substring(0, 8);
        // Per-launch proof-of-origin nonce (fd3437e6). Full 32-hex GUID (much higher entropy
        // than the 8-char _docId — it must be unguessable, not just unique). MT injects this
        // into THIS terminal's child env (MULTITERMINAL_LAUNCH_NONCE) AND seeds it on the broker
        // placeholder it pre-registers; the child echoes it back through register_terminal, and
        // the broker/MainForm require the echoed value to match before letting a registration
        // adopt+promote an "Unassigned" placeholder. A foreign process that leaked only the
        // docId (env inheritance, task ab50355f residual) never learns this nonce, so it can no
        // longer claim the identity and lock out the real owner. Fresh per instance (incl.
        // restore/re-adopt), and since task 19a26090 fresh per LAUNCH too: RotateLaunchNonce
        // replaces it whenever a launch ends, so a process left over from an earlier launch in
        // this reused pane no longer holds proof. The nonce and its rotation live in
        // PaneLaunchLifecycle so they are unit-testable (task 5e1dea4c).
        private readonly PaneLaunchLifecycle _launch = new PaneLaunchLifecycle();

        // Wall-clock (Unix ms) this TerminalDocument instance was constructed. Used as
        // the freshness floor for the statusline name-glob fallback (task 1ba59334): a
        // terminal must never adopt a statusline file written by a PRIOR run / a foreign
        // same-named terminal. A legitimately restored MT child keeps writing fresh files
        // (timestamp > this floor) so it's still picked up; only stale prior-run files
        // (timestamp < this floor) are rejected, so the banner shows a fresh blank
        // placeholder instead of a frozen, misleading value. Constructed fresh per
        // instance (incl. on restore/re-adopt), so it tracks this terminal's own launch.
        private readonly long _launchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Grace window (ms) for the statusline freshness floor: a fallback file timestamped up
        // to this far BEFORE launch is still adopted, so a restored terminal whose child renders
        // just before (or doesn't re-render right after) an MT restart keeps its last-known data
        // rather than going permanently blank. Far smaller than a typical prior-run gap (hours),
        // so genuinely stale files are still rejected (task 1ba59334).
        private const long StatuslineFreshnessGraceMs = 5 * 60 * 1000;

        // Token meter (task f2702f69): last session this terminal fed, so the shared singleton meter
        // can drop the session's accumulated state (accumulator + all file-tail offsets) on close.
        private string _lastTokenSessionId;

        // The Claude session running in this pane NOW (task ec2ed636). Deliberately separate from
        // _lastTokenSessionId, which outlives the process on purpose (it is the key the token meter
        // forgets on rollover/close). This one is cleared at every launch boundary; see
        // ClaudeSessionTracker for the fencing that keeps a late poll tick from resurrecting it.
        private readonly ClaudeSessionTracker _claudeSession = new ClaudeSessionTracker();

        /// <summary>
        /// The session id of the Claude process currently running in this pane, or <c>null</c> when
        /// none is (start screen, stopped, exited) or the id has not been learned yet (task ec2ed636).
        /// Learned from this pane's own statusline file, written by the CURRENT launch; cleared when a
        /// launch starts, when the process exits, on Home, and on dispose.
        ///
        /// <para>Gaps, both in the "not learned" direction: the first ~1-3s after launch, and a Claude
        /// whose project-level statusLine setting bypasses MT's statusline script, which then never
        /// reports a session id at all. A caller using this to avoid offering a running session must
        /// treat <c>null</c> on a started pane (<see cref="IsTerminalStarted"/>) as "unknown", not
        /// "no session". In the other direction, a plain shell (no launch command) where the user ran
        /// and then quit <c>claude</c> keeps the id until the shell itself exits.</para>
        ///
        /// <para>Safe to read from any thread; MainForm reads it on the UI thread.</para>
        /// </summary>
        public string CurrentClaudeSessionId => _claudeSession.SessionId;

        /// <summary>
        /// The session this pane's current launch was started to resume (<c>--resume</c>), until the
        /// launch ends or the pane reports a different session (pipeline Run 1). The launch prompt
        /// treats it as live, so a second resume of the same old session cannot be offered in the
        /// seconds before <see cref="CurrentClaudeSessionId"/> is learned.
        /// </summary>
        public string PendingResumeSessionId => _claudeSession.PendingResumeSessionId;

        /// <summary>
        /// When this pane's current launch started (UTC), or <c>null</c> when no launch is running
        /// (task ec2ed636). The launch prompt uses it for a started pane whose
        /// <see cref="CurrentClaudeSessionId"/> is still null: only a session written since this time
        /// can be the one that pane holds.
        /// </summary>
        public DateTime? ClaudeLaunchStartedUtc =>
            _claudeSession.ActiveLaunchStartedMs is long ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : (DateTime?)null;

        // Diff popup saved bounds and zoom (persisted across sessions)
        private static Rectangle? _diffPopupBounds;
        private static double _diffPopupZoom = 1.0;
        private static bool _diffPopupSettingsLoaded;

        // Start screen — shown before a terminal shell is started
        private StartScreenControl _startScreen;
        private bool _isStartScreenVisible;

        /// <summary>
        /// Gets the unique document ID for this terminal.
        /// Used for MCP push notification mapping.
        /// </summary>
        public string DocId => _docId;

        /// <summary>
        /// Per-launch proof-of-origin nonce for this terminal (task fd3437e6). MT injects it into
        /// this document's child env and seeds it on the broker placeholder; a registration must
        /// echo the matching value before it may adopt+promote this doc's "Unassigned" placeholder.
        /// Empty is never produced here (always a fresh GUID), but downstream gates fail-open on
        /// an empty seed so session-restore / legacy / non-lockstep-deploy paths keep working.
        /// </summary>
        public string LaunchNonce => _launch.LaunchNonce;

        /// <summary>
        /// Retires this pane's launch nonce and mints a new one. Called when a launch ENDS — the
        /// child exited, the pane went home, or "Launch as…" is about to replace it — so the nonce
        /// proves the CURRENT launch rather than any launch this pane has ever hosted (task
        /// 19a26090, pipeline Run 1: Codex security-auditor and cross-model adversary, the same
        /// HIGH found independently).
        ///
        /// <para>Why it matters now: a registration presenting this pane's docId and nonce is
        /// trusted to REPLACE the pane's identity (<see cref="TerminalRegistrationBinder"/>). With a
        /// pane-lifetime nonce, a delayed or leftover process from launch A could overwrite launch
        /// B's identity and put A's status, task and folder back on B's header — the defect this
        /// ticket exists to remove.</para>
        ///
        /// <para>Never call it between pre-registration and <see cref="StartTerminal"/>: the broker
        /// row is seeded with the nonce at pre-registration and the child receives it at start, and
        /// they must be the same value. Rotating at the END of a launch keeps both inside one
        /// launch by construction.</para>
        /// </summary>
        internal void RotateLaunchNonce()
        {
            _launch.EndLaunch();
            _debugLogService?.Trace("TerminalDocument", $"DocId='{_docId}' launch nonce rotated (launch ended; task 19a26090).");
        }

        /// <summary>
        /// The broker-confirmed, stable agent identity for this terminal (set once via
        /// <see cref="PromoteOriginalAgentName"/> from an authoritative source). Empty
        /// until the terminal's identity is confirmed. Exposed so the registration
        /// handler can detect a cross-wire — a registration resolving to a document
        /// already bound to a different identity — and refuse to clobber it.
        /// </summary>
        public string OriginalAgentName => _originalAgentName;

        /// <summary>
        /// Gets the underlying terminal control.
        /// </summary>
        public TerminalControl Terminal => _terminal;

        /// <summary>
        /// Gets the embedded agent panel on the right side of the terminal.
        /// </summary>
        public EmbeddedAgentPanel EmbeddedAgentPanel => _embeddedAgentPanel;

        /// <summary>
        /// Gets the unique instance ID.
        /// </summary>
        public int InstanceId { get; }

        /// <summary>
        /// Gets whether the terminal renderer is initialized and ready for input.
        /// </summary>
        public bool IsRendererReady => _terminal?.IsRendererReady ?? false;

        /// <summary>
        /// True when this terminal's current launch is a quiet start (GitHub #34, task e0fa9d90).
        /// MainForm.OnClaudeCodeDetected reads it to skip typing "initializing...".
        /// </summary>
        public bool IsQuietStart => _terminal?.QuietStart ?? false;

        /// <summary>The project id this pane was last launched with (null for a non-project launch).
        /// Read by "Launch as..." to keep the pane's Quiet start setting (GitHub #34).</summary>
        public string LaunchProjectId => _launchProjectId;

        /// <summary>The role this pane's current launch was given (PM, helper or none). Read by the
        /// "project already open" question (GitHub #95), which counts only the Owner's own PM panes.</summary>
        internal MultiTerminal.Terminal.TerminalRole LaunchRole => _terminalRole;

        /// <summary>The name of the Claude profile this pane was last launched under (ticket c8ee0eec);
        /// null for Default or a pane that has not launched. Read when a launch lands in a folder no
        /// project owns: by "Launch as..." (the pane keeps its profile) and for a helper this pane spawns
        /// (the helper inherits it). A folder that belongs to a project always takes that project's
        /// profile instead. Held in memory only: a restored pane comes back on the start screen.</summary>
        public string LaunchClaudeProfileName => _launchClaudeProfile?.ProfileName;

        /// <summary>
        /// The same fact as <see cref="LaunchClaudeProfileName"/>, able to tell "launched under Default"
        /// (an instance whose name is null) from "has not launched, or its launch was refused" (null).
        /// Session-data readers and writers need that difference (ticket c8ee0eec item 33): a launched
        /// pane's data is under ITS profile, and only a pane with no launch is decided by folder.
        /// One immutable reference replaced whole, so it can be read from any thread.
        /// </summary>
        internal MultiTerminal.Services.ClaudePaneProfile LaunchClaudeProfile => _launchClaudeProfile;

        private volatile MultiTerminal.Services.ClaudePaneProfile _launchClaudeProfile;

        /// <summary>
        /// Event fired when the terminal process exits.
        /// </summary>
        public event EventHandler TerminalExited;

        /// <summary>The speaker button was clicked (ticket 733eeaf4); MainForm decides and sets <see cref="SpeaksReplies"/>.</summary>
        public event EventHandler SpeakerClicked;

        /// <summary>The speaker button was right-clicked (ticket 9c87624e): MainForm shows the voice menu at this point on the button.</summary>
        public event EventHandler<Point> SpeakerMenuRequested;

        /// <summary>The pointer reached the speaker button, so its tooltip is about to show: a chance to refresh it.</summary>
        public event EventHandler SpeakerHovered;

        /// <summary>The name of the voice this pane speaks with, for the button's tooltip. Set by MainForm.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string SpeakerVoiceName
        {
            get => _speakerVoiceName;
            set
            {
                _speakerVoiceName = value;
                ShowSpeakerState();
            }
        }

        /// <summary>This pane's reply is being heard: the speaker button pulses until <paramref name="speaking"/> is false (ticket ed6ad40e).</summary>
        public void SetSpeaking(bool speaking)
        {
            if (_speakerButton == null) return;
            if (speaking)
            {
                if (_speakerPulse == null)
                {
                    _speakerPulse = new System.Windows.Forms.Timer { Interval = 450 };
                    _speakerPulse.Tick += (s, e) =>
                    {
                        _speakerPulseBright = !_speakerPulseBright;
                        ShowSpeakerState();
                    };
                }

                _speakerPulse.Start();
                return;
            }

            _speakerPulse?.Stop();
            _speakerPulseBright = false;
            ShowSpeakerState();
        }

        /// <summary>The speaker button, for placing its menu.</summary>
        public Control SpeakerButton => _speakerButton;

        /// <summary>Whether this pane's replies are spoken aloud. Off in every new pane.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool SpeaksReplies
        {
            get => _speaksReplies;
            set
            {
                _speaksReplies = value;
                _speakerProblem = null;
                ShowSpeakerState();
            }
        }

        /// <summary>Speech failed: the button goes off, turns amber and says why until it is clicked again.</summary>
        public void TurnSpeakerOff(string problem)
        {
            _speaksReplies = false;
            _speakerProblem = problem;
            ShowSpeakerState();
        }

        /// <summary>
        /// The pane's own process ended by itself (the user typed exit, claude quit). Raised after
        /// <see cref="TerminalExited"/>, which also fires for Home, "Launch as..." and a refused launch;
        /// this one does not, so MainForm can close the tab on it (ticket ec017bcb).
        /// </summary>
        public event EventHandler SessionExited;

        /// <summary>
        /// Event fired when user requests to save selected text as a prompt.
        /// </summary>
        public event EventHandler<SavePromptRequestEventArgs> SaveAsPromptRequested;

        /// <summary>
        /// Event fired when the terminal's working directory changes.
        /// </summary>
        public event EventHandler<DirectoryChangedEventArgs> DirectoryChanged;

        /// <summary>
        /// Event fired when the terminal is fully initialized and ready.
        /// </summary>
        public event EventHandler TerminalReady;

        /// <summary>
        /// Event fired when a launch was refused over its Claude profile after <see cref="StartTerminal"/>
        /// was called (ticket c8ee0eec). <see cref="TerminalReady"/> is not raised for that launch. By
        /// the time this fires the pane is back on its start screen and <see cref="TerminalExited"/> has
        /// been raised, which is what makes MainForm release the launch's registration.
        /// </summary>
        public event EventHandler TerminalStartFailed;

        /// <summary>
        /// Raised once per launch by <see cref="StartTerminal"/> (task 7d20e94c item 1), which every pane
        /// launch goes through. Raised only after <c>_terminal.Start</c> returned: a Start that throws
        /// releases the launch and raises nothing. Returning is NOT proof a process runs:
        /// <c>TerminalControl</c> catches its own start failures, so a launch refused over its
        /// Claude profile is followed by <see cref="TerminalExited"/> and <see cref="TerminalStartFailed"/>.
        /// Raised synchronously on the thread that called StartTerminal (the UI thread for every current
        /// caller), after the launch identity was adopted. A throwing subscriber is logged and swallowed,
        /// so it cannot fail a launch that has already started. The same args stay readable as
        /// <see cref="LastLaunchArgs"/>.
        /// </summary>
        public event EventHandler<PaneLaunchBeganEventArgs> LaunchBegan;

        /// <summary>
        /// Raised when <see cref="CurrentClaudeSessionId"/> changes to a new non-null id (task 7d20e94c
        /// item 1): the first adoption of each launch, and each later different id (a fork, <c>/clear</c>,
        /// a switched session). Not raised for the statusline re-reporting the same id, nor when the id is
        /// cleared (launch end). The statusline poll adopts on a thread-pool timer; the event is POSTED to
        /// the UI thread with BeginInvoke (the doc's convention for timer-originated work), in adoption
        /// order. Because it is posted, the session may already have ended or changed again by delivery;
        /// a subscriber that needs liveness re-reads <see cref="CurrentClaudeSessionId"/>.
        /// </summary>
        public event EventHandler<ClaudeSessionAdoptedEventArgs> ClaudeSessionAdopted;

        /// <summary>
        /// Raised by the tab menu's Close All Tabs and Close all but this with the panes to close, in tab
        /// order (task 7d20e94c item 8 review fix). The subscriber (MainForm) closes them, PMs before their
        /// helpers and stopping at a cancelled close; with no subscriber the pane closes them in order.
        /// </summary>
        public event EventHandler<PaneBatchCloseRequestedEventArgs> BatchCloseRequested;

        /// <summary>
        /// The args of this pane's most recent <see cref="LaunchBegan"/>, or <c>null</c> before its first
        /// launch. Not cleared when the launch ends, so it describes the LAST launch, not a running one.
        /// </summary>
        public PaneLaunchBeganEventArgs LastLaunchArgs { get; private set; }

        private void RaiseLaunchBegan(PaneLaunchBeganEventArgs args)
        {
            try
            {
                LaunchBegan?.Invoke(this, args);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument", $"LaunchBegan subscriber threw for DocId='{_docId}': {ex.Message}");
            }
        }

        /// <summary>Posts <see cref="ClaudeSessionAdopted"/> to the UI thread from the statusline poll.</summary>
        private void PostClaudeSessionAdopted(string sessionId, string previousSessionId, long launchGeneration)
        {
            var args = new ClaudeSessionAdoptedEventArgs(_docId, sessionId, previousSessionId, launchGeneration);
            _debugLogService?.Info("TerminalDocument", $"DocId='{_docId}' Claude session '{previousSessionId ?? ""}' → '{sessionId}' (task 7d20e94c).");
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    try
                    {
                        ClaudeSessionAdopted?.Invoke(this, args);
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Error("TerminalDocument", $"ClaudeSessionAdopted subscriber threw for DocId='{_docId}': {ex.Message}");
                    }
                }));
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException)
            {
                // The handle went away between the check and the post: the pane is closing.
                _debugLogService?.Warning("TerminalDocument", $"ClaudeSessionAdopted not posted for DocId='{_docId}': {ex.Message}");
            }
        }

        /// <summary>
        /// Event fired when project.json is created or modified in the terminal's working directory.
        /// </summary>
        public event EventHandler ProjectFileChanged;

        /// <summary>
        /// Event fired when the WebView2/xterm.js renderer is initialized (before shell starts).
        /// </summary>
        public event EventHandler RendererReady;

        /// <summary>
        /// Event fired when Claude Code is detected running in this terminal.
        /// </summary>
        public event EventHandler ClaudeCodeDetected;

        /// <summary>
        /// Event fired when a kanban task card is dropped onto this terminal.
        /// </summary>
        public event EventHandler<TaskDroppedEventArgs> TaskDropped;

        /// <summary>
        /// Event fired when user requests to launch a new terminal with a specific identity.
        /// </summary>
        public event EventHandler<LaunchAsIdentityEventArgs> LaunchAsIdentityRequested;

        /// <summary>
        /// Forwarded from StartScreenControl: user clicked a project card to launch.
        /// MainForm wires this to build the Claude Code command and call StartTerminal().
        /// </summary>
        public event EventHandler<StartScreenLaunchEventArgs> ProjectLaunched;

        /// <summary>
        /// Forwarded from StartScreenControl: user clicked "Open PowerShell" (no project).
        /// MainForm calls StartTerminal() with no project context.
        /// </summary>
        public event EventHandler StartScreenOpenPowerShellRequested;

        /// <summary>
        /// Forwarded from StartScreenControl: user clicked "New Project".
        /// MainForm opens the New Project dialog (NewProjectWpfDialog).
        /// </summary>
        public event EventHandler StartScreenNewProjectRequested;

        /// <summary>
        /// Forwarded from StartScreenControl: user clicked "Just Claude".
        /// MainForm launches Claude Code with no project, no skills, just MT config flags.
        /// </summary>
        public event EventHandler StartScreenJustClaudeRequested;

        /// <summary>Home's "Launch Monitor" (task a54d93bd), forwarded to MainForm.</summary>
        public event EventHandler StartScreenLaunchMonitorRequested;

        /// <summary>
        /// Forwarded from StartScreenControl: user clicked a project card's trash button.
        /// Carries the project ID. MainForm confirms and runs the canonical broker delete,
        /// then calls <see cref="RefreshStartScreenProjects"/> to update the card grid.
        /// </summary>
        public event EventHandler<string> StartScreenProjectDeleteRequested;

        /// <summary>
        /// The project settings gear was clicked (ticket e20e2ce0), on this pane's status bar or on a Home
        /// card / Browse All row of its start screen. Carries the project id; MainForm opens the form.
        /// </summary>
        public event EventHandler<string> ProjectSettingsRequested;

        /// <summary>
        /// A link on the header's GitHub band was clicked (task e4924065): which page ("repo", "issues"
        /// or "pulls") of which project's repo. MainForm builds the URL and opens the browser. The
        /// failure link (task 81d0e597) sends "accounts" or "project" instead, and MainForm opens that form.
        /// </summary>
        public event EventHandler<GitHubLinkRequestedEventArgs> GitHubLinkRequested;

        /// <summary>
        /// <see cref="SettingsProjectId"/> took a new value (task e4924065), so MainForm can show that
        /// project's GitHub band. Carries the new id, null when the pane left every project.
        /// </summary>
        public event EventHandler<string> SettingsProjectChanged;

        /// <summary>Shows or hides the header's GitHub band (task e4924065). A null band or repo hides it.</summary>
        public void SetGitHubBand(Services.GitHubHeader header) => _statusBar?.SetGitHub(header);

        /// <summary>Ticket b3590495: shows the session's open subagents in the header ("null" hides them).</summary>
        internal void SetSubagentsInHeader(string wireJson) => _statusBar?.SetSubagents(wireJson);

        /// <summary>
        /// Ticket 37edc158: pushes the pane's launch profile to the header, which shows it only when it is
        /// not Default. The renderer remembers the value and replays it when its page loads, so a launch
        /// that begins before the header page is ready is not lost.
        /// </summary>
        private void ShowClaudeProfileInHeader() =>
            _statusBar?.SetClaudeProfile(Services.PaneProfileBadge.For(_launchClaudeProfile?.ProfileName, Services.ClaudeProfileResolver.CurrentContext()));

        /// <summary>
        /// The project the status bar's gear opens: the registered project containing the pane's folder,
        /// else the project it was launched for. Null when neither exists, and the gear is then disabled.
        /// </summary>
        public string SettingsProjectId { get; private set; }

        /// <summary>
        /// Function to retrieve available identity names for the "Launch as..." menu.
        /// Set by MainForm to provide identity list.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Func<string[]> GetAvailableIdentities { get; set; }

        // Split ratios for splitter containers (global, applied from settings)
        private double _agentSplitRatio = 0.75;
        private double _hudSplitRatio = 0.60;
        private bool _suppressSplitterEvents;
        private bool _isDisposing;

        // Status line polling timer — reads temp file written by Claude Code statusline script
        private System.Threading.Timer _statusLineTimer;
        private string _lastStatusLineContent;
        private string _lastSharedQuotaContent;

        // Statusline identity generation (ab50355f codex-security HIGH): bumped via Interlocked
        // whenever StatusLineIdentity changes (promotion, pre-promotion rename). A poll tick
        // captures it at entry and re-checks it before UI delivery AND before advancing
        // _lastStatusLineContent, so an in-flight tick that already read the PRIOR identity's
        // file can never apply or cache that payload after a relabel.
        private int _statusLineIdentityGen;

        // Working-tree dirty poll — GitRepoWatcher only watches .git/, so plain
        // working-tree edits (modify, no stage) never fire RepoStateChanged.
        // This timer ticks on a slow cadence and refreshes the HUD's
        // uncommitted-changes strip + Git tab so silent dirt never accumulates.
        private System.Windows.Forms.Timer _workingTreeDirtyTimer;
        private bool _workingTreeRefreshInFlight;
        // Last folder pushed to the HUD Dashboard — lets polling detect real cwd drift
        // and re-push so the HUD header tracks Claude Code's workspace instead of the
        // stale launch-dir that came from the global _settings.GetLastDirectory() fallback.
        private string _hudDispatchedFolder;
        // Canonical project path the Notes/Sessions HUD panes are keyed to. These
        // panes are per-PROJECT (not per-folder), so they must NOT follow the
        // worktree the way _hudDispatchedFolder does — a worktree path has no
        // notes and would render empty (and pollute project_note_tabs with an
        // auto-created empty "General" row). Resolved to the registered project
        // path at launch and only ever upgraded (never downgraded to a raw
        // worktree path) by the StatusLinePoll folder correction.
        private string _hudNotesProjectKey;
        // Project scope last pushed to the HUD Dashboard. Like _hudNotesProjectKey this
        // is UPGRADE-ONLY under the StatusLinePoll folder correction: a folder that fails
        // project resolution (unregistered dir) must not null out an established scope,
        // or the dashboard's Recent Project Activity feed falls back to an unfiltered
        // all-projects query (task e8c6b52f).
        private string _hudDashboardProjectId;

        // Track the last known working directory for session persistence
        private string _lastKnownDirectory;
        // The directory passed to StartTerminal — authoritative project path
        private string _startingWorkingDirectory;

        // FileSystemWatcher to detect project.json creation/changes
        private FileSystemWatcher _projectFileWatcher;
        private string _lastWatchedDirectory;

        // Custom user-defined title (overrides auto title from working directory)
        private string _customTitle;

        // Project name for display in tab title (e.g., "Alice - MultiTerminal")
        private string _projectName;

        // What this terminal is to its project, for the tab title only (task ad7f6721):
        // "Alice - MultiTerminal (PM)", "Nadia - CA Debugger (Helper)". Decided PER LAUNCH from the
        // launch arguments in StartTerminal via the shared TerminalRoles resolver — the same call that
        // decides the MULTITERMINAL_PROJECT_PM launch variable — and then held, so a later title rebuild
        // reprints the role instead of re-deriving it from whatever UI state happens to be current.
        //
        // "Per launch", not "once": StartTerminal reassigns it on every relaunch into this pane, which is
        // what makes "Launch as…" correctly DROP the suffix in step with the env var it also stops setting.
        //
        // Two paths rebuild the title: the CustomTitle setter, and the statusline poll (which repaints
        // because _projectName has just moved under it).
        //
        // Worth stating once: two earlier versions of this comment were false in opposite directions, and
        // each hid a bug for as long as it stood. Check this sentence against the callers before trusting it.
        private MultiTerminal.Terminal.TerminalRole _terminalRole = MultiTerminal.Terminal.TerminalRole.None;

        // The project this terminal was LAUNCHED on, kept so the role can be withdrawn when the agent
        // walks away from it (task ad7f6721, pipeline Run 1 — found independently by the debugger and
        // the cross-model adversary). The role is launch-scoped: MULTITERMINAL_PROJECT_PM is fixed in the
        // child process env at launch and no path rewrites it. _projectName is NOT launch-scoped — the
        // statusline poll re-resolves it from the agent's current folder. Composing a frozen role with a
        // moving project name is how a tab ends up reading "Alice - OtherProject (PM)" for a role that
        // was granted somewhere else entirely.
        //
        // Written by StartTerminal and by nothing else — which is exactly what _hudDashboardProjectId is
        // not, so that field could never have served here. See the note on the pair below.
        private string _launchProjectId;

        // The project the agent is in NOW, as the statusline poll last resolved it, and whether that
        // resolution actually RAN. Compared against _launchProjectId by TerminalRoles.ForDisplay to decide
        // whether the tab may still show "(PM)".
        //
        // These two travel together and are meaningless apart: a null id with _currentProjectKnown means
        // "positively outside every registered project" (withdraw the badge), and the same null WITHOUT it
        // means "the lookup could not run" (leave the badge alone). Collapsing those is what produced
        // "Alice - Scratch (PM)" — see the ForDisplay doc.
        //
        // Deliberately NOT _hudDashboardProjectId. That field is UPGRADE-ONLY because a HUD pane must never
        // be unscoped into a global all-projects feed by an unresolved folder (task e8c6b52f); this pair must
        // do the opposite and record a departure faithfully, or the badge outlives the project it belongs to.
        // The two rules have already diverged: on the first poll that resolves no match, _hudDashboardProjectId
        // keeps its previous id and _currentProjectId goes null.
        private string _currentProjectId;
        private bool _currentProjectKnown;

        // For session restore: working directory to use when starting terminal
        private string _pendingWorkingDirectory;

        // Track whether the terminal shell has been started
        private bool _isTerminalStarted;

        /// <summary>
        /// Gets or sets the pending working directory for session restore.
        /// Set this before the terminal is started during layout restoration.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string PendingWorkingDirectory
        {
            get => _pendingWorkingDirectory;
            set => _pendingWorkingDirectory = value;
        }

        /// <summary>
        /// Gets whether the terminal shell has been started.
        /// </summary>
        public bool IsTerminalStarted => _isTerminalStarted;

        // Tab header context menu
        private ContextMenuStrip _tabContextMenu;
        private TerminalTheme _currentTheme;

        // Terminal content context menu (for dismissing on click)
#pragma warning disable CA2213 // Borrowed reference — we track the currently-shown menu to Close() it; we do not own its lifecycle.
        private ContextMenuStrip _currentContextMenu;
#pragma warning restore CA2213

        /// <summary>
        /// Gets or sets a custom user-defined title for the tab.
        /// When set, this overrides the automatic title from the working directory.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string CustomTitle
        {
            get => _customTitle;
            set
            {
                _debugLogService?.Trace("TerminalDocument", $"#PROJ# [TerminalDocument.CustomTitle.set] Instance={InstanceId} DocId='{_docId}' old='{_customTitle}' new='{value}' _projectName='{_projectName}'");
                string oldTitle = _customTitle;
                _customTitle = value;
                // NOTE: cycle-7 removed the setter-side promotion of
                // _originalAgentName — restored sessionInfo.CustomTitle (set
                // here pre-launch) could otherwise lock a stale title as the
                // stable broker identity (codex-cross-model-adversary HIGH
                // Run 3). The promotion now happens only via the dedicated
                // PromoteOriginalAgentName method called from authoritative
                // identity sources: StartTerminal (live launch) and MainForm's
                // OnMcpTerminalRegistered (broker-confirmed registration).
                UpdateTabTitle();
                // Real rename while the statusline poll is live AND the stable identity is
                // not yet promoted (ab50355f): only then does the rename change
                // StatusLineIdentity (which falls back to the title pre-promotion). Bump the
                // identity generation so an in-flight tick drops its stale payload, and clear
                // the change-detection cache so the next tick redelivers from the new
                // identity's file. Once promoted, a tab rename is cosmetic and must NOT
                // disturb the poll (codex-adversary: display title is user-writable).
                if (_statusLineTimer != null
                    && string.IsNullOrEmpty(_originalAgentName)
                    && !string.IsNullOrEmpty(oldTitle)
                    && !string.IsNullOrEmpty(value)
                    && !oldTitle.Equals(value, StringComparison.OrdinalIgnoreCase))
                {
                    // Cache cleared BEFORE the gen bump — release-publication order (see PromoteOriginalAgentName).
                    _lastStatusLineContent = null;
                    System.Threading.Interlocked.Increment(ref _statusLineIdentityGen);
                    _debugLogService?.Info("TerminalDocument", $"Statusline poll re-pointed by rename '{oldTitle}' → '{value}' (Instance={InstanceId} DocId='{_docId}') — identity gen bumped, cache reset for redelivery (ab50355f)");
                }
                // Start polling for status line data once we know the terminal name
                StartStatusLinePolling();
            }
        }

        /// <summary>
        /// Promotes <paramref name="authoritativeAgentName"/> into
        /// <c>_originalAgentName</c> if it isn't already set. Called from
        /// authoritative identity sources only — <see cref="StartTerminal"/>
        /// (live launch with its terminalName parameter) and MainForm's
        /// <c>OnMcpTerminalRegistered</c> (broker-confirmed name). NOT called
        /// from the <see cref="CustomTitle"/> setter, because that setter is
        /// also reachable via session-restore (`doc.CustomTitle = sessionInfo.CustomTitle`)
        /// where the value is persisted UI state rather than a freshly-confirmed
        /// broker identity. First authoritative value wins; subsequent calls
        /// are no-ops so this preserves the cycle-5 stable-identity contract
        /// across tab renames AND late-arriving registrations.
        /// </summary>
        public void PromoteOriginalAgentName(string authoritativeAgentName)
        {
            if (string.IsNullOrEmpty(authoritativeAgentName)) return;
            // The "Unassigned" placeholder is a launch-time stand-in, not an identity
            // (ab50355f): promoting it would lock every placeholder-launched terminal to a
            // meaningless stable name — which made MainForm's 1:1 binding guard refuse the
            // LEGITIMATE placeholder→real-name relabel (the broker's designed rename flow,
            // MessageBroker.RegisterTerminal) and pinned the statusline poll to
            // mt-statusline-Unassigned-*. First REAL name wins instead.
            if (authoritativeAgentName.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.IsNullOrEmpty(_originalAgentName)) return;
            _originalAgentName = authoritativeAgentName;
            // Promotion can change StatusLineIdentity (placeholder/restored tabs were polling
            // under CustomTitle): clear the change-detection cache so the next tick redelivers
            // from the now-authoritative identity's file, THEN bump the generation so any
            // in-flight tick drops its payload (release-publication order: the state a fenced
            // reader may act on is written before the flag that admits it).
            _lastStatusLineContent = null;
            System.Threading.Interlocked.Increment(ref _statusLineIdentityGen);
            _debugLogService?.Trace("TerminalDocument.PromoteOriginalAgentName", $"DocId='{_docId}' set _originalAgentName='{authoritativeAgentName}'.");
        }

        /// <summary>
        /// Makes <paramref name="agentName"/> this pane's identity for the launch now running in it,
        /// replacing any earlier one (task 19a26090). Unlike <see cref="PromoteOriginalAgentName"/>
        /// this is not first-wins, so it may only be called by sources that speak for THIS launch:
        /// <see cref="StartTerminal"/>, and a registration that proved it is this pane's child by
        /// echoing its docId and launch nonce (<see cref="TerminalRegistrationBinder"/>).
        ///
        /// <para>First-wins was right within one launch and wrong across launches. A pane is reused —
        /// returned to the start screen and relaunched as another agent — and first-wins kept the
        /// previous agent's name forever, so the header read that agent's statusline file. The
        /// 2026-10-01 incident added a worse variant: a registration bound a pane to the wrong name,
        /// and that pane's own StartTerminal, which knew the right one, was silently ignored.</para>
        ///
        /// <para>A null, empty or "Unassigned" name clears the identity, so the real registration that
        /// follows a placeholder launch can promote into it instead of inheriting the last agent.</para>
        /// </summary>
        internal void AdoptLaunchIdentity(string agentName)
        {
            string next = string.IsNullOrEmpty(agentName) || TerminalRegistrationBinder.IsUnassigned(agentName)
                ? null
                : agentName;
            if (string.Equals(next, _originalAgentName, StringComparison.Ordinal)) return;

            string previous = _originalAgentName;
            _originalAgentName = next;
            // Same publication order as PromoteOriginalAgentName: cache cleared, then the generation
            // bumped, so an in-flight tick that read the previous identity's file drops its payload.
            _lastStatusLineContent = null;
            System.Threading.Interlocked.Increment(ref _statusLineIdentityGen);
            _debugLogService?.Info("TerminalDocument", $"DocId='{_docId}' launch identity '{previous ?? ""}' → '{next ?? ""}' (task 19a26090).");
        }

        /// <summary>
        /// The identity used for statusline file lookup: the broker-confirmed stable agent
        /// name once promoted, else the displayed title (restored tabs pre-promotion). Kept
        /// separate from <see cref="CustomTitle"/> so a cosmetic tab rename can never
        /// redirect statusline lookup to another agent's files (ab50355f codex-adversary),
        /// while unpromoted restored tabs still recover by their displayed identity
        /// (the d14048ef restore path).
        /// </summary>
        private string StatusLineIdentity =>
            !string.IsNullOrEmpty(_originalAgentName) ? _originalAgentName : _customTitle;

        /// <summary>
        /// The tab's displayed text: <c>Name - Project (Role)</c>, dropping each part that is absent, so a
        /// terminal with no project and no role still reads exactly as its name (task ad7f6721).
        ///
        /// <para>DISPLAY ONLY. It must never feed <see cref="CustomTitle"/> or <c>_originalAgentName</c>:
        /// those are the identity <c>MainForm</c> matches terminals by and the statusline reads files by
        /// (ab50355f). The role suffix takes the same display-only path the project name already took.</para>
        ///
        /// <para>The "Unassigned" placeholder (a project with no team lead) is dropped when there is a
        /// project to show, so the tab reads <c>Project</c> rather than <c>Unassigned - Project</c>
        /// (GH #26). With no project it stays, since it is then the only text the tab has.</para>
        ///
        /// <para>A no-lead project now launches under the project name itself ("TestB", "TestB-2", task
        /// 6a8d029f), so when the agent name IS that project identity the project part is dropped too:
        /// the tab reads <c>TestB-2</c>, not <c>TestB-2 - TestB</c>.</para>
        ///
        /// <para>Pure and static so the composition is testable without a WinForms document.</para>
        /// </summary>
        internal static string ComposeTabTitle(string agentName, string projectName, MultiTerminal.Terminal.TerminalRole role)
        {
            bool isPlaceholder = string.Equals(agentName, "Unassigned", StringComparison.OrdinalIgnoreCase);
            var title = string.IsNullOrEmpty(projectName)
                ? agentName
                : isPlaceholder
                    ? projectName
                    : MultiTerminal.Services.ProjectLaunchIdentity.IsProjectIdentity(agentName, projectName)
                        ? agentName
                        : $"{agentName} - {projectName}";

            return title + MultiTerminal.Terminal.TerminalRoles.TabSuffix(role);
        }

        /// <summary>
        /// Finds the terminal an agent NAME refers to: the doc whose broker-confirmed
        /// <see cref="OriginalAgentName"/> matches first (survives a cosmetic tab rename), else the doc
        /// whose <see cref="CustomTitle"/> matches (restored or not-yet-promoted terminals).
        ///
        /// <para>The displayed title (Text/TabText) is deliberately not an input. Since GH #26 a project
        /// with no team lead shows just "Proj", so an agent named like a project would match that
        /// placeholder tab, and chat injection would type into the wrong session (158d60ac). Before that,
        /// a renamed tab or a console title could match in the same way.</para>
        ///
        /// <para>Generic over the document so it is testable without constructing a WinForms terminal.</para>
        /// </summary>
        internal static T FindByIdentity<T>(IEnumerable<T> docs, string name, Func<T, string> originalAgentName, Func<T, string> customTitle)
            where T : class
        {
            if (string.IsNullOrEmpty(name) || docs == null) return null;
            var list = docs as IList<T> ?? docs.ToList();
            return list.FirstOrDefault(d => string.Equals(originalAgentName(d), name, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(d => string.Equals(customTitle(d), name, StringComparison.OrdinalIgnoreCase));
        }

        internal static TerminalDocument FindByIdentity(IEnumerable<TerminalDocument> docs, string name) =>
            FindByIdentity(docs, name, d => d.OriginalAgentName, d => d.CustomTitle);

        private void UpdateTabTitle()
        {
            if (!string.IsNullOrEmpty(_customTitle))
            {
                // ForDisplay, not _terminalRole: the role is launch-scoped but _projectName is not, so the
                // badge is withdrawn while the agent is somewhere other than the project it manages.
                var displayedRole = MultiTerminal.Terminal.TerminalRoles.ForDisplay(
                    _terminalRole, _launchProjectId, _currentProjectId, _currentProjectKnown);
                var title = ComposeTabTitle(_customTitle, _projectName, displayedRole);
                _debugLogService?.Trace("TerminalDocument", $"#PROJ# [TerminalDocument.UpdateTabTitle] Instance={InstanceId} DocId='{_docId}' setting Text/TabText='{title}' (customTitle='{_customTitle}' projectName='{_projectName}')");
                Text = title;
                TabText = title;
            }

            // Update status bar and task HUD when terminal name changes
            // Use BeginInvoke to ensure UI is ready
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() =>
                {
                    UpdateStatusBar();
                    UpdateTaskHudTerminalName();
                }));
            }
            else
            {
                UpdateStatusBar();
                UpdateTaskHudTerminalName();
            }
        }

        /// <summary>
        /// Updates the task HUD with the current terminal name.
        /// Handles two late-arrival scenarios:
        /// 1. Broker arrived first, name arrives now → call Initialize()
        /// 2. Name arrives first (or name changes after init) → call SetTerminalName()
        ///    SetTerminalName queues the name internally if broker not yet set.
        /// </summary>
        private void UpdateTaskHudTerminalName()
        {
            var taskHud = _hudTabContainer?.TaskHud;
            if (taskHud == null || string.IsNullOrEmpty(_customTitle)) return;

            _debugLogService?.Trace("TerminalDocument.UpdateTaskHudTerminalName", $"customTitle='{_customTitle}' IsBrokerInitialized={taskHud.IsBrokerInitialized} brokerSet={_messageBroker != null}");

            if (!taskHud.IsBrokerInitialized && _messageBroker != null)
            {
                // Broker is set on TerminalDocument but HUD has not been initialized yet.
                // This is the common late-name scenario: SetMessageBroker() was called first
                // (CustomTitle was null then), and now CustomTitle has arrived.
                taskHud.Initialize(_messageBroker, _customTitle);
            }
            else
            {
                // Either HUD is already initialized (update the name), or broker not yet set
                // (SetTerminalName will queue the name for when Initialize is called later).
                taskHud.SetTerminalName(_customTitle);
            }

            // The Plan graph resolves the active task by agent name, so it has to learn the
            // name on the same late-arrival path the Tasks HUD does — otherwise it would sit
            // permanently on "No active task" for any terminal that got its name after the
            // broker (which is the common case).
            _hudGraph?.SetTerminalName(_customTitle);
        }

        private void ShowRenameDialog()
        {
            using (var dialog = new RenameTabDialog(TabText))
            {
                if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dialog.NewName))
                {
                    CustomTitle = dialog.NewName;
                }
            }
        }

        public TerminalDocument()
        {
            InstanceId = ++_instanceCount;
            Text = $"Terminal {InstanceId}";
            TabText = Text;

            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            // Create status bar (shows above terminal)
            _statusBar = new TerminalStatusBarRenderer();
            // DIAGNOSTIC (task d14048ef): tag this renderer with its owning doc identity so statusline
            // traces can be matched to the visible instance vs a duplicate/ghost one.
            _statusBar.SetOwnerTag($"Inst{InstanceId}/Doc{_docId}");
            // Ticket c72ec2af: a saved height too short for the GitHub row grows to fit it. This pane
            // only, and not saved: the saved height changes only when the Owner drags the splitter.
            _statusBar.NeededHeightReported += (s, needed) =>
            {
                if (_statusBar == null || _statusBar.IsDisposed) return;
                if (Services.StatusBarFit.GrowTo(_statusBar.Height, needed) is int grow)
                    _statusBar.Height = grow;
            };
            _statusBar.Ready += (s, e) =>
            {
                // Only update status bar if we have a name and broker set
                // Otherwise wait for SetMessageBroker() or StartTerminal() to call it
                if (!string.IsNullOrEmpty(CustomTitle) && _messageBroker != null)
                {
                    UpdateStatusBar();
                }

                // Push current remoteMode state so the Input pill reflects reality on load
                if (_messageBroker != null)
                {
                    _statusBar.SetRemoteMode(_messageBroker.IsRemoteMode);
                }

                // Re-deliver the statusline (folder + model/git/context rows) now that the WebView is
                // confirmed ready. Rows 2-3 start hidden and only un-hide when a `statusline:` message
                // is processed. The renderer now REPLAYS its last-known statusline on ready and the
                // poll re-delivers until JS acks the render (task d14048ef), so this is belt-and-
                // suspenders: clear the change-detection cache so the next tick re-delivers, then make
                // sure a tick actually happens.
                _lastStatusLineContent = null;
                _lastSharedQuotaContent = null;

                // Fire a poll immediately rather than waiting up to ~2s. If the timer was never
                // started — Ready beat the CustomTitle setter that starts polling, a real ordering on
                // fresh launches that left the old code's Change() a no-op (the timer-null gap behind
                // the random missing bands) — start it now. Guarded because Change() throws if the
                // timer raced a Dispose during teardown.
                if (_statusLineTimer != null)
                {
                    try { _statusLineTimer.Change(0, 2000); } catch { /* timer disposed during teardown */ }
                }
                else if (!string.IsNullOrEmpty(CustomTitle))
                {
                    StartStatusLinePolling();
                }
            };
            _statusBar.HomeRequested += (s, e) => ReturnToStartScreen();
            _statusBar.ProjectSettingsRequested += (s, e) =>
            {
                if (!string.IsNullOrEmpty(SettingsProjectId))
                    ProjectSettingsRequested?.Invoke(this, SettingsProjectId);
            };
            _statusBar.GitHubOpenRequested += (s, request) =>
            {
                if (!string.IsNullOrEmpty(SettingsProjectId))
                    GitHubLinkRequested?.Invoke(this, new GitHubLinkRequestedEventArgs(SettingsProjectId, request.Target, request.Repo));
            };
            _statusBar.OpenFolderRequested += OnOpenFolderRequested;
            _statusBar.HudToggleRequested += (s, e) =>
            {
                ToggleHud();
                _statusBar.SetHudToggleState(IsHudVisible);
            };

            // Create terminal control
            _terminal = new TerminalControl
            {
                Dock = DockStyle.Fill
            };

            // Subscribe to terminal events
            _terminal.TitleChanged += OnTerminalTitleChanged;
            _terminal.ProcessExited += OnTerminalProcessExited;
            _terminal.ContextMenuRequested += OnTerminalContextMenuRequested;
            _terminal.ContextMenuDismissRequested += OnTerminalContextMenuDismissRequested;
            _terminal.ReturnToStartScreenRequested += OnTerminalReturnToStartScreenRequested;
            _terminal.Ready += (s, e) => TerminalReady?.Invoke(this, EventArgs.Empty);
            _terminal.StartFailed += OnTerminalStartFailed;
            _terminal.RendererReady += (s, e) => RendererReady?.Invoke(this, EventArgs.Empty);
            _terminal.ClaudeCodeDetected += (s, e) => ClaudeCodeDetected?.Invoke(this, EventArgs.Empty);
            _terminal.TerminalClicked += (s, args) =>
            {
                // Close any open context menu
                _currentContextMenu?.Close();

                // VS2015 theme uses IsActiveDocumentPane (not IsActivated) for tab colors.
                // WebView2 doesn't report focus through native Win32 handles, so
                // DockPanelSuite's FocusManager never updates IsActiveDocumentPane.
                // We must use reflection to directly call the internal method.
                if (this.Pane != null && this.DockPanel != null)
                {
                    var setMethod = typeof(DockPane)
                        .GetMethod("SetIsActiveDocumentPane", BindingFlags.NonPublic | BindingFlags.Instance);

                    if (setMethod != null)
                    {
                        // Deactivate all other document panes
                        foreach (var pane in this.DockPanel.Panes)
                        {
                            if (pane != this.Pane && pane.IsActiveDocumentPane)
                            {
                                setMethod.Invoke(pane, new object[] { false });
                            }
                        }
                        // Activate this pane as the active document pane
                        setMethod.Invoke(this.Pane, new object[] { true });
                    }

                    // Also set this as the ActiveDocument so features like
                    // Recent Folders know which terminal to target
                    this.Activate();
                }
            };

            // Create embedded agent panel (right side of terminal)
            _embeddedAgentPanel = new EmbeddedAgentPanel();

            // Create task HUD (shows active task checklist, hidden until task found)
            var taskHudRenderer = new TaskHudRenderer
            {
                Visible = false,
                Dock = DockStyle.Fill
            };

            // Wrap TaskHudRenderer in HudTabContainer (supports browser tabs alongside HUD)
            _hudTabContainer = new HudTabContainer(taskHudRenderer)
            {
                Dock = DockStyle.Fill
            };

            // Add permanent HUD tabs (Tasks is already tab 0). The dashboard pane is
            // titled "Activities" (Owner request d788da4b) - its tab ID stays
            // "__dashboard__" so SwitchToTabById deep-links keep working.
            // Both session-reading tabs belong to THIS terminal, so they read under the profile this
            // pane was launched under (ticket c8ee0eec item 33). A live closure, not a value: the
            // profile is set at each launch, long after these tabs are built.
            _hudDashboard = new HudDashboardRenderer();
            _hudDashboard.SetPaneProfileSource(() => LaunchClaudeProfile);
            _hudTabContainer.AddPermanentTab("__dashboard__", "\u26a1 Activities", _hudDashboard);

            _hudNotes = new HudNotesRenderer();
            _hudTabContainer.AddPermanentTab("__notes__", "\ud83d\udcdd Notes", _hudNotes);

            _hudKnowledge = new HudKnowledgeRenderer();
            _hudTabContainer.AddPermanentTab("__knowledge__", "\ud83d\udcda Knowledge", _hudKnowledge);

            _hudSessions = new HudSessionsRenderer();
            _hudSessions.SetPaneProfileSource(() => LaunchClaudeProfile);
            _hudTabContainer.AddPermanentTab("__sessions__", "\ud83d\udd52 Sessions", _hudSessions);

            // \ud83d\udd00 Git \u2014 per-project read-only git tab. Lives after Tasks per the
            // design lock so it's adjacent to the workflow ("pick task \u2192 see its
            // impact in git"). Backed by GitRepoService via the broker's
            // GitRepoManager DI; multi-repo aware (no-remote vs has-remote
            // header variants), with empty-states for worktree/submodule and
            // not-a-repo cases.
            _hudGit = new HudGitRenderer();
            _hudTabContainer.AddPermanentTab("__git__", "\ud83d\udd00 Git", _hudGit);

            // \ud83d\udd17 Plan \u2014 the active task's checklist as a dependency graph, with a
            // plain-language explanation of each step on hover (task 60665c6c). Sits next
            // to Tasks because it answers a question about the SAME thing the Tasks tab
            // shows: Tasks is the list you work, Plan is the shape you review.
            _hudGraph = new HudGraphRenderer();
            _hudTabContainer.AddPermanentTab("__graph__", "\ud83d\udd17 Plan", _hudGraph);

            // Set desired tab order: Tasks, Plan, Git, Activities, Notes, Knowledge, Sessions
            // (Owner request d788da4b for the original order). ReorderPermanentTabs also makes
            // the FIRST tab the startup-active tab, so Tasks is the default view.
            _hudTabContainer.ReorderPermanentTabs("__tasks__", "__graph__", "__git__", "__dashboard__", "__notes__", "__knowledge__", "__sessions__");

            // Fire event when the user Ctrl+wheels ANY HUD tab (for per-tab persistence + propagation).
            // This replaces a subscription to taskHudRenderer.ZoomChanged alone — which was the entire
            // save path before task 0d72698a, and the reason only the Tasks tab remembered its zoom.
            // The container reports every tab, tagged with the tab's persistence key.
            _hudTabContainer.TabZoomChanged += (s, e) => { HudTabZoomChanged?.Invoke(this, e); };

            // Create SplitContainer: terminal (top, 75%) | task HUD (bottom, 25%)
            // Task HUD only spans terminal width, not the agent panel
            _terminalHudSplitter = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal, // top/bottom split
                FixedPanel = FixedPanel.Panel2, // task HUD keeps fixed size on resize
                BorderStyle = BorderStyle.None,
                SplitterWidth = 6,
                BackColor = Color.FromArgb(80, 80, 110),
                Panel1MinSize = 100,
                Panel2MinSize = 80
            };

            _terminalHudSplitter.Panel1.Controls.Add(_terminal);
            _terminalHudSplitter.Panel2.Controls.Add(_hudTabContainer);

            // HUD is always visible — Panel2 never collapses
            _terminalHudSplitter.Panel2Collapsed = false;

            // Apply saved HUD split ratio once the splitter has a valid height.
            _terminalHudSplitter.SizeChanged += OnHudSplitterSizeChanged;

            // Handle HUD visibility requests. The HUD is always-on now, so we
            // only use this to apply the splitter ratio when first shown.
            _hudTabContainer.VisibilityRequested += (s, show) =>
            {
                // HUD is always visible — ignore hide requests.
                // Only process show requests to ensure splitter ratio is applied.
                if (!show) return;

                double ratioToApply = _hudSplitRatio;
                _debugLogService?.Trace("HUD-DEBUG", $"VisibilityRequested: show={show}, ratioToApply={ratioToApply:F4}, suppress={_suppressSplitterEvents}, initialApplied={_initialHudSplitApplied}");

                _suppressSplitterEvents = true;

                if (_terminalHudSplitter.Height > 0 && IsHandleCreated)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _debugLogService?.Trace("HUD-DEBUG", $"VisibilityRequested BeginInvoke: suppress={_suppressSplitterEvents}, ratioToApply={ratioToApply:F4}, currentRatio={_hudSplitRatio:F4}, height={_terminalHudSplitter.Height}, dist={_terminalHudSplitter.SplitterDistance}");
                        try
                        {
                            int maxDistance = _terminalHudSplitter.Height - _terminalHudSplitter.Panel2MinSize;
                            int distance = (int)(_terminalHudSplitter.Height * ratioToApply);
                            // Clamp to respect Panel2MinSize
                            if (distance > maxDistance)
                                distance = maxDistance;
                            if (distance > _terminalHudSplitter.Panel1MinSize)
                                _terminalHudSplitter.SplitterDistance = distance;
                            // Restore in case stray events slipped through
                            _hudSplitRatio = ratioToApply;
                            _debugLogService?.Trace("HUD-DEBUG", $"VisibilityRequested BeginInvoke DONE: distance={distance}, maxDist={maxDistance}, clearing suppress");
                        }
                        catch { /* bounds during layout */ }
                        finally
                        {
                            _suppressSplitterEvents = false;

                            // Hook SplitterMoved AFTER the ratio is applied and suppress is cleared.
                            // Must be inside BeginInvoke so the layout pass is complete and
                            // no spurious SplitterMoved events can fire with bogus distances.
                            if (!_initialHudSplitApplied)
                            {
                                _initialHudSplitApplied = true;
                                _terminalHudSplitter.SplitterMoved += OnHudSplitterMoved;
                            }
                        }
                    }));
                }
                else
                {
                    _suppressSplitterEvents = false;
                }
            };

            // Create SplitContainer: terminal+hud (left, 75%) | agent panel (right, 25%)
            // Panel2MinSize is set in OnSplitterSizeChanged once the control has a valid width,
            // because setting it here (400px) exceeds the default ~150px width and throws.
            _terminalAgentSplitter = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical, // left/right split
                FixedPanel = FixedPanel.Panel2, // agent panel keeps fixed size on resize
                BorderStyle = BorderStyle.None,
                SplitterWidth = 6,
                BackColor = Color.FromArgb(80, 80, 110),
                Panel1MinSize = 100,
                Panel2MinSize = 25
            };

            _terminalAgentSplitter.Panel1.Controls.Add(_terminalHudSplitter);
            _terminalAgentSplitter.Panel2.Controls.Add(_embeddedAgentPanel);

            // Hide agent panel until an agent is spawned (same pattern as task HUD)
            _terminalAgentSplitter.Panel2Collapsed = true;

            _embeddedAgentPanel.VisibilityRequested += (s, show) =>
            {
                // INVARIANT: Panel2 must be collapsed when AgentSlotCount == 0.
                // Always verify slot count — don't trust the 'show' parameter alone,
                // because event races can fire show=true after slots were removed.
                int slotCount = _embeddedAgentPanel.AgentSlotCount;
                bool shouldShow = show && slotCount > 0;

                bool alreadyCollapsed = _terminalAgentSplitter.Panel2Collapsed;
                if (shouldShow && !alreadyCollapsed) return; // already showing
                if (!shouldShow && alreadyCollapsed) return;  // already hidden

                try
                {
                    _suppressSplitterEvents = true;
                    _terminalAgentSplitter.Panel2Collapsed = !shouldShow;
                }
                finally { _suppressSplitterEvents = false; }

                if (shouldShow && _terminalAgentSplitter.Width > 0 && IsHandleCreated)
                {
                    BeginInvoke((Action)(() =>
                    {
                        try
                        {
                            _suppressSplitterEvents = true;
                            int distance = (int)(_terminalAgentSplitter.Width * _agentSplitRatio);
                            if (distance > _terminalAgentSplitter.Panel1MinSize &&
                                distance < _terminalAgentSplitter.Width - _terminalAgentSplitter.Panel2MinSize)
                            {
                                _terminalAgentSplitter.SplitterDistance = distance;
                            }
                        }
                        catch { /* WinForms sizing edge case -- safe to ignore */ }
                        finally { _suppressSplitterEvents = false; }
                    }));
                }

                // Deferred safety check: verify collapsed state is still correct after
                // WinForms finishes its layout pass. Catches races where another event
                // toggles visibility between now and the next message pump cycle.
                if (IsHandleCreated)
                {
                    BeginInvoke((Action)(() => EnforceAgentPanelInvariant()));
                }
            };

            // Set the saved split ratio once the splitter has a valid width.
            // SplitterMoved is hooked AFTER the initial ratio is applied (in OnSplitterSizeChanged)
            // to prevent WinForms layout events from overwriting the saved ratio during init.
            _terminalAgentSplitter.SizeChanged += OnSplitterSizeChanged;

            // Periodic sanity check: enforce Panel2 collapsed state matches actual slot count.
            // This is the backstop that makes all event races harmless — even if every
            // event handler misses, this timer catches stale panels within 2 seconds.
            _agentPanelSanityTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _agentPanelSanityTimer.Tick += (s, e) => EnforceAgentPanelInvariant();
            _agentPanelSanityTimer.Start();

            // Splitter handle between status bar and terminal area
            _statusBarSplitter = new Splitter
            {
                Dock = DockStyle.Top,
                Height = 6,
                Cursor = Cursors.HSplit,
                BackColor = Color.FromArgb(50, 50, 70),
                MinSize = 60,    // min status bar height
                MinExtra = 200   // min remaining space for terminal
            };
            _statusBarSplitter.SplitterMoved += OnStatusBarSplitterMoved;

            // Drop zone: native WinForms panel below the status bar for reliable
            // kanban drag-and-drop. WebView2 surfaces intercept WinForms drag events,
            // so we use a dedicated native panel instead of document-level AllowDrop.
            _dropZoneLabel = new Label
            {
                Text = "\u2193 Drop task here",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
                ForeColor = Color.FromArgb(140, 140, 160),
                BackColor = Color.Transparent,
                Cursor = Cursors.Default
            };
            _dropZone = new Panel
            {
                Dock = DockStyle.Top,
                Height = 26,
                BackColor = Color.FromArgb(35, 35, 50),
                Padding = new Padding(0),
                AllowDrop = true
            };
            _speakerButton = new Button
            {
                Dock = DockStyle.Right,
                Width = 34,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Emoji", 9f),
                BackColor = Color.Transparent,
                TabStop = false,
                Cursor = Cursors.Hand,
                AccessibleName = "Speak replies"
            };
            _speakerButton.FlatAppearance.BorderSize = 0;
            _speakerButton.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right) SpeakerMenuRequested?.Invoke(this, e.Location);
            };
            _speakerButton.MouseEnter += (s, e) => SpeakerHovered?.Invoke(this, EventArgs.Empty);
            _speakerButton.Click += (s, e) =>
            {
                SpeakerClicked?.Invoke(this, EventArgs.Empty);
                FocusTerminal(); // a focused button would swallow the next keys
            };
            _speakerToolTip = new ToolTip();
            ShowSpeakerState();

            // The label fills what the button leaves, so it is added first.
            _dropZone.Controls.Add(_dropZoneLabel);
            _dropZone.Controls.Add(_speakerButton);
            _dropZoneLabel.AllowDrop = true;
            _dropZoneLabel.DragEnter += OnTaskDragEnter;
            _dropZoneLabel.DragOver += OnTaskDragOver;
            _dropZoneLabel.DragLeave += OnTaskDragLeave;
            _dropZoneLabel.DragDrop += OnTaskDragDrop;
            _dropZone.DragEnter += OnTaskDragEnter;
            _dropZone.DragOver += OnTaskDragOver;
            _dropZone.DragLeave += OnTaskDragLeave;
            _dropZone.DragDrop += OnTaskDragDrop;

            // Layout order: _terminalAgentSplitter (Fill) | _dropZone (Top) | _statusBarSplitter (Top) | _statusBar (Top)
            Controls.Add(_terminalAgentSplitter);
            Controls.Add(_dropZone);
            Controls.Add(_statusBarSplitter);
            Controls.Add(_statusBar);

            // Start screen: overlays the full client area, shown before terminal starts
            _startScreen = new StartScreenControl
            {
                Dock = DockStyle.Fill,
                Visible = true // Visible by default on new tabs
            };
            _startScreen.ProjectLaunched += (s, e) => ProjectLaunched?.Invoke(this, e);
            _startScreen.OpenPowerShellRequested += (s, e) => StartScreenOpenPowerShellRequested?.Invoke(this, e);
            _startScreen.NewProjectRequested += (s, e) => StartScreenNewProjectRequested?.Invoke(this, e);
            _startScreen.JustClaudeRequested += (s, e) => StartScreenJustClaudeRequested?.Invoke(this, e);
            _startScreen.LaunchMonitorRequested += (s, e) => StartScreenLaunchMonitorRequested?.Invoke(this, e);
            _startScreen.ProjectDeleteRequested += (s, id) => StartScreenProjectDeleteRequested?.Invoke(this, id);
            _startScreen.ProjectSettingsRequested += (s, id) => ProjectSettingsRequested?.Invoke(this, id);
            Controls.Add(_startScreen);
            _startScreen.BringToFront();
            _isStartScreenVisible = true;

            // Configure dock behavior
            DockAreas = DockAreas.Document | DockAreas.Float;
            CloseButton = true;
            CloseButtonVisible = true;
            ShowHint = DockState.Document;

            // Reserve space for focus border (always 2px padding; OnPaint draws it)
            Padding = new Padding(2);
            BackColor = Color.FromArgb(30, 30, 30); // placeholder until SetTheme applies the theme
            ResizeRedraw = true;

            // Tabs show icons (task 51a8a17b): a blank one until the agent needs the Owner.
            Icon = Services.PaneAttention.TabIcon(Services.PaneAttentionLevel.None, true);

            // Initialize tab header context menu
            InitializeTabContextMenu();

            ResumeLayout(false);
            PerformLayout();
        }

        private bool _initialSplitApplied;
        private bool _initialHudSplitApplied;

        /// <summary>
        /// Sets the saved splitter ratio once the container has a valid width.
        /// </summary>
        private void OnSplitterSizeChanged(object sender, EventArgs e)
        {
            if (_initialSplitApplied) return;
            if (_terminalAgentSplitter.Width <= 0) return;

            bool prevSuppress = _suppressSplitterEvents;
            try
            {
                _suppressSplitterEvents = true;
                // Apply the real Panel2MinSize now that the control has a valid width
                // (can't set 400 at construction time when default width is ~150)
                if (_terminalAgentSplitter.Width > 506)
                    _terminalAgentSplitter.Panel2MinSize = 400;
                int distance = (int)(_terminalAgentSplitter.Width * _agentSplitRatio);
                if (distance > _terminalAgentSplitter.Panel1MinSize &&
                    distance < _terminalAgentSplitter.Width - _terminalAgentSplitter.Panel2MinSize)
                {
                    _terminalAgentSplitter.SplitterDistance = distance;
                    _initialSplitApplied = true;
                    // Now safe to listen for user-initiated splitter drags
                    _terminalAgentSplitter.SplitterMoved += OnAgentSplitterMoved;
                }
            }
            catch
            {
                // Ignore if splitter distance is out of bounds during layout
            }
            finally { _suppressSplitterEvents = prevSuppress; }
        }

        /// <summary>
        /// Applies the saved HUD splitter ratio once the container has a valid height.
        /// Mirrors OnSplitterSizeChanged for the agent panel. Now that the HUD is always
        /// visible (Panel2 never collapses), VisibilityRequested may not fire on startup,
        /// so we need this to apply the persisted height.
        /// </summary>
        private void OnHudSplitterSizeChanged(object sender, EventArgs e)
        {
            if (_initialHudSplitApplied) return;
            if (_terminalHudSplitter == null || _terminalHudSplitter.Height <= 0) return;

            bool prevSuppress = _suppressSplitterEvents;
            try
            {
                _suppressSplitterEvents = true;
                int maxDistance = _terminalHudSplitter.Height - _terminalHudSplitter.Panel2MinSize;
                int distance = (int)(_terminalHudSplitter.Height * _hudSplitRatio);

                // Whether the saved ratio FITS at the current height. Load-bearing twice below, so
                // it is named rather than re-derived.
                //
                // `>=`, NOT `>`. Equality is the at-the-ceiling case and must count as clamped:
                // maxDistance is Height - Panel2MinSize, which is SplitterWidth (6px) ABOVE the
                // real WinForms ceiling of Height - Panel2MinSize - SplitterWidth, so a distance
                // equal to maxDistance is silently clamped down by WinForms and lands Panel2 on
                // exactly its 80px minimum. Treating that as a fit would latch at the ceiling.
                // With `>=` the latch condition is IDENTICAL to the original's `distance <
                // maxDistance`; with `>` it was a strict superset, and the extra member was
                // precisely the case that reproduced the bug this guard exists to prevent.
                bool clamped = distance >= maxDistance;
                if (clamped)
                    distance = maxDistance;

                // This used to read `> Panel1MinSize && distance < Height - Panel2MinSize`, the
                // second half being maxDistance written out. That test is NOT dead in general — it
                // is true whenever the ratio fits. It is guaranteed false only in the CLAMPED case,
                // and there it was doing two jobs at once:
                //   (a) discarding the restore, which was the bug: a ratio too large for the
                //       current height restored nothing at all; and
                //   (b) withholding the latch, which was CORRECT and load-bearing. This handler is
                //       a retry loop — it runs on every SizeChanged until the latch closes it — so
                //       leaving the latch open is how a restore attempted mid-dock eventually lands
                //       at the real height.
                // Deleting the comparison outright kept (a) and destroyed (b): the handler latched
                // on a clamped restore taken at a transient docking height, the early return above
                // then blocked the correct restore at the final height, and FixedPanel.Panel2 held
                // the HUD at its 80px minimum from there on — after which the subscription below
                // persisted that bogus ratio and MainForm broadcast it to every other terminal.
                // So: apply the clamped value (fixes (a)), but latch and subscribe only on a fit
                // that needed no clamping (preserves (b)).
                //
                // Relative to the original, precisely: this APPLIES in strictly more cases (it also
                // applies the clamped value, which the original discarded) and LATCHES in exactly
                // the same cases (`distance < maxDistance`). The earlier phrasing here claimed
                // "strictly better at every height" while the predicate used `>`, which latched in
                // one case more than the original — at the ceiling — and that extra case
                // reproduced the very bug being fixed. Keep the two properties stated separately;
                // collapsing them into one claim is how that slipped through.
                // Setting distance == maxDistance is safe — WinForms silently clamps
                // SplitterDistance to the true ceiling rather than throwing (measured).
                if (distance > _terminalHudSplitter.Panel1MinSize)
                {
                    _terminalHudSplitter.SplitterDistance = distance;

                    if (!clamped)
                    {
                        _initialHudSplitApplied = true;
                        _terminalHudSplitter.SplitterMoved += OnHudSplitterMoved;
                    }
                }
            }
            catch { }
            finally { _suppressSplitterEvents = prevSuppress; }
        }

        /// <summary>
        /// Enforces the invariant: Panel2 collapsed iff AgentSlotCount == 0.
        /// Called from deferred checks and the periodic sanity timer.
        /// Safe to call at any time — idempotent and suppresses splitter events.
        /// </summary>
        private void EnforceAgentPanelInvariant()
        {
            if (_isDisposing || _terminalAgentSplitter == null || _embeddedAgentPanel == null) return;

            bool shouldBeCollapsed = _embeddedAgentPanel.AgentSlotCount == 0;
            bool isCollapsed = _terminalAgentSplitter.Panel2Collapsed;

            if (shouldBeCollapsed != isCollapsed)
            {
                bool prevSuppress = _suppressSplitterEvents;
                try
                {
                    _suppressSplitterEvents = true;
                    _terminalAgentSplitter.Panel2Collapsed = shouldBeCollapsed;
                }
                catch { }
                finally { _suppressSplitterEvents = prevSuppress; }
            }
        }

        /// <summary>
        /// Fires when the user drags the agent panel splitter.
        /// </summary>
        private void OnAgentSplitterMoved(object sender, SplitterEventArgs e)
        {
            if (_suppressSplitterEvents || _isDisposing) return;
            if (_terminalAgentSplitter == null || _terminalAgentSplitter.Panel2Collapsed) return;
            if (_terminalAgentSplitter.Width <= 0) return;
            double ratio = (double)_terminalAgentSplitter.SplitterDistance / _terminalAgentSplitter.Width;
            _agentSplitRatio = ratio;
            AgentSplitRatioChanged?.Invoke(this, ratio);
        }

        /// <summary>
        /// Fires when the user drags the HUD splitter.
        /// </summary>
        private void OnHudSplitterMoved(object sender, SplitterEventArgs e)
        {
            _debugLogService?.Trace("HUD-DEBUG", $"OnHudSplitterMoved: suppress={_suppressSplitterEvents}, collapsed={_terminalHudSplitter?.Panel2Collapsed}, height={_terminalHudSplitter?.Height}, dist={_terminalHudSplitter?.SplitterDistance}, caller={new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.GetMethod()?.Name}");
            if (_suppressSplitterEvents || _isDisposing) return;
            if (_terminalHudSplitter == null || _terminalHudSplitter.Panel2Collapsed) return;
            if (_terminalHudSplitter.Height <= 0) return;
            double ratio = (double)_terminalHudSplitter.SplitterDistance / _terminalHudSplitter.Height;
            _debugLogService?.Trace("HUD-DEBUG", $"OnHudSplitterMoved SAVING ratio={ratio:F4} (dist={_terminalHudSplitter.SplitterDistance}, height={_terminalHudSplitter.Height})");
            _hudSplitRatio = ratio;
            HudSplitRatioChanged?.Invoke(this, ratio);
        }

        /// <summary>
        /// Fires when the user drags the status bar splitter.
        /// </summary>
        private void OnStatusBarSplitterMoved(object sender, SplitterEventArgs e)
        {
            if (_statusBar == null) return;
            int height = _statusBar.Height;
            if (height > 0)
            {
                StatusBarHeightChanged?.Invoke(this, height);
            }
        }

        /// <summary>
        /// Applies a saved status bar height.
        /// </summary>
        public void ApplyStatusBarHeight(int height)
        {
            if (_statusBar != null && height > 0)
            {
                _statusBar.Height = height;
            }
        }

        private void InitializeTabContextMenu()
        {
            _tabContextMenu = new ContextMenuStrip();

            // Home — stop terminal and show start screen
            var homeItem = new ToolStripMenuItem("Home");
            homeItem.Click += (s, args) => ReturnToStartScreen();
            _tabContextMenu.Items.Add(homeItem);

            _tabContextMenu.Items.Add(new ToolStripSeparator());

            // Close
            var closeItem = new ToolStripMenuItem("Close");
            closeItem.Click += (s, args) => this.Close();
            _tabContextMenu.Items.Add(closeItem);

            // Close All Tabs
            var closeAllItem = new ToolStripMenuItem("Close All Tabs");
            closeAllItem.Click += (s, args) => CloseAllTabs();
            _tabContextMenu.Items.Add(closeAllItem);

            // Close all but this
            var closeOthersItem = new ToolStripMenuItem("Close all but this");
            closeOthersItem.Click += (s, args) => CloseAllButThis();
            _tabContextMenu.Items.Add(closeOthersItem);

            _tabContextMenu.Items.Add(new ToolStripSeparator());

            // Copy file path/name
            var copyPathItem = new ToolStripMenuItem("Copy file path/name");
            copyPathItem.Click += (s, args) => CopyPathToClipboard();
            _tabContextMenu.Items.Add(copyPathItem);

            // Open Containing Folder
            var openFolderItem = new ToolStripMenuItem("Open Containing Folder");
            openFolderItem.Click += (s, args) => OpenContainingFolder();
            _tabContextMenu.Items.Add(openFolderItem);

            // Note: Don't use TabPageContextMenuStrip in .NET 8 due to DockPanelSuite compatibility issues
            // The context menu will be shown manually via DockPanel events if needed
        }

        private void CloseAllTabs()
        {
            if (DockPanel == null) return;

            CloseBatch(TerminalsInMyWindow());
        }

        private void CloseAllButThis()
        {
            if (DockPanel == null) return;

            CloseBatch(TerminalsInMyWindow()
                .Where(doc => doc != this)
                .ToList());
        }

        /// <summary>
        /// The terminals in the window this tab is in, which is what Close All Tabs and Close all but
        /// this mean (GH #74): the docked ones for a tab in the main window, as before, and that floating
        /// window's own for a tab in a floating window, the way a browser's tab menu works.
        /// </summary>
        private List<TerminalDocument> TerminalsInMyWindow()
        {
            var floatWindow = DockState == DockState.Float ? Pane?.FloatWindow : null;
            if (floatWindow == null)
                return DockPanel.Documents.OfType<TerminalDocument>().ToList();

            return floatWindow.NestedPanes
                .SelectMany(pane => pane.Contents)
                .OfType<TerminalDocument>()
                .Where(doc => doc.DockState == DockState.Float)
                .ToList();
        }

        private void CloseBatch(List<TerminalDocument> docsToClose)
        {
            var handler = BatchCloseRequested;
            if (handler != null)
            {
                handler(this, new PaneBatchCloseRequestedEventArgs(docsToClose));
                return;
            }

            foreach (var doc in docsToClose)
            {
                doc.Close();
            }
        }

        private void CopyPathToClipboard()
        {
            string path = GetWorkingDirectory();
            if (!string.IsNullOrEmpty(path))
            {
                Clipboard.SetText(path);
            }
        }

        private void OpenContainingFolder()
        {
            string path = GetWorkingDirectory();
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            {
                Process.Start("explorer.exe", path);
            }
        }

        /// <summary>
        /// Starts the terminal with an optional working directory and pre-registered name.
        /// </summary>
        /// <param name="workingDirectory">Initial working directory</param>
        /// <param name="terminalName">Pre-registered terminal name for MCP (null if not pre-registered)</param>
        /// <param name="autoRunCommand">Command to run automatically after shell starts (e.g., "claude -r session_id")</param>
        /// <param name="projectId">Project ID for context injection (sets MULTITERMINAL_PROJECT_ID env var)</param>
        /// <param name="isTeamLead">Whether this terminal is a team lead (sets MULTITERMINAL_TEAM_LEAD env var)</param>
        /// <param name="gatewayProfile">MCP Gateway profile name (sets MCP_GATEWAY_PROFILE env var)</param>
        /// <param name="taskWorktreePath">Per-task worktree path resolved from the active task (sets MULTITERMINAL_TASK_WORKTREE env var). Empty when no task worktree is in play.</param>
        /// <param name="quietStartProjectId">The project whose Quiet start setting applies when <paramref name="projectId"/> is null (GitHub #34). Used by "Launch as...", which is not a project launch and must not get a project's role or env, but still opens in a quiet project. Ignored when projectId is set.</param>
        /// <param name="claudeProfile">The Claude Code config profile this launch runs under (ticket c8ee0eec), already resolved with <see cref="ClaudeProfileResolver"/>. Null means Default.</param>
        /// <param name="resumeSessionId">The Claude session this launch resumes (task ec2ed636), reserved for the pane from the first instant; null for a new session.</param>
        /// <param name="launchKind">The <see cref="PaneLaunchKind"/> of this launch, for the launch record, when the caller knows it (pipeline Run 1, task 7d20e94c). Null derives it from <paramref name="autoRunCommand"/>.</param>
        /// <param name="launchQuietStart">Quiet start whatever the project says ("Just Claude", ticket ae3d0193). A helper is still never quiet.</param>
        /// <param name="subagentModel">The model for CLAUDE_CODE_SUBAGENT_MODEL (ticket b0d2f090), from <see cref="MultiTerminal.Services.ClaudeModelLaunchPolicy"/>; null sets none. Reset on every launch.</param>
        /// <param name="purpose">What this launch is FOR when project and spawner do not say it: Home's "Launch Monitor" (task a54d93bd). Normal for every other launch.</param>
        public void StartTerminal(string workingDirectory = null, string terminalName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, string taskWorktreePath = null, string quietStartProjectId = null, MultiTerminal.Models.ClaudeProfile claudeProfile = null, string resumeSessionId = null, string launchKind = null, bool launchQuietStart = false, string subagentModel = null, MultiTerminal.Terminal.TerminalLaunchKind purpose = MultiTerminal.Terminal.TerminalLaunchKind.Normal)
        {
            // Per launch, like the role below: a reused pane must not keep the last launch's profile.
            _launchClaudeProfile = new MultiTerminal.Services.ClaudePaneProfile(
                claudeProfile == null || claudeProfile.IsDefault ? null : claudeProfile.Name);
            ShowClaudeProfileInHeader();
            _debugLogService?.Info("TerminalDocument.StartTerminal", $"===== START =====");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"workingDirectory: '{workingDirectory ?? "null"}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"terminalName: '{terminalName ?? "null"}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"autoRunCommand: '{autoRunCommand ?? "null"}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"spawnerName: '{spawnerName ?? "null"}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"projectId: '{projectId ?? "null"}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"isTeamLead: '{isTeamLead}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"_docId: '{_docId}'");
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"claudeProfile: '{claudeProfile?.Name ?? MultiTerminal.Models.ClaudeProfile.DefaultName}'");

            // The tab's role label, from the SAME resolver that decides MULTITERMINAL_PROJECT_PM for this
            // launch (task ad7f6721) — so a tab can never advertise a role the session-start hook withheld.
            _terminalRole = MultiTerminal.Terminal.TerminalRoles.Resolve(projectId, spawnerName, purpose);
            _launchProjectId = projectId;
            _launchSpawnerName = string.IsNullOrWhiteSpace(spawnerName) ? null : spawnerName;
            HelperLimitProjectId = null;   // per launch: the spawn path sets it right after AddNewTerminal
            StartedFromPhone = false;      // per launch, like HelperLimitProjectId
            _currentProjectId = projectId;
            _currentProjectKnown = true;   // the launch id IS the authoritative answer for where we start
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"terminalRole: '{_terminalRole}' launchProjectId: '{projectId}'");

            // A pane is reusable: OnTerminalProcessExited and the close-session path both return it to the
            // start screen, so THIS launch may be the second or third in the same document. The role above
            // is reassigned unconditionally; _projectName must be too, or the two halves of the tab title
            // come from different launches. Without this, a relaunch whose project lookup returns null
            // (the NULL / BROKER DB ID MISMATCH cases logged just below) ALSO skips the folder-name
            // fallback — its guard is IsNullOrEmpty(_projectName), which the previous project's name
            // satisfies — and the tab reads "Alice - PreviousProject (PM)" for a session on this one.
            _projectName = null;

            // Hide start screen before launching the shell
            HideStartScreen();

            _lastKnownDirectory = workingDirectory;
            _startingWorkingDirectory = workingDirectory;
            ToolTipText = workingDirectory;
            _isTerminalStarted = true;

            // A new launch: whatever Claude ran here before has been stopped ("Launch as..." stops it
            // first; every other caller starts from the start screen). Forget its session id, and
            // stamp the launch time so a statusline file the previous process wrote is not adopted
            // as this launch's (task ec2ed636). Before WriteFallbackStatusline below, which carries
            // no session id and so cannot be adopted anyway.
            // A resume reserves its session id in the same step (pipeline Run 1), so the pane counts as
            // holding it from the first instant (see PendingResumeSessionId).
            _claudeSession.BeginLaunch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), resumeSessionId);
            // The tracker's normalised form (trimmed, blank => null), captured before any statusline tick
            // could drop it, for LaunchBegan below (task 7d20e94c item 1).
            string launchResumeSessionId = _claudeSession.PendingResumeSessionId;
            // This launch's generation (pipeline Run 1): BeginLaunch just set it, and only the next
            // BeginLaunch/EndLaunch changes it. ClaudeSessionAdopted carries the generation it adopted
            // under, so a late adoption of an earlier launch can be told apart.
            long launchGeneration = _claudeSession.Generation;

            // Derive project name for tab title: use project lookup, or fall back to folder name
            if (!string.IsNullOrEmpty(projectId) && _messageBroker != null)
            {
                try
                {
                    var project = _messageBroker.ProjectDatabase?.GetProject(projectId);
                    _debugLogService?.Trace("TerminalDocument", $"#PROJ# [TerminalDocument.StartTerminal] _messageBroker.ProjectDatabase.GetProject('{projectId}') => {(project == null ? "NULL" : $"id='{project.Id}' name='{project.Name}' path='{project.Path}'")}");
                    if (project != null && !string.IsNullOrEmpty(project.Name))
                    {
                        if (!string.Equals(project.Id, projectId, StringComparison.Ordinal))
                            _debugLogService?.Warning("TerminalDocument", $"#PROJ# [TerminalDocument.StartTerminal] *** BROKER DB ID MISMATCH *** requested='{projectId}' returned='{project.Id}' name='{project.Name}'");
                        _projectName = project.Name;
                    }
                }
                catch (Exception lookupEx)
                {
                    _debugLogService?.Error("TerminalDocument", $"#PROJ# [TerminalDocument.StartTerminal] project lookup threw: {lookupEx.Message}");
                }
            }
            if (string.IsNullOrEmpty(_projectName) && !string.IsNullOrEmpty(workingDirectory))
            {
                _projectName = System.IO.Path.GetFileName(workingDirectory.TrimEnd('\\', '/'));
                _debugLogService?.Warning("TerminalDocument", $"#PROJ# [TerminalDocument.StartTerminal] Fell back to folder-name projectName='{_projectName}' from workingDirectory='{workingDirectory}'");
            }
            _debugLogService?.Trace("TerminalDocument", $"#PROJ# [TerminalDocument.StartTerminal] Final _projectName='{_projectName}' for projectId='{projectId}'");

            // Quiet start (GitHub #34, task e0fa9d90), decided for EVERY launch so a reused pane never
            // keeps the last project's value. Read from the rich row because the setting is SQLite-only.
            // A failed lookup is a normal start: today's behaviour is the safe default.
            bool projectQuietStart = false;
            string quietProjectId = !string.IsNullOrEmpty(projectId) ? projectId : quietStartProjectId;
            if (!string.IsNullOrEmpty(quietProjectId) && _messageBroker?.ProjectDatabase != null)
            {
                try
                {
                    projectQuietStart = _messageBroker.ProjectDatabase.GetRichProject(quietProjectId)?.IsQuietStart ?? false;
                }
                catch (Exception quietEx)
                {
                    _debugLogService?.Error("TerminalDocument", $"Quiet start lookup threw for project '{quietProjectId}': {quietEx.Message}");
                }
            }
            _terminal.SubagentModel = subagentModel;
            _terminal.QuietStart = MultiTerminal.Terminal.TerminalRoles.IsQuietStart(projectQuietStart, spawnerName, launchQuietStart);
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"quietStart: '{_terminal.QuietStart}' (project setting '{projectQuietStart}', launch '{launchQuietStart}')");

            // Set terminal name as custom title if provided. StartTerminal is
            // an AUTHORITATIVE identity source — the terminalName comes from
            // the live launch context, not from persisted UI state — so it
            // becomes this pane's identity for stable broker-event filtering and
            // statusline lookup. Per LAUNCH, not first-ever (task 19a26090): a
            // reused pane must follow the agent now running in it.
            if (!string.IsNullOrEmpty(terminalName))
            {
                _debugLogService?.Trace("TerminalDocument.StartTerminal", $"Setting CustomTitle to '{terminalName}'");
                CustomTitle = terminalName;
            }
            AdoptLaunchIdentity(terminalName);

            // Pre-write a fallback statusline file with the folder path so the header
            // always shows SOMETHING even if the Claude Code process has a project-level
            // statusLine override and never invokes scripts/statusline.js. When the real
            // script does run, it overwrites this file with full model/git/quota data.
            WriteFallbackStatusline(terminalName, workingDirectory);

            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"Calling _terminal.Start...");
            try
            {
                _terminal.Start(workingDirectory, _docId, terminalName, autoRunCommand, spawnerName, projectId, isTeamLead, gatewayProfile, taskWorktreePath, _launch.LaunchNonce, claudeProfile, purpose);
            }
            catch
            {
                // Nothing started, so release the resume reservation and the started flag
                // (task ec2ed636); otherwise a failed launch holds the session id forever.
                _isTerminalStarted = false;
                _claudeSession.EndLaunch();
                throw;
            }
            _debugLogService?.Trace("TerminalDocument.StartTerminal", $"_terminal.Start returned");

            // LaunchBegan (task 7d20e94c item 1) only AFTER Start returned: a Start that throws took the
            // catch above, so a failed launch never announces itself and needs no LaunchFailed partner.
            // The name is the identity AdoptLaunchIdentity just settled (null when none/Unassigned).
            var launchArgs = new PaneLaunchBeganEventArgs(
                _docId,
                _originalAgentName,
                workingDirectory,
                string.IsNullOrEmpty(projectId) ? null : projectId,
                string.IsNullOrEmpty(launchKind) ? PaneLaunchKind.FromAutoRunCommand(autoRunCommand) : launchKind,
                launchResumeSessionId,
                launchGeneration);
            LastLaunchArgs = launchArgs;
            RaiseLaunchBegan(launchArgs);

            // Update status bar after terminal starts
            UpdateStatusBar();

            // Update all HUD tabs with project context
            _hudDashboard?.SetProject(projectId, workingDirectory, _projectName);
            _hudDashboardProjectId = projectId;
            _hudDispatchedFolder = workingDirectory;
            // Notes/Sessions are per-PROJECT: key them to the canonical registered
            // project path, not the launch dir (which for an active-task terminal is
            // the worktree path — no notes there, and GetProjectNoteTabs would
            // auto-create an empty "General" row). Fall back to the normalized
            // working dir only when the project isn't registered.
            // Fallback (unregistered project): the RAW working directory — the exact
            // string old terminals keyed notes under — so existing rows still match.
            _hudNotesProjectKey = TryResolveCanonicalProjectPath(projectId, workingDirectory)
                                  ?? workingDirectory;
            _hudNotes?.SetProject(_hudNotesProjectKey);
            _hudSessions?.SetProject(_hudNotesProjectKey);
            _hudKnowledge?.SetProject(projectId);
            // Pass projectId explicitly — workingDirectory may be a worktree
            // subfolder that isn't in the project registry, and the path-only
            // overload would silently leave _projectId null (breaks per-(project,
            // branch) outcome read/write). Debugger Run-1 finding.
            _hudGit?.SetProject(projectId, workingDirectory);
            // Task HUD is project-scoped too: without this, an agent's active task
            // from ANOTHER project surfaces in this terminal's HUD (task f17777d2,
            // follow-up to 0cd2c868 — TaskHud was the one panel with no SetProject).
            _hudTabContainer?.TaskHud?.SetProject(projectId);
            // (_hudSessions is keyed above to the canonical project path, not the
            // launch/worktree dir — see _hudNotesProjectKey resolution.)
            // Switch HUD to the Tasks tab by default when starting a terminal
            // (Owner request d788da4b — Tasks is the default view; this deep-link
            // previously forced the dashboard and silently defeated the reorder).
            _hudTabContainer?.SwitchToTabById("__tasks__");

            // Kick off working-tree dirty polling now that we have a project
            // context. This surfaces uncommitted edits (which don't touch .git/)
            // in the HUD header strip + Git tab on a slow cadence.
            StartWorkingTreeDirtyPolling();

            _debugLogService?.Info("TerminalDocument.StartTerminal", $"===== COMPLETE =====");
        }

        /// <summary>
        /// Sets the terminal theme.
        /// </summary>
        public void SetTheme(TerminalTheme theme)
        {
            _currentTheme = theme;
            BackColor = theme.Background;
            _terminal.SetTheme(theme);
            _statusBar?.SetTheme(theme.IsDark);
            _hudTabContainer?.ApplyTheme(theme.IsDark);
            _embeddedAgentPanel?.ApplyTheme(theme.IsDark);
            _startScreen?.ApplyTheme(theme.IsDark);
            ApplyPaneAttention(); // the dot's hue follows the theme, as the cards' do

            // Theme the drop zone
            if (_dropZone != null)
            {
                _dropZone.BackColor = theme.IsDark
                    ? Color.FromArgb(35, 35, 50)
                    : Color.FromArgb(235, 235, 245);
                _dropZoneLabel.ForeColor = theme.IsDark
                    ? Color.FromArgb(140, 140, 160)
                    : Color.FromArgb(120, 120, 140);
                _speakerOnDark = theme.IsDark;
                ShowSpeakerState();
            }

            // Theme the splitter handle
            if (_terminalAgentSplitter != null)
            {
                _terminalAgentSplitter.BackColor = theme.IsDark
                    ? Color.FromArgb(80, 80, 110)
                    : Color.FromArgb(180, 180, 200);
            }
            if (_terminalHudSplitter != null)
            {
                _terminalHudSplitter.BackColor = theme.IsDark
                    ? Color.FromArgb(80, 80, 110)
                    : Color.FromArgb(180, 180, 200);
            }
        }

        /// <summary>
        /// Focuses the terminal for input.
        /// </summary>
        public void FocusTerminal()
        {
            _terminal.FocusTerminal();
        }

        private Services.PaneAttentionLevel _paneAttention = Services.PaneAttentionLevel.None;

        /// <summary>True while a launch runs in this pane (between its start and its process exit).</summary>
        internal bool HasActiveLaunch => _claudeSession.ActiveLaunchStartedMs != null;

        /// <summary>
        /// Changes at every launch start and end (thread-safe), so a caller holding it can tell that the
        /// pane relaunched meanwhile (task e4924065, pipeline Run 2).
        /// </summary>
        internal long LaunchGeneration => _claudeSession.Generation;

        /// <summary>When the running launch started (UTC), or null with no launch (task e4924065).</summary>
        internal DateTime? ActiveLaunchStartedUtc =>
            _claudeSession.ActiveLaunchStartedMs is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : (DateTime?)null;

        /// <summary>
        /// Shows that this pane's agent needs the Owner (task 51a8a17b): the header takes the state's
        /// colour and the tab a coloured dot. Called by MainForm from the attention snapshot.
        /// </summary>
        public void SetPaneAttention(Services.PaneAttentionLevel level)
        {
            if (_paneAttention == level) return;
            _paneAttention = level;
            ApplyPaneAttention();
        }

        private void ApplyPaneAttention()
        {
            bool isDark = _currentTheme?.IsDark ?? true;
            Icon = Services.PaneAttention.TabIcon(_paneAttention, isDark);
            _statusBar?.SetAttention(Services.PaneAttention.WireName(_paneAttention));

            // The tab strip repaints on its own for a text change, not for an icon change.
            Pane?.Invalidate(true);
        }

        private static readonly Color FocusBorderColor = Color.FromArgb(76, 175, 80);
        private bool _hasFocusBorder;

        /// <summary>True while this pane shows the green focus border (it is the pane you are in).</summary>
        internal bool HasFocusBorder => _hasFocusBorder;

        /// <summary>
        /// Shows or hides a green focus border around this terminal.
        /// Padding is always 2 to avoid layout shift. The border is drawn in that padding by
        /// OnPaint; BackColor stays the theme background, so a pane with nothing in it yet (the
        /// New Project dialog over an empty pane, task 2ab0b3c2) shows the theme, not solid green.
        /// </summary>
        public void SetFocusBorder(bool hasFocus)
        {
            if (_hasFocusBorder == hasFocus) return;
            _hasFocusBorder = hasFocus;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!_hasFocusBorder) return;

            var r = ClientRectangle;
            using var brush = new SolidBrush(FocusBorderColor);
            e.Graphics.FillRectangle(brush, r.Left, r.Top, r.Width, Padding.Top);
            e.Graphics.FillRectangle(brush, r.Left, r.Bottom - Padding.Bottom, r.Width, Padding.Bottom);
            e.Graphics.FillRectangle(brush, r.Left, r.Top, Padding.Left, r.Height);
            e.Graphics.FillRectangle(brush, r.Right - Padding.Right, r.Top, Padding.Right, r.Height);
        }

        /// <summary>
        /// Sets the terminal font size.
        /// </summary>
        public void SetFontSize(float size)
        {
            _terminal?.SetFontSize(size);
        }

        /// <summary>
        /// Gets the terminal font size.
        /// </summary>
        public float GetFontSize()
        {
            return _terminal?.GetFontSize() ?? 10f;
        }

        /// <summary>
        /// Applies a zoom level to one HUD tab (or to every browser tab, for the shared browser key).
        /// </summary>
        /// <param name="zoomKey">The tab's persistence key.</param>
        /// <param name="zoom">The zoom factor to apply.</param>
        public void ApplyHudTabZoom(string zoomKey, double zoom)
        {
            _hudTabContainer?.SetZoomFactorForKey(zoomKey, zoom);
        }

        /// <summary>
        /// Gets the persistence keys of the HUD tabs currently present in this document.
        /// </summary>
        public IEnumerable<string> HudZoomKeys =>
            _hudTabContainer?.ZoomKeys ?? Enumerable.Empty<string>();

        /// <summary>
        /// Adds a browser tab to the HUD tab container.
        /// </summary>
        public BrowserTabPage AddBrowserTab(string tabId, string title, string url = null, string htmlContent = null, bool? isDark = null)
        {
            return _hudTabContainer?.AddBrowserTab(tabId, title, url, htmlContent);
        }

        /// <summary>
        /// Removes a browser tab from the HUD tab container.
        /// </summary>
        public void RemoveBrowserTab(string tabId)
        {
            _hudTabContainer?.RemoveBrowserTab(tabId);
        }

        /// <summary>
        /// Updates content of an existing browser tab.
        /// </summary>
        public void SetBrowserContent(string tabId, string title, string url = null, string htmlContent = null)
        {
            _hudTabContainer?.SetBrowserContent(tabId, title, url, htmlContent);
        }

        /// <summary>
        /// Gets a browser tab by ID, or null if not found.
        /// </summary>
        public BrowserTabPage GetBrowserTab(string tabId)
        {
            return _hudTabContainer?.GetBrowserTab(tabId);
        }

        /// <summary>
        /// Handles the dashboard widget's dirty-state click — deep-links to this
        /// project's HUD Git tab (item [12]). Marshals to UI thread because
        /// HudTabContainer.SwitchToTabById manipulates WinForms control visibility.
        /// Graceful no-op if the Git tab isn't registered (SwitchToTabById guards on
        /// the tab-id lookup internally).
        /// </summary>
        private void OnOpenGitTabRequested(object sender, EventArgs e)
        {
            if (_isDisposing) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => OnOpenGitTabRequested(sender, e))); }
                catch { }
                return;
            }
            try { _hudTabContainer?.SwitchToTabById("__git__"); }
            catch { }
        }

        // OpenPlanGraph was DELETED here (task f5744489). It was the last hop of the board doorway:
        // it called _hudGraph.SetTask(taskId), pinning THIS terminal's Plan tab to a card the
        // terminal may have had nothing to do with, then switched to the tab and Activate()d the
        // document so the borrow was at least visible.
        //
        // There is no replacement and no caller. A terminal's HUD now only ever describes that
        // terminal's own work; the board reads its own tickets in its own HUD. HudGraphRenderer
        // still HAS a SetTask, but it is inert unless the renderer was put in board mode, so this
        // method could not be reinstated by accident even if someone called it.

        /// <summary>
        /// Handles a diff request from the dashboard activity feed.
        /// Finds the file in the project, runs git diff, and opens a browser tab with the diff.
        /// </summary>
        private async void OnShowDiffRequested(object sender, string fileName)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnShowDiffRequested(sender, fileName)));
                return;
            }

            string workDir = GetWorkingDirectory();
            if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) return;

            try
            {
                // Run git diff on a background thread
                var diffResult = await System.Threading.Tasks.Task.Run(() =>
                {
                    // Find the git root
                    string gitRoot = RunGitCommandInDir(workDir, "rev-parse --show-toplevel")?.Trim();
                    if (string.IsNullOrEmpty(gitRoot)) return (diff: "", fullPath: "");

                    // Find the file relative to git root
                    // fileName may be a full relative path (e.g. "Controls/Foo/Bar.cs") or just a basename
                    string diffFiles = RunGitCommandInDir(gitRoot, "diff --name-only");
                    string stagedFiles = RunGitCommandInDir(gitRoot, "diff --cached --name-only");
                    string allChanged = (diffFiles ?? "") + "\n" + (stagedFiles ?? "");

                    string fileBaseName = Path.GetFileName(fileName);
                    string relativePath = allChanged
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault(f =>
                            f.Equals(fileName, StringComparison.OrdinalIgnoreCase) ||
                            f.Replace('/', '\\').Equals(fileName.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
                            Path.GetFileName(f).Equals(fileBaseName, StringComparison.OrdinalIgnoreCase));

                    if (string.IsNullOrEmpty(relativePath))
                    {
                        // Try HEAD~1 diff as fallback (recently committed)
                        string headFiles = RunGitCommandInDir(gitRoot, "diff HEAD~1 --name-only");
                        relativePath = headFiles?
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault(f =>
                                f.Equals(fileName, StringComparison.OrdinalIgnoreCase) ||
                                f.Replace('/', '\\').Equals(fileName.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
                                Path.GetFileName(f).Equals(fileBaseName, StringComparison.OrdinalIgnoreCase));

                        if (!string.IsNullOrEmpty(relativePath))
                        {
                            string d = RunGitCommandInDir(gitRoot, $"diff HEAD~1 -- \"{relativePath}\"");
                            return (diff: d ?? "", fullPath: Path.Combine(gitRoot, relativePath));
                        }
                        return (diff: "", fullPath: "");
                    }

                    string diff = RunGitCommandInDir(gitRoot, $"diff -- \"{relativePath}\"");
                    if (string.IsNullOrEmpty(diff))
                        diff = RunGitCommandInDir(gitRoot, $"diff --cached -- \"{relativePath}\"");

                    return (diff: diff ?? "", fullPath: Path.Combine(gitRoot, relativePath));
                });

                string displayName = Path.GetFileName(fileName);
                string html;
                if (string.IsNullOrEmpty(diffResult.diff))
                    html = DiffRenderer.RenderUnifiedDiff(displayName, diffResult.fullPath, "(no changes found)");
                else
                    html = DiffRenderer.RenderUnifiedDiff(displayName, diffResult.fullPath, diffResult.diff);

                ShowDiffPopup(displayName, html);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument", $"ShowDiff failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Routes the Git tab's "Open Code Review" right-click menu directly to
        /// <see cref="Dialogs.CodeReviewPopupManager.OpenOrFocus"/>. The clicked
        /// file's repo-relative path is passed as <c>filePath</c> so the popup
        /// preselects it. If the file has no task linkage, surfaces a
        /// <see cref="MessageBox"/> suggesting <c>link_task_file</c> rather than
        /// opening an unrooted popup (single-instance keying is by taskId).
        ///
        /// <para>The popup loads files + diffs + the latest code-reviewer report
        /// via <see cref="MultiTerminal.Services.CodeReviewService"/> (in-proc).
        /// We no longer pre-fetch the diff here.</para>
        /// </summary>
        private async void OnHudGitOpenDiffPopupRequested(object sender, string repoRelativePath)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnHudGitOpenDiffPopupRequested(sender, repoRelativePath)));
                return;
            }
            if (string.IsNullOrEmpty(repoRelativePath)) return;
            if (_messageBroker == null) return;

            string workDir = GetWorkingDirectory();
            if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) return;

            var manager = _messageBroker.GitRepos;
            if (manager == null) return;

            // Capture broker-owned services into locals before the background pass —
            // same race-mitigation pattern as HudGitRenderer.RefreshAsync. The
            // auto-property on MessageBroker has no volatile or lock; freezing the
            // reference here ensures we use one stable service for the duration of
            // this call.
            var attributionSvc = _messageBroker.GitAttribution;

            try
            {
                string repoRoot = await System.Threading.Tasks.Task.Run(() =>
                {
                    var svc = manager.GetOrCreate(workDir);
                    return svc?.RepoRoot ?? string.Empty;
                });

                string taskId = null;
                string taskTitle = null;
                if (attributionSvc != null && !string.IsNullOrEmpty(repoRoot))
                {
                    try
                    {
                        var attrs = await System.Threading.Tasks.Task.Run(() =>
                            attributionSvc.GetAttributionForFiles(
                                repoRoot,
                                new[] { repoRelativePath }));
                        if (attrs != null && attrs.Count > 0)
                        {
                            taskId = attrs[0].TaskId;
                            taskTitle = attrs[0].TaskTitle;
                        }
                    }
                    catch
                    {
                        // Degrade silently — caller decides what to do without a taskId.
                    }
                }

                // Resolve the repo-relative path to absolute once; both the
                // task-mode and working-tree-mode popup paths need it (task
                // mode for file_links preselect match, working-tree mode as
                // the entire file list).
                string absoluteFilePathForAll = repoRelativePath;
                if (!string.IsNullOrEmpty(repoRoot))
                {
                    try
                    {
                        absoluteFilePathForAll = Path.Combine(
                            repoRoot,
                            repoRelativePath.Replace('/', Path.DirectorySeparatorChar));
                    }
                    catch (Exception pathEx)
                    {
                        _debugLogService?.Error("TerminalDocument", $"absoluteFilePath resolve failed: {pathEx.Message}");
                    }
                }

                if (string.IsNullOrEmpty(taskId))
                {
                    // Phase 3b: file isn't linked to a task — instead of the
                    // old "No Task Linked" dead-end, open the popup in
                    // working-tree mode against the single file. The popup
                    // hides Pass/Submit-Notes since there's no task to
                    // transition; Phase 3c will replace those with a
                    // "Wrap in quick task" affordance.
                    if (string.IsNullOrEmpty(repoRoot))
                    {
                        _debugLogService?.Warning("TerminalDocument", "no repoRoot resolved for taskless review request — dropping");
                        return;
                    }
                    var crServiceWt = _codeReviewService ??= new MultiTerminal.Services.CodeReviewService(_messageBroker);
                    bool isDarkWt = _currentTheme?.IsDark ?? true;
                    Dialogs.CodeReviewPopupManager.OpenOrFocusWorkingTree(
                        repoRoot,
                        new[] { absoluteFilePathForAll },
                        absoluteFilePathForAll,
                        isDarkWt,
                        _messageBroker,
                        crServiceWt,
                        FindForm(),
                        // Phase 3c follow-up: when the popup's "Wrap in quick task"
                        // create succeeds, re-fetch git_state_tree so the wrapped
                        // file moves out of the "Needs a quick task" group without
                        // the user having to click HUD Git's Refresh button.
                        // Mirrors the in-panel HandleCreateQuickTask path which
                        // calls RefreshAsync after a successful link.
                        onQuickTaskCreated: _ => _hudGit?.RequestRefresh());
                    return;
                }

                // Fallback: if attribution didn't return a title but we have the
                // taskId, ask the broker. Cheap in-memory lookup.
                if (string.IsNullOrEmpty(taskTitle))
                {
                    try { taskTitle = _messageBroker.GetTask(taskId)?.Title; }
                    catch { /* leave blank — popup falls back to taskId in title bar */ }
                }

                // F-R2-6: task file_links store absolute paths; the JS
                // findFileIndex matches strictly. The absolute path was
                // resolved above (absoluteFilePathForAll) so both the task
                // and working-tree branches see the same canonical form.
                var crService = _codeReviewService ??= new MultiTerminal.Services.CodeReviewService(_messageBroker);
                bool isDark = _currentTheme?.IsDark ?? true;
                Dialogs.CodeReviewPopupManager.OpenOrFocus(
                    taskId,
                    taskTitle,
                    absoluteFilePathForAll,
                    isDark,
                    _messageBroker,
                    crService,
                    FindForm());
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument", $"OnHudGitOpenDiffPopupRequested failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Opens a standalone read-only popup window showing diff HTML content.
        /// Used by the HUD activity-feed "Show Diff" flow (<see cref="ShowDiff"/>);
        /// the Code Review popup goes through
        /// <see cref="Dialogs.CodeReviewPopupManager.OpenOrFocus"/> instead.
        /// </summary>
        private async void ShowDiffPopup(string fileName, string html)
        {
            LoadDiffPopupSettings();

            // CA2000: Form shown non-modally; disposed in FormClosed handler below.
#pragma warning disable CA2000
            var form = new Form
            {
                Text = $"Diff: {fileName}",
                Width = _diffPopupBounds?.Width ?? 800,
                Height = _diffPopupBounds?.Height ?? 600,
                StartPosition = _diffPopupBounds.HasValue
                    ? FormStartPosition.Manual
                    : FormStartPosition.CenterParent,
                // The main window's icon: this pane's own Icon is its tab's attention dot (51a8a17b),
                // and so is a floating window's Icon property (GH #74: it only swaps what Windows shows).
                Icon = DockPanel?.FindForm()?.Icon ?? (TopLevelControl as Form)?.Icon
            };
#pragma warning restore CA2000

            if (_diffPopupBounds.HasValue)
                form.Location = _diffPopupBounds.Value.Location;

            var webView = new WebView2 { Dock = DockStyle.Fill };
            form.Controls.Add(webView);

            try
            {
                var environment = await WebView2EnvironmentCache.GetEnvironmentAsync();
                await webView.EnsureCoreWebView2Async(environment);
                webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(26, 26, 46);
                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                webView.CoreWebView2.Settings.AreDevToolsEnabled = false;

                if (Math.Abs(_diffPopupZoom - 1.0) > 0.01)
                    webView.ZoomFactor = _diffPopupZoom;

                webView.CoreWebView2.NavigateToString(html);
            }
            catch { }

            form.FormClosed += (s, e) =>
            {
                // Save bounds (use RestoreBounds if maximized to get normal size)
                _diffPopupBounds = form.WindowState == FormWindowState.Normal
                    ? form.Bounds
                    : form.RestoreBounds;

                if (webView.CoreWebView2 != null)
                    _diffPopupZoom = webView.ZoomFactor;

                SaveDiffPopupSettings();
                webView.Dispose();
                form.Dispose();
            };

            form.Show(FindForm());
        }

        private static void LoadDiffPopupSettings()
        {
            if (_diffPopupSettingsLoaded) return;
            _diffPopupSettingsLoaded = true;

            try
            {
                var settings = SettingsService.Default;
                string x = settings.Get("DiffPopupX");
                string y = settings.Get("DiffPopupY");
                string w = settings.Get("DiffPopupWidth");
                string h = settings.Get("DiffPopupHeight");
                string z = settings.Get("DiffPopupZoom");

                if (int.TryParse(x, out int ix) && int.TryParse(y, out int iy) &&
                    int.TryParse(w, out int iw) && int.TryParse(h, out int ih) &&
                    iw > 100 && ih > 100)
                {
                    var bounds = new Rectangle(ix, iy, iw, ih);
                    // Verify the saved position is on a visible screen
                    bool onScreen = false;
                    foreach (var screen in Screen.AllScreens)
                    {
                        if (screen.WorkingArea.IntersectsWith(bounds))
                        {
                            onScreen = true;
                            break;
                        }
                    }
                    if (onScreen)
                        _diffPopupBounds = bounds;
                }

                if (double.TryParse(z, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double zoom) &&
                    zoom >= 0.25 && zoom <= 5.0)
                {
                    _diffPopupZoom = zoom;
                }
            }
            catch { }
        }

        private static void SaveDiffPopupSettings()
        {
            try
            {
                var settings = SettingsService.Default;
                if (_diffPopupBounds.HasValue)
                {
                    var b = _diffPopupBounds.Value;
                    settings.BeginBatch();
                    settings.Set("DiffPopupX", b.X.ToString());
                    settings.Set("DiffPopupY", b.Y.ToString());
                    settings.Set("DiffPopupWidth", b.Width.ToString());
                    settings.Set("DiffPopupHeight", b.Height.ToString());
                    settings.Set("DiffPopupZoom", _diffPopupZoom.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    settings.EndBatch();
                }
            }
            catch { }
        }

        private static string RunGitCommandInDir(string workDir, string args)
        {
            try
            {
                if (!Directory.Exists(workDir)) return null;
                var psi = new System.Diagnostics.ProcessStartInfo("git", args)
                {
                    WorkingDirectory = workDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                if (process == null) return null;
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(5000);
                return output;
            }
            catch { return null; }
        }

        /// <summary>
        /// Force-collapse the agent panel. Called by MainForm when it knows all slots
        /// have been removed but the event-driven collapse didn't fire.
        /// </summary>
        public void ForceCollapseAgentPanel()
        {
            if (_isDisposing || _terminalAgentSplitter == null) return;
            if (_terminalAgentSplitter.Panel2Collapsed) return; // already collapsed
            bool prevSuppress = _suppressSplitterEvents;
            try
            {
                _suppressSplitterEvents = true;
                _terminalAgentSplitter.Panel2Collapsed = true;
            }
            catch { }
            finally { _suppressSplitterEvents = prevSuppress; }
        }

        /// <summary>
        /// Sets the agent panel split ratio and applies it immediately if the splitter is visible.
        /// </summary>
        public void ApplyAgentSplitRatio(double ratio)
        {
            _agentSplitRatio = ratio;
            if (_isDisposing || _terminalAgentSplitter == null) return;
            if (_terminalAgentSplitter.Panel2Collapsed || _terminalAgentSplitter.Width <= 0) return;
            bool prevSuppress = _suppressSplitterEvents;
            try
            {
                _suppressSplitterEvents = true;
                int distance = (int)(_terminalAgentSplitter.Width * ratio);
                if (distance > _terminalAgentSplitter.Panel1MinSize &&
                    distance < _terminalAgentSplitter.Width - _terminalAgentSplitter.Panel2MinSize)
                {
                    _terminalAgentSplitter.SplitterDistance = distance;
                }
            }
            catch { }
            finally { _suppressSplitterEvents = prevSuppress; }
        }

        /// <summary>
        /// Sets the HUD split ratio and applies it immediately if the splitter is visible.
        /// </summary>
        public void ApplyHudSplitRatio(double ratio)
        {
            _hudSplitRatio = ratio;
            if (_isDisposing || _terminalHudSplitter == null) return;
            _debugLogService?.Trace("HUD-DEBUG", $"ApplyHudSplitRatio: ratio={ratio:F4}, collapsed={_terminalHudSplitter.Panel2Collapsed}, height={_terminalHudSplitter.Height}");
            if (_terminalHudSplitter.Panel2Collapsed || _terminalHudSplitter.Height <= 0) return;
            bool prevSuppress = _suppressSplitterEvents;
            try
            {
                _suppressSplitterEvents = true;
                int maxDistance = _terminalHudSplitter.Height - _terminalHudSplitter.Panel2MinSize;
                int distance = (int)(_terminalHudSplitter.Height * ratio);
                // Clamp to respect Panel2MinSize
                if (distance > maxDistance)
                    distance = maxDistance;

                // Test `> Panel1MinSize` ONLY. The removed `distance < Height - Panel2MinSize` was
                // maxDistance spelled out; it is guaranteed false in the CLAMPED case, so this
                // restore silently no-opped for every ratio too large to fit at the current height.
                // Unlike OnHudSplitterSizeChanged, this method sets no latch and subscribes
                // nothing, so the comparison was doing only harm here and dropping it outright is
                // correct. See that method for why the latching site needs more care.
                if (distance > _terminalHudSplitter.Panel1MinSize)
                {
                    _terminalHudSplitter.SplitterDistance = distance;
                }
            }
            catch { }
            finally { _suppressSplitterEvents = prevSuppress; }
        }

        /// <summary>Fired when user drags the agent panel splitter. Arg is the new ratio.</summary>
        public event EventHandler<double> AgentSplitRatioChanged;

        /// <summary>Whether the Task HUD panel is currently visible.</summary>
        public bool IsHudVisible => _terminalHudSplitter != null && !_terminalHudSplitter.Panel2Collapsed;

        /// <summary>
        /// Permanently suppresses splitter events to prevent bogus ratio saves during shutdown.
        /// </summary>
        public void FreezeLayout()
        {
            _suppressSplitterEvents = true;
            _isDisposing = true;
        }

        /// <summary>
        /// Manually toggles the Task HUD panel visibility.
        /// When showing, restores the saved splitter ratio.
        /// </summary>
        public void ToggleHud()
        {
            if (_terminalHudSplitter == null) return;

            bool show = _terminalHudSplitter.Panel2Collapsed; // collapsed → show it
            double ratioToApply = _hudSplitRatio;
            _debugLogService?.Trace("HUD-DEBUG", $"ToggleHud: show={show}, ratioToApply={ratioToApply:F4}, suppress={_suppressSplitterEvents}");

            _suppressSplitterEvents = true;
            _terminalHudSplitter.Panel2Collapsed = !show;

            if (show && _terminalHudSplitter.Height > 0 && IsHandleCreated)
            {
                BeginInvoke((Action)(() =>
                {
                    try
                    {
                        int maxDistance = _terminalHudSplitter.Height - _terminalHudSplitter.Panel2MinSize;
                        int distance = (int)(_terminalHudSplitter.Height * ratioToApply);
                        // Clamp to respect Panel2MinSize
                        if (distance > maxDistance)
                            distance = maxDistance;
                        if (distance > _terminalHudSplitter.Panel1MinSize)
                            _terminalHudSplitter.SplitterDistance = distance;
                        _hudSplitRatio = ratioToApply;
                    }
                    catch { }
                    finally { _suppressSplitterEvents = false; }
                }));
            }
            else
            {
                _suppressSplitterEvents = false;
            }
        }

        /// <summary>Fired when user drags the HUD splitter. Arg is the new ratio.</summary>
        public event EventHandler<double> HudSplitRatioChanged;

        /// <summary>Fired when user drags the status bar splitter. Arg is the new height in pixels.</summary>
        public event EventHandler<int> StatusBarHeightChanged;

        /// <summary>
        /// Fired when the user Ctrl+wheels any HUD tab. Args carry which tab, and the new zoom factor.
        /// </summary>
        public event EventHandler<HudTabZoomChangedEventArgs> HudTabZoomChanged;

        /// <summary>
        /// Injects text input into the terminal as if the user typed it.
        /// Returns a Task<bool> that completes when the Enter key has been sent.
        /// </summary>
        /// <param name="text">The text to inject.</param>
        /// <returns>A Task<bool> indicating whether injection succeeded.</returns>
        public async System.Threading.Tasks.Task<bool> InjectInputAsync(string text)
        {
            // Logging handled by TerminalControl.InjectInputAsync
            if (_terminal != null)
            {
                return await _terminal.InjectInputAsync(text);
            }
            return false; // Terminal not available
        }

        /// <summary>
        /// Sends only the Enter key without writing text. Used to retry Enter when text is already in the prompt.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> SendEnterAsync()
        {
            if (_terminal != null)
            {
                return await _terminal.SendEnterAsync();
            }
            return false;
        }

        /// <summary>
        /// Types text into the terminal character-by-character via xterm.js.
        /// Mimics real keyboard typing to avoid paste detection.
        /// </summary>
        /// <returns>Completes when the text has been typed (ticket f7b472c9).</returns>
        public System.Threading.Tasks.Task TypeInput(string text, string lineEnding = "cr", int charDelayMs = 15)
        {
            return _terminal?.TypeInput(text, lineEnding, charDelayMs) ?? System.Threading.Tasks.Task.CompletedTask;
        }

        /// <summary>
        /// Gets the current working directory from the terminal title or last known value.
        /// </summary>
        public string GetWorkingDirectory()
        {
            string title = _terminal?.TerminalTitle;
            string extracted = ExtractDirectoryFromTitle(title);
            return extracted ?? _lastKnownDirectory;
        }

        private void OnTerminalTitleChanged(object sender, TerminalTitleChangedEventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnTerminalTitleChanged(sender, e)));
                return;
            }

            // Extract directory from PowerShell title and fire event.
            // Claude Code rewrites the terminal title ~1×/sec (spinner/status), but the
            // extracted directory is almost always unchanged. Only fire DirectoryChanged
            // (and re-arm the file watcher) when the directory ACTUALLY changed — otherwise
            // MainForm.OnTerminalDirectoryChanged re-renders project state every title tick
            // (it used to redraw the whole Project panel: a per-second flash, task 5e36e90b).
            string directory = ExtractDirectoryFromTitle(e.Title);
            if (!string.IsNullOrEmpty(directory))
            {
                bool directoryChanged = !string.Equals(directory, _lastKnownDirectory, StringComparison.OrdinalIgnoreCase);
                _lastKnownDirectory = directory;
                ToolTipText = directory;
                if (directoryChanged)
                {
                    DirectoryChanged?.Invoke(this, new DirectoryChangedEventArgs(directory));
                    UpdateProjectFileWatcher(directory);
                }
            }

            // Only update tab text if no custom title is set
            if (string.IsNullOrEmpty(_customTitle))
            {
                string title = e.Title ?? $"Terminal {InstanceId}";
                if (title.Length > 30)
                {
                    title = title.Substring(0, 27) + "...";
                }
                Text = title;
                TabText = title;
            }
        }

        private string ExtractDirectoryFromTitle(string title)
        {
            if (string.IsNullOrEmpty(title))
                return null;

            // PowerShell title format: "Administrator: C:\Users\<username>" or just "C:\Users\<username>"
            var match = Regex.Match(title, @"([A-Za-z]:\\[^""<>|*?\r\n]*)");
            if (match.Success)
            {
                string path = match.Groups[1].Value.TrimEnd();
                if (Directory.Exists(path))
                    return path;
            }

            // Handle drive root: "H:\" or "H:"
            var driveMatch = Regex.Match(title, @"([A-Za-z]:)\\?(?:\s|$)");
            if (driveMatch.Success)
            {
                string drivePath = driveMatch.Groups[1].Value + "\\";
                if (Directory.Exists(drivePath))
                    return drivePath;
            }

            return null;
        }

        private void UpdateProjectFileWatcher(string directory)
        {
            _debugLogService?.Trace("TerminalDocument", $"UpdateProjectFileWatcher called with: {directory}");

            // Skip if already watching this directory
            if (_projectFileWatcher != null && _lastWatchedDirectory == directory)
            {
                _debugLogService?.Trace("TerminalDocument", $"Already watching {directory}, skipping");
                return;
            }

            // Dispose existing watcher
            _projectFileWatcher?.Dispose();
            _projectFileWatcher = null;

            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;

            _lastWatchedDirectory = directory;
            string claudeFolder = Path.Combine(directory, ".claude");

            try
            {
                // Create watcher for .claude folder if it exists, otherwise watch for its creation
                if (Directory.Exists(claudeFolder))
                {
                    _projectFileWatcher = new FileSystemWatcher
                    {
                        Path = claudeFolder,
                        Filter = "project.json",
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                    };
                }
                else
                {
                    // Watch for .claude folder creation
                    _projectFileWatcher = new FileSystemWatcher
                    {
                        Path = directory,
                        Filter = ".claude",
                        NotifyFilter = NotifyFilters.DirectoryName
                    };
                }

                _projectFileWatcher.Created += OnProjectFileEvent;
                _projectFileWatcher.Changed += OnProjectFileEvent;
                _projectFileWatcher.EnableRaisingEvents = true;
                _debugLogService?.Trace("TerminalDocument", $"FileSystemWatcher created for: {_projectFileWatcher.Path}, Filter: {_projectFileWatcher.Filter}");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument", $"Failed to create FileSystemWatcher: {ex.Message}");
            }
        }

        private void OnProjectFileEvent(object sender, FileSystemEventArgs e)
        {
            _debugLogService?.Trace("TerminalDocument", $"OnProjectFileEvent: Name={e.Name}, ChangeType={e.ChangeType}, FullPath={e.FullPath}");

            // Check if it's the project.json file or .claude folder
            if (e.Name == "project.json" || e.Name == ".claude")
            {
                // If .claude folder was just created, switch to watching for project.json
                if (e.Name == ".claude" && e.ChangeType == WatcherChangeTypes.Created)
                {
                    string claudeFolder = e.FullPath;
                    if (Directory.Exists(claudeFolder))
                    {
                        try
                        {
                            _projectFileWatcher?.Dispose();
                            _projectFileWatcher = new FileSystemWatcher
                            {
                                Path = claudeFolder,
                                Filter = "project.json",
                                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                            };
                            _projectFileWatcher.Created += OnProjectFileEvent;
                            _projectFileWatcher.Changed += OnProjectFileEvent;
                            _projectFileWatcher.EnableRaisingEvents = true;

                            // Check if project.json already exists (might have been created before watcher was ready)
                            string projectJsonPath = Path.Combine(claudeFolder, "project.json");
                            if (File.Exists(projectJsonPath))
                            {
                                // Fire event since file already exists
                                if (this.DockPanel?.InvokeRequired == true)
                                {
                                    this.DockPanel.BeginInvoke(new Action(() => ProjectFileChanged?.Invoke(this, EventArgs.Empty)));
                                }
                                else
                                {
                                    ProjectFileChanged?.Invoke(this, EventArgs.Empty);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _debugLogService?.Error("TerminalDocument", $"Failed to update FileSystemWatcher: {ex.Message}");
                        }
                    }
                    return;
                }

                // Marshal to UI thread and fire event
                _debugLogService?.Trace("TerminalDocument", $"Firing ProjectFileChanged event");
                if (this.DockPanel?.InvokeRequired == true)
                {
                    this.DockPanel.BeginInvoke(new Action(() => ProjectFileChanged?.Invoke(this, EventArgs.Empty)));
                }
                else
                {
                    ProjectFileChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        /// <summary>
        /// A launch refused over its Claude profile (ticket c8ee0eec). Nothing is running, so the pane
        /// is treated exactly like one whose process has exited: back to the start screen, launch nonce
        /// rotated, and <see cref="TerminalExited"/> raised so MainForm unregisters the launch (the same
        /// release as its ReleaseGhostRegistration). Then <see cref="TerminalStartFailed"/>, for a caller
        /// that is waiting on <see cref="TerminalReady"/>.
        /// </summary>
        private void OnTerminalStartFailed(object sender, EventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnTerminalStartFailed(sender, e)));
                return;
            }

            _debugLogService?.Warning("TerminalDocument", $"Launch refused over its Claude profile; returning pane '{_docId}' to its start screen.");
            _launchClaudeProfile = null;
            StopStatusLinePolling();
            EndLaunchAndShowStartScreen();
            TerminalStartFailed?.Invoke(this, EventArgs.Empty);
        }

        private void OnTerminalProcessExited(object sender, EventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnTerminalProcessExited(sender, e)));
                return;
            }

            EndLaunchAndShowStartScreen();
            SessionExited?.Invoke(this, EventArgs.Empty);
        }

        private void EndLaunchAndShowStartScreen()
        {
            // Reset terminal state so the tab can be reused for a new session
            _isTerminalStarted = false;
            _claudeSession.EndLaunch();   // the process is gone (task ec2ed636)

            // The launch is over: its nonce must not prove anything about the next one.
            RotateLaunchNonce();

            // Return to start screen on process exit so the tab can be reused
            ShowStartScreen();

            TerminalExited?.Invoke(this, EventArgs.Empty);
        }

        private void OnTerminalContextMenuRequested(object sender, TerminalContextMenuEventArgs e)
        {
            // Create context menu
            var menu = new ContextMenuStrip();

            // Copy
            var copyItem = new ToolStripMenuItem("Copy");
            copyItem.Enabled = !string.IsNullOrEmpty(e.SelectedText);
            copyItem.Click += (s, args) =>
            {
                if (!string.IsNullOrEmpty(e.SelectedText))
                {
                    Clipboard.SetText(e.SelectedText);
                }
            };
            menu.Items.Add(copyItem);

            // Paste — through the same path as Ctrl+V and right-click (bracketed paste via
            // xterm.js; a bitmap is pasted as a saved PNG's path). GH #24.
            var pasteItem = new ToolStripMenuItem("Paste");
            try
            {
                pasteItem.Enabled = Clipboard.ContainsText() || Clipboard.ContainsImage();
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                // Clipboard held by another process. Offer Paste anyway (the paste path reports its
                // own failure) rather than throw and show no menu at all (11edbec4).
                _debugLogService?.Trace("TerminalDocument", "Clipboard probe failed, Paste left enabled: " + ex.Message);
                pasteItem.Enabled = true;
            }
            pasteItem.Click += (s, args) => _terminal.PasteFromClipboard();
            menu.Items.Add(pasteItem);

            // Save as Prompt
            var savePromptItem = new ToolStripMenuItem("Save as Prompt...");
            savePromptItem.Enabled = !string.IsNullOrEmpty(e.SelectedText);
            savePromptItem.Click += (s, args) =>
            {
                SaveAsPromptRequested?.Invoke(this, new SavePromptRequestEventArgs(e.SelectedText));
            };
            menu.Items.Add(savePromptItem);

            menu.Items.Add(new ToolStripSeparator());

            // Clear
            var clearItem = new ToolStripMenuItem("Clear");
            clearItem.Click += (s, args) => _terminal.Clear();
            menu.Items.Add(clearItem);

            menu.Items.Add(new ToolStripSeparator());

            // Rename Tab
            var renameItem = new ToolStripMenuItem("Rename Tab...");
            renameItem.Click += (s, args) => ShowRenameDialog();
            menu.Items.Add(renameItem);

            // Launch as... submenu (for identity-based terminal launch)
            var identities = GetAvailableIdentities?.Invoke();
            if (identities != null && identities.Length > 0)
            {
                menu.Items.Add(new ToolStripSeparator());

                var launchAsMenu = new ToolStripMenuItem("Launch as...");
                foreach (var identity in identities)
                {
                    var identityName = identity; // Capture for closure
                    var item = new ToolStripMenuItem(identityName);
                    item.Click += (s, args) =>
                    {
                        LaunchAsIdentityRequested?.Invoke(this, new LaunchAsIdentityEventArgs(identityName));
                    };
                    launchAsMenu.DropDownItems.Add(item);
                }
                menu.Items.Add(launchAsMenu);
            }

            // Tell the renderer and xterm.js the menu is up, so an Esc pressed to dismiss it closes
            // it and is swallowed rather than reaching the app as an abort (GH #24, 11edbec4).
            // Cleared however the menu closes — but only by the CURRENT menu, so a stale menu's
            // Closed can never mark a newer menu closed while it is still up. (A menu still up when
            // a new one is requested is closed below, before this one is stored and flagged.)
            menu.Closing += (s, args) =>
                _debugLogService?.Trace("TerminalDocument", "Terminal menu closing, reason: " + args.CloseReason);
            menu.Closed += (s, args) =>
            {
                if (ReferenceEquals(_currentContextMenu, menu))
                {
                    _currentContextMenu = null;
                    _terminal?.SetContextMenuOpen(false);
                }
            };

            // Show menu (store reference so it can be closed on terminal click or Esc). A menu
            // already up is closed first, so its Closed clears the flag before this one sets it.
            _currentContextMenu?.Close();
            _currentContextMenu = menu;
            _terminal.SetContextMenuOpen(true);
            menu.Show(_terminal, e.Location);
        }

        private void OnTerminalContextMenuDismissRequested(object sender, EventArgs e)
        {
            _debugLogService?.Trace("TerminalDocument", "Terminal menu dismiss requested (Esc), menu open: " + (_currentContextMenu != null));
            _currentContextMenu?.Close();
        }

        // Ctrl+Shift+H pressed inside this pane's terminal (GH #74 live check 3).
        private void OnTerminalReturnToStartScreenRequested(object sender, System.ComponentModel.HandledEventArgs e)
        {
            e.Handled = true;
            ReturnToStartScreen();
        }

        /// <summary>
        /// Injects a ProjectDatabase (and optional ProjectService) so the start screen can list projects.
        /// Call after construction, before the document is shown.
        /// </summary>
        public void SetProjectDatabase(ProjectDatabase projectDatabase, ProjectService projectService = null)
        {
            _startScreen?.Initialize(projectDatabase, projectService);
        }

        /// <summary>
        /// Re-fetches the project list and re-renders the start-screen card grid. Called by
        /// MainForm after a project is deleted from a card so the removed project disappears.
        /// </summary>
        public void RefreshStartScreenProjects()
        {
            _startScreen?.RefreshProjects();
        }

        /// <summary>
        /// Stops any running terminal process and returns to the start screen.
        /// Used by Home context menu and Ctrl+Shift+H hotkey.
        /// </summary>
        public void ReturnToStartScreen()
        {
            StopStatusLinePolling();
            if (_isTerminalStarted)
            {
                _terminal.Stop();
                _isTerminalStarted = false;
                _claudeSession.EndLaunch();   // Stop() raises no ProcessExited (task ec2ed636)
                RotateLaunchNonce();   // the launch is over (task 19a26090)

                // Notify MainForm — OnTerminalExited handles UnregisterTerminal + doc map cleanup
                // (consistent with OnTerminalProcessExited pattern)
                TerminalExited?.Invoke(this, EventArgs.Empty);
            }
            ShowStartScreen();
        }

        /// <summary>
        /// Show the start screen and hide the terminal area.
        /// Called on new tab creation (before shell starts) and after shell exit.
        /// WebView2 controls use native HWNDs that don't respect WinForms Z-order,
        /// so we must explicitly hide the terminal controls to prevent them painting
        /// over the start screen.
        /// </summary>
        public void ShowStartScreen()
        {
            if (_startScreen == null) return;
            _isStartScreenVisible = true;
            HideRestoringNotice();

            // Hide terminal area to prevent WebView2 HWND Z-order conflicts
            _terminalAgentSplitter.Visible = false;
            if (_statusBarSplitter != null) _statusBarSplitter.Visible = false;
            _statusBar.Visible = false;
            // Back on the start screen no launch is running, so the header shows no profile (ticket 37edc158).
            _statusBar.SetClaudeProfile(null);

            // Show start screen over the entire content area
            _startScreen.BringToFront();
            _startScreen.Visible = true;
            _startScreen.RefreshProjects();
            // Back on the Home view the preference names, not wherever the page was left (ticket e20e2ce0 item 8).
            _startScreen.ShowHome();

            // Update tab title
            Text = "Home";
            TabText = "Home";

            // Give WebView2 keyboard focus so the start screen is immediately interactive
            _startScreen.Focus();
        }

        /// <summary>
        /// Hide the start screen and reveal the terminal area.
        /// Called by StartTerminal() just before the shell launches.
        /// Must re-show terminal controls that were hidden by ShowStartScreen().
        /// </summary>
        public void HideStartScreen()
        {
            if (_startScreen == null) return;
            _isStartScreenVisible = false;
            _startScreen.Visible = false;
            HideRestoringNotice();

            // Re-show terminal area (hidden by ShowStartScreen to fix WebView2 Z-order)
            _terminalAgentSplitter.Visible = true;
            if (_statusBarSplitter != null) _statusBarSplitter.Visible = true;
            _statusBar.Visible = true;
        }

        private static readonly Font RestoringNoticeFont = new Font("Segoe UI", 14f);
#pragma warning disable CA2213 // Added to Controls, so the base Form.Dispose disposes it.
        private Label _restoringNotice;
#pragma warning restore CA2213

        /// <summary>
        /// Task 3e1c09b8: a plain message in place of the Home screen while the startup restore launches this
        /// pane ("Restoring Alice…"). A launch made while MT's database is busy (the startup code-graph
        /// reindex) holds the UI thread for seconds, so the message is painted synchronously
        /// (<see cref="Control.Refresh"/>) before the launch starts. A WinForms label rather than a message to
        /// the start screen's page: the WebView2 window ignores WinForms z-order, and a posted page message
        /// would only arrive after the UI thread is free again. Removed by <see cref="ShowStartScreen"/> (the
        /// launch failed) and <see cref="HideStartScreen"/> (the terminal started).
        /// </summary>
        public void ShowRestoringNotice(string text)
        {
            if (_restoringNotice == null)
            {
                _restoringNotice = new Label
                {
                    Dock = DockStyle.Fill,
                    AutoSize = false,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = RestoringNoticeFont,
                    UseMnemonic = false,
                };
                Controls.Add(_restoringNotice);
            }

            _restoringNotice.Text = text;
            _restoringNotice.BackColor = _currentTheme?.Background ?? SystemColors.Window;
            _restoringNotice.ForeColor = _currentTheme?.Foreground ?? SystemColors.WindowText;
            if (_startScreen != null) _startScreen.Visible = false;
            _restoringNotice.Visible = true;
            _restoringNotice.BringToFront();
            _restoringNotice.Refresh();
        }

        private void HideRestoringNotice()
        {
            if (_restoringNotice != null) _restoringNotice.Visible = false;
        }

        /// <summary>
        /// Whether the start screen is currently visible (shell not yet started / has exited).
        /// </summary>
        public bool IsStartScreenVisible => _isStartScreenVisible;

        /// <summary>Puts a visible start screen on its preferred Home view (cards or list; ticket e20e2ce0 item 8).</summary>
        public void ShowStartScreenHome()
        {
            if (!_isStartScreenVisible || _startScreen == null) return;
            _startScreen.ShowHome();
        }

        /// <summary>
        /// Switches a visible start screen to its Browse All view (the header's Browse All Projects
        /// button, task 4cac608c). Does nothing once the terminal has started.
        /// </summary>
        public void ShowStartScreenBrowseAll()
        {
            if (!_isStartScreenVisible || _startScreen == null) return;
            _startScreen.ShowBrowseAll();
            _startScreen.Focus();
        }

        /// <summary>
        /// Sets the debug log service for status bar, task HUD, and terminal (ConPTY +
        /// WebView2 renderer) logging.
        /// </summary>
        public void SetDebugLogService(DebugLogService debugLogService)
        {
            _debugLogService = debugLogService;
            _statusBar?.SetDebugLogService(debugLogService);
            _hudTabContainer?.TaskHud?.SetDebugLogService(debugLogService);
            _terminal?.SetDebugLogService(debugLogService);
            _startScreen?.SetDebugLogService(debugLogService); // StartScreenControl diagnostics → unified sink (4c86f18d)
        }

        /// <summary>
        /// Sets the message broker for status bar and task HUD updates.
        /// </summary>
        public void SetMessageBroker(MessageBroker broker)
        {
            _messageBroker = broker;

            if (_messageBroker?.ActivityService != null)
            {
                // Subscribe to activity updates for this terminal. Pre-detach
                // for symmetry with the other broker subscriptions below — re-
                // entry into SetMessageBroker would otherwise leak duplicate
                // handlers.
                _messageBroker.ActivityService.ActivityUpdated -= OnActivityUpdated;
                _messageBroker.ActivityService.ActivityUpdated += OnActivityUpdated;
            }

            // Keep the Input: Local/Remote pill in sync with server-side remoteMode flips.
            // Pre-detach pattern matches the TaskActiveChanged subscription below so
            // re-entry into SetMessageBroker (e.g. broker re-assignment) doesn't double-
            // subscribe and double-fire handlers.
            if (_messageBroker != null)
            {
                _messageBroker.RemoteModeChanged -= OnRemoteModeChanged;
                _messageBroker.RemoteModeChanged += OnRemoteModeChanged;
                // Push current state immediately (renderer buffers if not yet ready)
                _statusBar?.SetRemoteMode(_messageBroker.IsRemoteMode);

                // Rebind the HUD Git panel when this terminal's active task
                // moves to a different worktree. SetMessageBroker is the right
                // hook because (a) broker assignment happens before any task
                // can be activated by this terminal's agent, and (b) detach
                // happens in Dispose alongside the other broker unsubscribes.
                //
                // Subscribe ONLY — don't seed _originalAgentName here. The
                // broker can arrive before any title is set (the documented
                // late-name path) and before the live launch identity is
                // known, so promoting from CustomTitle at this site can lock
                // in a non-authoritative value (restored sessionInfo title,
                // empty string, etc.). PromoteOriginalAgentName is called
                // from authoritative sources only — StartTerminal and
                // MainForm.OnMcpTerminalRegistered (cycle-7 codex-adversary
                // HIGH fix).
                _messageBroker.TaskActiveChanged -= OnBrokerTaskActiveChanged;
                _messageBroker.TaskActiveChanged += OnBrokerTaskActiveChanged;
            }

            // Wire task HUD to broker.
            // If CustomTitle is already set, initialize fully.
            // If not, still call Initialize so HUD can pick up any _pendingTerminalName
            // set by an earlier SetTerminalName() call (e.g. OnLaunchAsIdentityRequested path).
            var taskHud = _hudTabContainer?.TaskHud;
            if (!string.IsNullOrEmpty(CustomTitle))
            {
                taskHud?.Initialize(broker, CustomTitle);
            }
            else if (taskHud?.HasPendingTerminalName == true)
            {
                // Name arrived before broker via SetTerminalName — initialize now
                taskHud.Initialize(broker, null);
            }

            // Wire HUD tabs to broker
            _hudDashboard?.Initialize(broker);
            _hudDashboard.ShowDiffRequested -= OnShowDiffRequested;
            _hudDashboard.ShowDiffRequested += OnShowDiffRequested;
            _hudDashboard.OpenGitTabRequested -= OnOpenGitTabRequested;
            _hudDashboard.OpenGitTabRequested += OnOpenGitTabRequested;
            _hudNotes?.Initialize(broker);
            _hudKnowledge?.Initialize(broker);
            _hudGit?.Initialize(broker);
            if (_hudGit != null)
            {
                _hudGit.OpenDiffPopupRequested -= OnHudGitOpenDiffPopupRequested;
                _hudGit.OpenDiffPopupRequested += OnHudGitOpenDiffPopupRequested;
            }
            _hudSessions?.Initialize(broker);

            // The Plan graph follows this terminal's active task, so it needs the name as
            // well as the broker. CustomTitle may still be empty here — StartTerminal calls
            // SetTerminalName later, and the renderer refreshes on that.
            _hudGraph?.Initialize(broker);
            _hudGraph?.SetTerminalName(CustomTitle);

            // Update status bar if terminal name is already set
            // Otherwise, StartTerminal() will call UpdateStatusBar() later
            if (!string.IsNullOrEmpty(CustomTitle))
            {
                UpdateStatusBar();
            }
        }

        /// <summary>
        /// Pushes a remoteMode change to the status bar renderer. Runs on UI thread.
        /// </summary>
        private void OnRemoteModeChanged(object sender, bool enabled)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnRemoteModeChanged(sender, enabled)));
                return;
            }
            _statusBar?.SetRemoteMode(enabled);
        }

        // Rebind the HUD Git panel when our terminal's active task moves to a
        // different worktree (or to none). TaskActiveChanged is broadcast in-
        // proc to every subscriber; filter by _originalAgentName (captured at
        // subscribe time, immune to subsequent tab renames) so we don't react
        // to other agents' task switches and don't go silently no-op after a
        // user renames this tab.
        //
        // When the resolved worktree path is null/empty (worktree mode off or
        // task without a worktree), leave the panel where it is — the user
        // explicitly opened the terminal on a particular repo and the kanban
        // state change shouldn't yank it away.
        //
        // Path comes from broker.Worktrees.GetWorktreePathForTask, NOT from
        // args.NewWorktreePath. TaskActiveChangedEventArgs is now immutable
        // (cycle-6 fix), so the original mutation attack is closed at the
        // type level — we still re-resolve here as fresh-state preference:
        // GetWorktreePathForTask reads broker DB at handler-run time, which
        // is more current than the snapshot captured by the event producer
        // if any worktree state shifted between fire and dispatch.
        private void OnBrokerTaskActiveChanged(object sender, MCPServer.Services.TaskActiveChangedEventArgs args)
        {
            if (args == null) return;
            if (string.IsNullOrEmpty(_originalAgentName))
            {
                // One-shot diagnostic — if a terminal reaches this branch its
                // PromoteOriginalAgentName hasn't been called yet. Cycle-7:
                // promotion happens via StartTerminal and MainForm's
                // OnMcpTerminalRegistered. In the restored-terminal window
                // BEFORE the user picks a project (no Claude process running
                // for this doc yet) this branch will fire for cross-agent
                // broker chatter and the event is correctly dropped. If you
                // see this log AFTER a deliberate launch, the registration
                // ordering needs investigation.
                if (!_loggedEmptyAgentName)
                {
                    _loggedEmptyAgentName = true;
                    _debugLogService?.Warning("TerminalDocument.OnBrokerTaskActiveChanged", $"Empty _originalAgentName — dropping event AgentName='{args.AgentName}' NewTaskId='{args.NewTaskId}'. Expected during the restored-terminal window before user launches; investigate if seen after StartTerminal/OnMcpTerminalRegistered have run.");
                }
                return;
            }
            if (!string.Equals(args.AgentName, _originalAgentName, StringComparison.Ordinal)) return;

            // The header's "working on" marker follows the active task (task 19a26090). Before the
            // _hudGit check, so a pane without a Git HUD still refreshes. The event fires after the
            // broker swapped the task's state, so the in-memory read in UpdateStatusBar sees it.
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(UpdateStatusBar));
            }
            catch (InvalidOperationException) { /* handle torn down between the check and the post */ }

            if (_hudGit == null) return;

            // Re-resolve worktree path AND projectId from broker-owned state
            // rather than trusting the (mutable) event payload.
            string resolvedWorktreePath = null;
            string newProjectId = null;
            try
            {
                if (!string.IsNullOrEmpty(args.NewTaskId))
                {
                    // Per-agent isolation: resolve THIS terminal's own worktree — the
                    // event now carries the acting agent (which may be a helper), so a
                    // single-arg lookup would rebind a helper's HUD to the assignee's
                    // canonical worktree. Fall back to canonical. Mirrors the REST
                    // auto-cd path (ResolveTaskWorktreePath) so in-proc + REST agree.
                    resolvedWorktreePath = _messageBroker?.Worktrees?.GetWorktreePathForTask(args.NewTaskId, args.AgentName)
                                           ?? _messageBroker?.Worktrees?.GetWorktreePathForTask(args.NewTaskId);
                    newProjectId = _messageBroker?.GetTask(args.NewTaskId)?.ProjectId;
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument.OnBrokerTaskActiveChanged", $"broker lookup failed: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            if (string.IsNullOrEmpty(resolvedWorktreePath)) return;

            try
            {
                if (InvokeRequired)
                {
                    string capturedProjectId = newProjectId;
                    string capturedWorktreePath = resolvedWorktreePath;
                    BeginInvoke(new Action(() => _hudGit?.SetProject(capturedProjectId, capturedWorktreePath)));
                }
                else
                {
                    _hudGit.SetProject(newProjectId, resolvedWorktreePath);
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument.OnBrokerTaskActiveChanged", $"SetProject failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Called when terminal activity is updated in the ActivityService.
        /// </summary>
        private void OnActivityUpdated(object sender, TerminalActivity activity)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnActivityUpdated(sender, activity)));
                return;
            }

            // Only update if this activity belongs to our terminal
            if (activity.Terminal == CustomTitle)
            {
                UpdateStatusBar();
            }
        }

        /// <summary>
        /// Updates the status bar with current terminal information.
        /// </summary>
        public void UpdateStatusBar()
        {
            if (_statusBar == null)
            {
                _debugLogService?.Trace("TerminalDocument", "UpdateStatusBar: _statusBar is null");
                return;
            }

            // Wait for both name and broker to be set before updating
            // This prevents showing "Terminal" placeholder before identity is set
            string terminalName = CustomTitle ?? TabText ?? "Terminal";
            if (string.IsNullOrEmpty(CustomTitle) && _messageBroker == null)
            {
                _debugLogService?.Trace("TerminalDocument", "UpdateStatusBar: Skipping - no custom title and no broker yet");
                return;
            }

            string avatarUrl = null;
            string activityDescription = null;
            string taskTitle = null;
            string taskId = null;
            string status = "idle";

            // One snapshot of the task cache per refresh: GetTasks() copies and sorts the whole cache,
            // and this runs on the UI thread on every activity update. Shared by the task-title lookup
            // and the "working on" marker below.
            List<MultiTerminal.MCPServer.Models.KanbanTask> tasks = null;

            // Get profile and activity data from MessageBroker
            if (_messageBroker != null)
            {
                // Get profile for avatar
                var profileResult = _messageBroker.GetProfile(terminalName);
                if (profileResult != null && profileResult.Success && profileResult.Profile != null)
                {
                    avatarUrl = profileResult.Profile.AvatarUrl;
                }

                // Get activity for current task
                var activity = _messageBroker.ActivityService?.GetActivity(terminalName);
                if (activity != null)
                {
                    status = activity.Status ?? "idle";
                    activityDescription = activity.Activity;
                    taskId = activity.TaskId;

                    // Get task title if task ID is set
                    if (!string.IsNullOrEmpty(taskId))
                    {
                        tasks ??= _messageBroker.GetTasks();
                        var task = tasks.FirstOrDefault(t => t.Id == taskId);
                        if (task != null)
                        {
                            taskTitle = task.Title;
                        }
                    }
                }
            }
            else
            {
                _debugLogService?.Trace("TerminalDocument", $"UpdateStatusBar: _messageBroker is null, updating with name only: {terminalName}");
            }

            // Look up the project that CONTAINS the working directory, so a task worktree
            // (<root>\.claude\worktrees\<id>\...) shows its project rather than the worktree's
            // folder name (task 19a26090). The statusline drift block already resolved this way;
            // this exact-path match was the one place that did not. If the folder isn't under a
            // registered MT project, fall back to the folder's leaf name so Row 1 still shows
            // something meaningful (not the agent name).
            string projectName = null;
            string projectId = null;
            string projectDescription = null;
            string workDir = GetWorkingDirectory();
            List<MultiTerminal.Models.ProjectRegistryEntry> projects = null;
            if (_messageBroker?.ProjectService != null && !string.IsNullOrEmpty(workDir))
            {
                try
                {
                    projects = _messageBroker.ProjectService.GetAllRegisteredProjects();
                    var matchedEntry = MultiTerminal.Services.ProjectPathResolver.ResolveByContainment(projects, workDir);
                    if (matchedEntry != null)
                    {
                        projectName = matchedEntry.Name;
                        projectId = matchedEntry.Id;
                        // Load full project for description
                        var fullProject = _messageBroker.ProjectService.LoadProject(matchedEntry.Path);
                        if (fullProject != null)
                            projectDescription = fullProject.Description;
                    }
                }
                catch { /* Non-critical — fall back to folder name below */ }
            }
            if (string.IsNullOrEmpty(projectName) && !string.IsNullOrEmpty(workDir))
            {
                projectName = System.IO.Path.GetFileName(workDir.TrimEnd('\\', '/'));
            }

            // "Working on: X" when the active task belongs to another project (Owner decision,
            // task 19a26090). Keyed by the stable identity, not the displayed title, for the same
            // reason the statusline is. The Attention card reads these two properties rather than
            // recomputing them, so the header and the card cannot describe this pane differently.
            string workingOn = null;
            if (_messageBroker != null)
            {
                try
                {
                    // The registry list fetched above (the same source GetProjectsList reads), so
                    // the header does not load the registry twice per refresh.
                    projects ??= _messageBroker.ProjectService?.GetAllRegisteredProjects();
                    tasks ??= _messageBroker.GetTasks();
                    workingOn = MultiTerminal.Services.WorkingOnProject.Resolve(
                        tasks, _originalAgentName ?? terminalName, projectId, projectName,
                        MultiTerminal.Services.WorkingOnProject.NameIndex(projects?.Select(p => (p?.Id, p?.Name))));
                }
                catch (Exception ex)
                {
                    // Non-critical — the marker is simply omitted, but say why.
                    _debugLogService?.Trace("TerminalDocument", $"UpdateStatusBar: working-on marker skipped: {ex.GetType().Name}: {ex.Message}");
                }
            }
            HeaderProjectName = projectName;
            HeaderWorkingOnProject = workingOn;
            string previousSettingsProjectId = SettingsProjectId;
            SettingsProjectId = projectId ?? _launchProjectId;
            _statusBar.SetProjectSettingsAvailable(!string.IsNullOrEmpty(SettingsProjectId));
            if (!string.Equals(previousSettingsProjectId, SettingsProjectId, StringComparison.Ordinal))
                SettingsProjectChanged?.Invoke(this, SettingsProjectId);

            _debugLogService?.Trace("TerminalDocument", $"UpdateStatusBar: Calling _statusBar.UpdateStatus with:");
            _debugLogService?.Trace("TerminalDocument", $"  - terminalName: '{terminalName}'");
            _debugLogService?.Trace("TerminalDocument", $"  - avatarUrl: '{avatarUrl}'");
            _debugLogService?.Trace("TerminalDocument", $"  - activityDescription: '{activityDescription}'");
            _debugLogService?.Trace("TerminalDocument", $"  - taskTitle: '{taskTitle}'");
            _debugLogService?.Trace("TerminalDocument", $"  - taskId: '{taskId}'");
            _debugLogService?.Trace("TerminalDocument", $"  - status: '{status}'");
            _debugLogService?.Trace("TerminalDocument", $"  - projectName: '{projectName}'");

            _statusBar.UpdateStatus(terminalName, avatarUrl, activityDescription, taskTitle, taskId, status, projectName, projectDescription, workingOn);

            _debugLogService?.Trace("TerminalDocument", "_statusBar.UpdateStatus call completed");
        }

        /// <summary>
        /// The project this pane's header last showed: the registered project containing the
        /// session's folder, else the folder's name. Null until the header has rendered once.
        /// Read by the Attention panel so its card names the same project (task 19a26090).
        /// </summary>
        public string HeaderProjectName { get; private set; }

        /// <summary>
        /// The header's "working on" project — the active task's project when it differs from
        /// <see cref="HeaderProjectName"/> — or null (task 19a26090).
        /// </summary>
        public string HeaderWorkingOnProject { get; private set; }

        /// <summary>
        /// The agent this pane belongs to: the stable identity once promoted, else the displayed
        /// title. What the Attention panel matches a card's agent against.
        /// </summary>
        public string PaneAgentName => StatusLineIdentity;

        /// <summary>
        /// This pane's stable key (task d71bb221). Minted once per pane and saved with the session,
        /// unlike <see cref="DocId"/>, which is re-minted every run and so cannot carry a link from
        /// one run to the next. The Attention rail uses it to remember which pane spawned a helper.
        /// </summary>
        public string PaneKey { get; private set; } = Guid.NewGuid().ToString("N");

        /// <summary>
        /// The agent name this pane's helper link was recorded under, or null when the pane is not
        /// a known helper. See <see cref="SetHelperLink"/>.
        /// </summary>
        public string HelperLinkName { get; private set; }

        /// <summary>
        /// The <see cref="PaneKey"/> of the pane that spawned this helper, proven at spawn time, or
        /// null when the spawner was not proven (a helper whose PM is unknown).
        /// </summary>
        public string HelperLinkSpawnerPaneKey { get; private set; }

        /// <summary>
        /// The agent name the spawner pane was running when the link was stamped, or null when the
        /// spawner was unproven (pipeline Run 1). The spawner pane counts as the PM only while it
        /// still runs under this name: a pane is reused and restored, so its key alone does not say
        /// who the PM was.
        /// </summary>
        public string HelperLinkSpawnerName { get; private set; }

        /// <summary>
        /// Restores the key a saved session recorded. Ignores an empty value. The session reader has
        /// already checked it is a well-formed GUID that no other restored pane holds.
        /// </summary>
        internal void RestorePaneKey(string paneKey)
        {
            if (!string.IsNullOrWhiteSpace(paneKey)) PaneKey = paneKey;
        }

        /// <summary>
        /// Records that this pane is a helper running as <paramref name="helperName"/>, spawned by the
        /// pane keyed <paramref name="spawnerPaneKey"/> while it ran as <paramref name="spawnerName"/>
        /// (both null = unproven). A null helper name clears the whole link.
        /// </summary>
        internal void SetHelperLink(string helperName, string spawnerPaneKey, string spawnerName)
        {
            HelperLinkName = string.IsNullOrWhiteSpace(helperName) ? null : helperName;
            HelperLinkSpawnerPaneKey = HelperLinkName == null || string.IsNullOrWhiteSpace(spawnerPaneKey) ? null : spawnerPaneKey;
            HelperLinkSpawnerName = HelperLinkName == null || string.IsNullOrWhiteSpace(spawnerName) ? null : spawnerName;
        }

        /// <summary>True when this pane's CURRENT launch was a <c>spawn_helper</c> spawn.</summary>
        internal bool LaunchedAsHelper => _terminalRole == MultiTerminal.Terminal.TerminalRole.Helper;

        private string _launchSpawnerName;

        /// <summary>
        /// The spawner name this pane's CURRENT launch was started with, or null. Set per launch, so a
        /// reused pane does not keep the last launch's spawner. Used by the helper limit (ticket 6294c8d9)
        /// to count a spawner's helpers that have no project.
        /// </summary>
        internal string LaunchSpawnerName => _launchSpawnerName;

        /// <summary>
        /// The project this pane's CURRENT helper launch counts against for "Max helpers at once" (ticket
        /// 6294c8d9), when that differs from <see cref="LaunchProjectId"/>: a helper spawned into a project
        /// subfolder or task worktree is launched with no project (no project.json there) but still counts
        /// against the registered project that contains its folder. Null otherwise. Reset by
        /// <c>StartTerminal</c>, so a reused pane does not keep it; set by MainForm.OnSpawnRequested in the
        /// same UI-thread call that created the pane.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal string HelperLimitProjectId { get; set; }

        /// <summary>
        /// True when the Owner started this pane's CURRENT launch from the phone (ticket 00166111), so it does
        /// not count toward "Max helpers at once". Set by MainForm.OnSpawnRequested from the gateway route, in
        /// the same UI-thread call that created the pane; reset by <c>StartTerminal</c>.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal bool StartedFromPhone { get; set; }

        /// <summary>
        /// The role this pane's tab shows right now, so the Attention rail's PM tag and the tab's
        /// "(PM)" are one decision (task d71bb221).
        /// </summary>
        internal MultiTerminal.Terminal.TerminalRole DisplayedRole =>
            MultiTerminal.Terminal.TerminalRoles.ForDisplay(_terminalRole, _launchProjectId, _currentProjectId, _currentProjectKnown);

        /// <summary>
        /// Pre-writes a fallback statusline JSON file containing just the folder path
        /// and terminal name. Ensures the header renders something (folder row + model
        /// placeholder) even if the child Claude Code process has a project-level
        /// statusLine override that points elsewhere and never invokes our script.
        /// The real statusline.js overwrites this on its first tick if it runs.
        /// </summary>
        private void WriteFallbackStatusline(string terminalName, string workingDirectory)
        {
            if (string.IsNullOrEmpty(terminalName) || string.IsNullOrEmpty(_docId)) return;

            try
            {
                string folder = workingDirectory ?? "";
                string folderName = string.IsNullOrEmpty(folder)
                    ? ""
                    : Path.GetFileName(folder.TrimEnd('\\', '/'));

                var fallback = new Dictionary<string, object>
                {
                    ["terminalName"] = terminalName,
                    ["model"] = (string)null,
                    ["folder"] = folder,
                    ["folderName"] = folderName,
                    ["contextPct"] = (int?)null,
                    ["quota5h"] = (int?)null,
                    ["quota7d"] = (int?)null,
                    ["pace5h"] = (int?)null,
                    ["pace7d"] = (int?)null,
                    ["resetIn5h"] = (string)null,
                    ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["fallback"] = true
                };

                string filePath = Path.Combine(
                    Path.GetTempPath(),
                    $"mt-statusline-{terminalName}-{_docId}.json");

                File.WriteAllText(filePath, JsonSerializer.Serialize(fallback));
                _debugLogService?.Trace("TerminalDocument.WriteFallbackStatusline", $"Wrote fallback to '{filePath}'");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument.WriteFallbackStatusline", $"Failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Resolves which statusline temp file this pane reads; the rules live on
        /// <see cref="PickStatusLineFile"/>. Returns <c>null</c> when no candidate exists.
        /// </summary>
        private string ResolveStatusLineFilePath(string terminalName)
        {
            var pick = PickStatusLineFile(Path.GetTempPath(), terminalName, _docId,
                _launchedAtMs - StatuslineFreshnessGraceMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            NoteResolvedStatusLinePath(pick.Path, viaFallback: !pick.OwnPane);
            return pick.Path;
        }

        /// <summary>
        /// The statusline file choice, pure over a directory so it is unit-testable (task 19a26090).
        ///
        /// <para><b>1. This pane's own files, found by docId alone.</b> <c>mt-statusline-*-{docId}.json</c>,
        /// most recently written. The docId is minted per pane and injected only into that pane's child,
        /// which writes it into the file name, so these files can only have come from this pane. The
        /// agent-name segment is deliberately NOT part of this match: on 2026-10-01 two panes had the
        /// wrong name and each polled <c>{wrong name}-{own docId}</c>, missed, and fell through to the
        /// name glob below, which handed them a SIBLING's file. Their own correctly named files were
        /// sitting next to it the whole time. A pane relaunched as another agent leaves two own files;
        /// the live one is the most recently written, because the previous agent's process has exited.
        /// Ranked by write time rather than the embedded timestamp so a torn mid-rename read can never
        /// drop the pane's only own file and push it onto the foreign fallback.</para>
        ///
        /// <para><b>2. Only if the pane has no file of its own:</b> the newest
        /// <c>mt-statusline-{name}-*.json</c> by embedded timestamp, above the freshness floor (task
        /// 1ba59334). This is the re-adopt case: after an MT restart a restored pane mints a new docId
        /// while its child keeps writing under the old one. It is the only path that can read another
        /// pane's file, which is why it is last and bounded.</para>
        /// </summary>
        internal static (string Path, bool OwnPane) PickStatusLineFile(string directory, string terminalName, string docId, long freshnessFloorMs, long nowMs)
        {
            if (IsSafeStatusLineSegment(docId))
            {
                try
                {
                    string own = Directory.GetFiles(directory, $"mt-statusline-*-{docId}.json")
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                    if (own != null) return (own, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Fall through to the name-based fallback.
                }
            }

            // Only the fallback glob needs a safe name segment; reject names that could widen
            // the search beyond the intended mt-statusline-{name}-*.json shape.
            if (!IsSafeStatusLineSegment(terminalName)) return (null, false);

            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(directory, $"mt-statusline-{terminalName}-*.json");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return (null, false);
            }

            string newest = null;
            long newestTs = long.MinValue;
            foreach (var path in candidates)
            {
                try
                {
                    string content = ReadAllTextShared(path);
                    if (string.IsNullOrWhiteSpace(content)) continue;
                    using var doc = JsonDocument.Parse(content);
                    if (!doc.RootElement.TryGetProperty("timestamp", out var tsEl) ||
                        tsEl.ValueKind != JsonValueKind.Number) continue;
                    long ts = tsEl.GetInt64();
                    if (ts > nowMs) continue;          // ignore future-dated (skewed/planted) files
                    // Reject stale prior-run / foreign files (task 1ba59334): never show a frozen
                    // value from before this terminal launched. The caller's floor includes a grace
                    // window that admits a render landing just before an MT restart/re-adopt — so a
                    // RESTORED IDLE terminal (whose child may not re-render after re-adopt, codex
                    // adversary MEDIUM) still shows its last-known data — while hours-old stale files
                    // are still rejected.
                    if (ts < freshnessFloorMs) continue;
                    if (ts > newestTs) { newestTs = ts; newest = path; }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
                {
                    // Torn/corrupt/locked sibling — skip it, keep scanning.
                }
            }
            return (newest, false);
        }

        // Last statusline file this instance resolved to — used purely to log the re-adopt
        // transition ONCE (not every 2s poll), keeping the cross-latch path observable without
        // reintroducing per-tick spam (task d14048ef, items C + D).
        private string _lastResolvedStatusLinePath;

        /// <summary>
        /// Records the statusline file this poll resolved to and, on a TRANSITION into the
        /// glob fallback, emits a single tagged trace. Strict per-instance binding means a live
        /// terminal resolves to its own <c>mt-statusline-{name}-{_docId}.json</c>; falling back to
        /// a foreign same-named file is the re-adopt path and is worth a one-line breadcrumb so any
        /// same-name cross-latch is visible. Logs only when the resolved path changes, so a steadily
        /// re-adopted terminal does not spam the log every 2s.
        /// </summary>
        private void NoteResolvedStatusLinePath(string resolved, bool viaFallback)
        {
            if (string.Equals(resolved, _lastResolvedStatusLinePath, StringComparison.OrdinalIgnoreCase))
                return;
            _lastResolvedStatusLinePath = resolved;
            if (viaFallback && resolved != null)
            {
                _debugLogService?.Trace("TerminalDocument", $"[Inst{InstanceId}/Doc{_docId}] statusline re-adopt: bound to foreign file '{System.IO.Path.GetFileName(resolved)}' (own docId file absent)");
            }
        }

        // Last EARLY-RETURN reason this poll logged — lets the silent-doc diagnostics fire once on
        // transition into a skip state (and once on recovery) rather than every 2s tick. Keeps the
        // dup-hunt signal that confirmed this bug while removing the per-tick spam (task d14048ef, item D).
        private string _lastPollSkipReason;

        /// <summary>
        /// Logs a statusline-poll EARLY-RETURN reason, but only when it differs from the last one —
        /// so a doc stuck unable to resolve/read its file logs a single line, not one every 2s.
        /// </summary>
        private void TracePollSkip(string reason)
        {
            if (string.Equals(reason, _lastPollSkipReason, StringComparison.Ordinal)) return;
            _lastPollSkipReason = reason;
            _debugLogService?.Trace("TerminalDocument", $"[Inst{InstanceId}/Doc{_docId}] statusline poll EARLY-RETURN: {reason}");
        }

        /// <summary>
        /// Clears the skip state once the poll can read content again, emitting a one-time
        /// "recovered" breadcrumb if this doc had previously been logging a skip reason.
        /// </summary>
        private void NotePollProgress()
        {
            if (_lastPollSkipReason == null) return;
            _debugLogService?.Trace("TerminalDocument", $"[Inst{InstanceId}/Doc{_docId}] statusline poll RECOVERED (was: {_lastPollSkipReason})");
            _lastPollSkipReason = null;
        }

        /// <summary>
        /// True when <paramref name="s"/> is a safe path segment for the statusline glob:
        /// letters, digits, '-' or '_' only (no separators, ':' or '.'). Matches the shape
        /// of MT terminal names / docIds and keeps the fallback glob confined.
        /// </summary>
        private static bool IsSafeStatusLineSegment(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s)
            {
                // The same alphabet a project-derived identity is built from (6a8d029f).
                if (!MultiTerminal.Services.ProjectLaunchIdentity.IsIdentityChar(c)) return false;
            }
            return true;
        }

        /// <summary>
        /// Reads a file while allowing other processes to concurrently write, rename,
        /// or delete it (FileShare.ReadWrite | FileShare.Delete). statusline.js replaces
        /// these temp files via an atomic write-temp-then-rename; a plain File.ReadAllText
        /// opens with FileShare.Read only, which on Windows blocks that rename-replace
        /// (transient EPERM/EACCES on the writer) and can drop a status/quota update —
        /// the exact cross-process contention the atomic write was meant to eliminate.
        /// Sharing Delete lets the writer's rename succeed while this handle still reads a
        /// consistent snapshot of the pre-rename content.
        /// </summary>
        private static string ReadAllTextShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// The canonical registered project path the Notes/Sessions HUD panes key on, or null when
        /// the project can't be resolved (caller decides the fallback). The logic lives in
        /// <see cref="ProjectNoteKeys.TryResolve"/>, shared with the agent-notes REST endpoint so
        /// both resolve a project to the same note-tab key (task 5d94ac91).
        /// </summary>
        private string TryResolveCanonicalProjectPath(string projectId, string folder)
            => ProjectNoteKeys.TryResolve(_messageBroker?.ProjectDatabase, projectId, folder,
                message => _debugLogService?.Trace("TerminalDocument", message));

        /// <summary>
        /// Starts polling the status line temp file for Claude Code session data.
        /// Called when the terminal identity is known (CustomTitle is set).
        /// </summary>
        public void StartStatusLinePolling()
        {
            if (_statusLineTimer != null) return;

            if (string.IsNullOrEmpty(CustomTitle)) return;

            _statusLineTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    // Read the identity LIVE each tick, not a launch-time capture (ab50355f):
                    // a captured local froze the name forever, so a tab relabeled by a later
                    // registration (identity cross, rename) kept polling — and displaying —
                    // the PRIOR identity's file, which is exactly the "statusline migrated to
                    // another terminal" symptom. StatusLineIdentity (promoted stable name,
                    // else displayed title) keeps a cosmetic tab rename from redirecting the
                    // lookup. The captured generation fences this tick: if the identity
                    // changes mid-tick, the payload is dropped instead of delivered/cached.
                    int identityGen = System.Threading.Volatile.Read(ref _statusLineIdentityGen);
                    // Launch fence for CurrentClaudeSessionId (task ec2ed636), captured BEFORE the
                    // file is read so a launch boundary during this tick rejects the adoption.
                    long claudeLaunchGen = _claudeSession.Generation;
                    string terminalName = StatusLineIdentity;
                    if (string.IsNullOrEmpty(terminalName)) return;

                    // File path is scoped by both terminal name AND docId so sibling
                    // terminals with the same name can't read each other's statusline.
                    // When the docId-scoped file is absent — a terminal restored/re-adopted
                    // after an MT restart, whose child Claude process keeps writing under
                    // the PRIOR instance's docId while this fresh TerminalDocument minted a
                    // new random _docId — fall back to the newest mt-statusline-{name}-*.json
                    // so the banner recovers live instead of staying blank until relaunch.
                    string filePath = ResolveStatusLineFilePath(terminalName);
                    if (filePath == null)
                    {
                        // DIAGNOSTIC (task d14048ef): a doc whose poll can't resolve a file delivers
                        // nothing → rows 2-3 stay hidden. Logging Inst/Doc reveals if the VISIBLE doc
                        // is the silent one. Throttled to log once per transition (item D) so a
                        // permanently-silent orphan doesn't spam the log every 2s.
                        TracePollSkip($"ResolveStatusLineFilePath(name='{terminalName}') returned null");
                        return;
                    }

                    string content = ReadAllTextShared(filePath);
                    if (string.IsNullOrEmpty(content))
                    {
                        TracePollSkip($"file '{System.IO.Path.GetFileName(filePath)}' empty");
                        return;
                    }

                    // Got readable content — clear any prior skip state and log a one-time recovery
                    // breadcrumb if this doc had been silent (item D).
                    NotePollProgress();

                    // Check if either the per-terminal file or shared quota file changed
                    string sharedQuotaPath = Path.Combine(Path.GetTempPath(), "mt-statusline-quota.json");
                    string sharedContent = null;
                    try { if (File.Exists(sharedQuotaPath)) sharedContent = ReadAllTextShared(sharedQuotaPath); } catch { }

                    bool perTerminalChanged = content != _lastStatusLineContent;
                    bool sharedQuotaChanged = sharedContent != null && sharedContent != _lastSharedQuotaContent;

                    // Keep delivering even when content is unchanged until the renderer confirms it
                    // actually un-hid rows 2-3 (task d14048ef). A delivery that raced the WebView's
                    // async ready would otherwise be suppressed by change-detection forever, leaving
                    // the folder + stats bands hidden. Once JS acks (IsStatusLineRendered flips true),
                    // normal change-detection resumes.
                    bool awaitingRender = _statusBar != null && _statusBar.IsInitialized && !_statusBar.IsStatusLineRendered;
                    if (!perTerminalChanged && !sharedQuotaChanged && !awaitingRender) return;

                    _debugLogService?.Trace("TerminalDocument", $"[Inst{InstanceId}/Doc{_docId}] statusline poll delivering (file='{System.IO.Path.GetFileName(filePath)}', changed={perTerminalChanged}, quotaChanged={sharedQuotaChanged}, awaitingRender={awaitingRender})");

                    // Only cache content AFTER successfully delivering to UI thread.
                    // Otherwise, if IsHandleCreated is false on first read, the content
                    // gets cached but never delivered — and subsequent polls skip it.
                    if (!IsHandleCreated || IsDisposed) return;

                    using var doc = JsonDocument.Parse(content);
                    var root = doc.RootElement;

                    string model = root.TryGetProperty("model", out var m) ? m.GetString() : null;
                    string folder = root.TryGetProperty("folder", out var f) ? f.GetString() : null;

                    // If statusline reports the home directory but we have a real project path, use that instead.
                    // Claude Code's first statusline event can report the shell's cwd before navigating to the project.
                    // (Outer guard: only worth the home-dir env lookup when both folder and the starting dir exist.)
                    if (!string.IsNullOrEmpty(folder) && !string.IsNullOrEmpty(_startingWorkingDirectory))
                    {
                        string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        if (string.Equals(folder.TrimEnd('\\', '/'), homeDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        {
                            folder = _startingWorkingDirectory;
                        }
                    }

                    // Folder fallback (task d14048ef, gap #4): the JS leaves row-folder hidden when
                    // `folder` is empty. If the statusline carries no folder yet, use the known
                    // starting working directory so the path band still renders instead of vanishing.
                    if (string.IsNullOrWhiteSpace(folder) && !string.IsNullOrEmpty(_startingWorkingDirectory))
                    {
                        folder = _startingWorkingDirectory;
                    }

                    int? contextPct = root.TryGetProperty("contextPct", out var cp) && cp.ValueKind == JsonValueKind.Number
                        ? cp.GetInt32() : (int?)null;
                    // Token meter (task f2702f69): sessionId + transcriptPath locate this terminal's
                    // Claude transcript JSONL to tail for live token totals.
                    string tokenSessionId = root.TryGetProperty("sessionId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
                        ? sidEl.GetString() : null;
                    string transcriptPath = root.TryGetProperty("transcriptPath", out var tpEl) && tpEl.ValueKind == JsonValueKind.String
                        ? tpEl.GetString() : null;

                    // CurrentClaudeSessionId (task ec2ed636): only from this pane's OWN file (never the
                    // same-name fallback, which is another pane's), only a strict identifier, and only
                    // if the tracker confirms the file was written during the launch still running.
                    if (!string.IsNullOrEmpty(tokenSessionId) && IsSafeStatusLineSegment(tokenSessionId))
                    {
                        long? fileTimestampMs = root.TryGetProperty("timestamp", out var tsEl)
                            && tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetInt64(out long tsVal)
                            ? tsVal : (long?)null;
                        bool ownPaneFile = !string.IsNullOrEmpty(_docId)
                            && Path.GetFileName(filePath).EndsWith("-" + _docId + ".json", StringComparison.OrdinalIgnoreCase);
                        if (_claudeSession.TryAdopt(claudeLaunchGen, tokenSessionId, fileTimestampMs, ownPaneFile, out bool sessionChanged, out string previousSessionId)
                            && sessionChanged)
                        {
                            PostClaudeSessionAdopted(tokenSessionId, previousSessionId, claudeLaunchGen);
                        }
                    }
                    // Read account-level quota from the shared file so all terminals
                    // show identical 5h/7d stats regardless of which one was updated last.
                    int? quota5h = null, quota7d = null, pace5h = null, pace7d = null;
                    string resetIn5h = null;

                    try
                    {
                        // Reuse sharedContent already read during change detection above
                        if (!string.IsNullOrEmpty(sharedContent))
                        {
                            using var sharedDoc = JsonDocument.Parse(sharedContent);
                            var sq = sharedDoc.RootElement;
                            quota5h = sq.TryGetProperty("quota5h", out var sq5) && sq5.ValueKind == JsonValueKind.Number
                                ? sq5.GetInt32() : (int?)null;
                            quota7d = sq.TryGetProperty("quota7d", out var sq7) && sq7.ValueKind == JsonValueKind.Number
                                ? sq7.GetInt32() : (int?)null;
                            pace5h = sq.TryGetProperty("pace5h", out var sp5) && sp5.ValueKind == JsonValueKind.Number
                                ? sp5.GetInt32() : (int?)null;
                            pace7d = sq.TryGetProperty("pace7d", out var sp7) && sp7.ValueKind == JsonValueKind.Number
                                ? sp7.GetInt32() : (int?)null;
                            resetIn5h = sq.TryGetProperty("resetIn5h", out var sr5) && sr5.ValueKind == JsonValueKind.String
                                ? sr5.GetString() : null;
                            _lastSharedQuotaContent = sharedContent;
                        }
                    }
                    catch (Exception sharedEx)
                    {
                        // Shared file may be mid-write; fall back to per-terminal data.
                        // Log it (not silent) so persistent corruption is observable —
                        // a torn write that never self-heals previously left this null
                        // forever, sticking 5h/7d on "--%" for non-Claude terminals.
                        _debugLogService?.Trace("TerminalDocument",
                            $"StatusLinePoll: shared quota parse failed ({sharedEx.Message}); falling back to per-terminal quota");
                    }

                    // Fall back to per-terminal quota if shared file unavailable
                    if (quota5h == null && quota7d == null)
                    {
                        quota5h = root.TryGetProperty("quota5h", out var q5) && q5.ValueKind == JsonValueKind.Number
                            ? q5.GetInt32() : (int?)null;
                        quota7d = root.TryGetProperty("quota7d", out var q7) && q7.ValueKind == JsonValueKind.Number
                            ? q7.GetInt32() : (int?)null;
                        pace5h = root.TryGetProperty("pace5h", out var p5) && p5.ValueKind == JsonValueKind.Number
                            ? p5.GetInt32() : (int?)null;
                        pace7d = root.TryGetProperty("pace7d", out var p7) && p7.ValueKind == JsonValueKind.Number
                            ? p7.GetInt32() : (int?)null;
                        resetIn5h = root.TryGetProperty("resetIn5h", out var r5) && r5.ValueKind == JsonValueKind.String
                            ? r5.GetString() : null;
                    }

                    // --- Token meter (task f2702f69): feed the shared meter from this terminal's
                    // transcript + subagent JSONLs, then snapshot + price for the banner. Reuses this
                    // 2s poll (already UI-marshaled) rather than a separate per-terminal watcher. ---
                    long? tmTotal = null, tmSub = null, tmCache = null;
                    decimal? tmCost = null;
                    double? tmBurn = null;
                    bool tmEstimate = true;
                    bool tmLowerBound = false;
                    var tokenMeter = _messageBroker?.TokenMeter;
                    // SECURITY: tokenSessionId is read from a temp file and used as a PATH SEGMENT in
                    // the subagent rollup below; reject anything that isn't a strict identifier so a
                    // hostile temp file can't traverse via '..' or separators (codex-security HIGH,
                    // mirrors the IsSafeStatusLineSegment gate the docId-scoped poll already uses).
                    if (tokenMeter != null
                        && !string.IsNullOrEmpty(tokenSessionId) && IsSafeStatusLineSegment(tokenSessionId)
                        && !string.IsNullOrEmpty(transcriptPath))
                    {
                        try
                        {
                            tokenMeter.ProcessTranscriptFile(tokenSessionId, transcriptPath, false);

                            // Subagent rollup: tail {claudeProjectFolder}/{sessionId}/subagents/agent-*.jsonl.
                            // Looked for only under the profile THIS pane was launched under (ticket
                            // c8ee0eec): the pane knows its profile, so no other profile's folder is read.
                            try
                            {
                                string claudeFolder = MultiTerminal.Services.SessionLineageService.GetClaudeProjectFolderForProfile(
                                    folder ?? _startingWorkingDirectory, LaunchClaudeProfileName);
                                if (!string.IsNullOrEmpty(claudeFolder))
                                {
                                    string subDir = Path.Combine(claudeFolder, tokenSessionId, "subagents");
                                    if (Directory.Exists(subDir))
                                    {
                                        foreach (string af in Directory.GetFiles(subDir, "agent-*.jsonl"))
                                        {
                                            tokenMeter.ProcessTranscriptFile(tokenSessionId, af, true);
                                        }
                                    }
                                }
                            }
                            catch { /* subagent dir best-effort */ }

                            // If this terminal rolled to a DIFFERENT Claude session (a resume / new
                            // chat in the same tab), evict the previous session's state now rather than
                            // letting it linger until close. [codex-security MEDIUM — session rollover]
                            if (!string.IsNullOrEmpty(_lastTokenSessionId)
                                && !string.Equals(_lastTokenSessionId, tokenSessionId, StringComparison.Ordinal))
                            {
                                tokenMeter.Forget(_lastTokenSessionId);
                            }

                            // Remember for cleanup so the singleton meter can drop this session's
                            // state (accumulator + all file offsets) when the terminal closes.
                            _lastTokenSessionId = tokenSessionId;

                            var snap = tokenMeter.GetSnapshot(tokenSessionId);
                            if (snap != null)
                            {
                                tmTotal = snap.TotalTokens;
                                tmSub = snap.SubagentTokens;
                                tmCache = snap.CacheTokens;
                                tmBurn = snap.TokensPerMinute;
                                // Plan-aware cost: we have NO reliable signal that positively identifies a
                                // metered API key (rate-limit data is optional, absent on older Claude Code
                                // / some runs), and showing exact "$" for a subscription would be a false
                                // billing claim. Default to an ESTIMATE ("~$"); exact pricing is gated on an
                                // explicit plan setting (follow-up). [codex-adversary — don't guess exact]
                                var cost = MultiTerminal.Services.PricingTable.Estimate(
                                    snap.ByModel, MultiTerminal.Services.PricingPlan.Subscription);
                                tmCost = cost.TotalUsd;
                                tmEstimate = cost.IsEstimate;
                                tmLowerBound = cost.HasUnpricedTokens;
                            }
                        }
                        catch (Exception tmEx)
                        {
                            _debugLogService?.Trace("TerminalDocument", $"StatusLinePoll: token meter failed ({tmEx.Message})");
                        }
                    }

                    // Identity fence (ab50355f): if a relabel/promotion landed after this tick
                    // read its identity + file, both the UI delivery and the cache advance
                    // below would apply the PRIOR identity's payload — drop the tick instead;
                    // the next tick (~2s) reads the current identity's file.
                    if (System.Threading.Volatile.Read(ref _statusLineIdentityGen) != identityGen) return;

                    // Marshal to UI thread
                    string folderForUi = folder;
                    BeginInvoke(new Action(() =>
                    {
                        // Re-check on the UI thread: the rename can also land between the
                        // timer-thread fence above and this queued action running.
                        // (Merge d14048ef×ab50355f: the identity re-check MUST stay first — it
                        // early-returns before the branch's diagnostics or any delivery.)
                        if (System.Threading.Volatile.Read(ref _statusLineIdentityGen) != identityGen) return;

                        // DIAGNOSTIC (task d14048ef): on the UI thread, record whether THIS doc is the
                        // active/visible document and the live size of its status bar at delivery time.
                        // If the ACTIVE doc delivers + acks but shows blank, it's a WebView2 paint bug;
                        // if a NON-active (ghost) doc is the only one delivering, it's orphaned-instance.
                        try
                        {
                            bool isActive = DockPanel != null && ReferenceEquals(DockPanel.ActiveDocument, this);
                            _debugLogService?.Trace("TerminalDocument", $"[Inst{InstanceId}/Doc{_docId}] deliver→UI active={isActive} sbVisible={_statusBar?.Visible} sbHeight={_statusBar?.Height} folder='{folderForUi}'");
                        }
                        catch { /* diagnostic only */ }

                        _statusBar?.UpdateStatusLine(model, folderForUi, contextPct, quota5h, quota7d, pace5h, pace7d, resetIn5h);
                        _statusBar?.UpdateTokenMeter(tmTotal, tmCost, tmEstimate, tmLowerBound, tmBurn, tmSub, tmCache);

                        // If Claude Code's real workspace drifts from what the HUD Dashboard
                        // is showing (e.g. because the launch dir came from the stale global
                        // _settings.GetLastDirectory() fallback), push the real folder to the
                        // HUD so its header reflects reality. Look up the matching project so
                        // the dashboard can show name/description too; pass null projectId if
                        // no registered project matches.
                        if (!string.IsNullOrEmpty(folderForUi) &&
                            !string.Equals(folderForUi.TrimEnd('\\', '/'),
                                           (_hudDispatchedFolder ?? "").TrimEnd('\\', '/'),
                                           StringComparison.OrdinalIgnoreCase))
                        {
                            string resolvedProjectId = null;
                            string resolvedProjectName = null;
                            // Did the lookup RUN, as opposed to find nothing? Only a run that completed over a
                            // non-empty registry can turn a null match into "the agent is outside every
                            // registered project"; see the TerminalRoles.ForDisplay doc for why the difference
                            // is load-bearing rather than pedantic.
                            bool projectResolutionRan = false;
                            try
                            {
                                // Containment match (deepest registered root that contains the
                                // folder), not exact-path: an active-task terminal's real cwd is
                                // a worktree under .claude\worktrees\, which never exact-matches
                                // a registered root — the old exact match resolved null here and
                                // unscoped the HUD panels to a cross-project view (task e8c6b52f).
                                var registered = _messageBroker?.ProjectService?.GetAllRegisteredProjects();

                                // An empty/absent registry is "could not answer", not "matched nothing" —
                                // every folder looks unregistered before the project list has loaded.
                                if (registered != null && registered.Count > 0)
                                {
                                    projectResolutionRan = true;

                                    var match = Services.ProjectPathResolver.ResolveByContainment(registered, folderForUi);
                                    if (match != null)
                                    {
                                        resolvedProjectId = match.Id;
                                        resolvedProjectName = match.Name;
                                    }
                                }
                            }
                            catch
                            {
                                // non-critical — fall back to deriving name from path. The throw also means we
                                // never learned where the agent is, so the role must not be re-judged on it.
                                projectResolutionRan = false;
                            }

                            if (string.IsNullOrEmpty(resolvedProjectName))
                            {
                                resolvedProjectName = System.IO.Path.GetFileName(folderForUi.TrimEnd('\\', '/'));
                            }

                            _debugLogService?.Trace("TerminalDocument", $"#PROJ# [TerminalDocument.StatusLinePoll] Instance={InstanceId} DocId='{_docId}' folderForUi='{folderForUi}' resolvedProjectId='{resolvedProjectId}' resolvedProjectName='{resolvedProjectName}' (was _projectName='{_projectName}')");
                            _projectName = resolvedProjectName;
                            // Also refresh the status bar Row 1 so its project-name
                            // title tracks Claude Code's real workspace instead of
                            // the stale launch-dir lookup from StartTerminal.
                            _lastKnownDirectory = folderForUi;
                            // UPGRADE-ONLY scope for the dashboard (same rationale as the TaskHud
                            // guard below): a null resolution means "unregistered folder", not
                            // "no project" — passing it through would unscope the Recent Project
                            // Activity feed into a global all-projects feed (task e8c6b52f).
                            string dashboardProjectId = resolvedProjectId ?? _hudDashboardProjectId;
                            _hudDashboard?.SetProject(dashboardProjectId, folderForUi, resolvedProjectName);
                            _hudDashboardProjectId = dashboardProjectId;
                            _hudKnowledge?.SetProject(resolvedProjectId);
                            // Pass resolvedProjectId — see comment in StartTerminal call site for rationale.
                            _hudGit?.SetProject(resolvedProjectId, folderForUi);
                            // Task HUD tracks the terminal's project too (task f17777d2) —
                            // see comment in StartTerminal call site for rationale.
                            // UPGRADE-ONLY (like Notes/Sessions below): the poll's project match
                            // is exact-path, so cd'ing into a worktree/subfolder resolves null —
                            // passing that through would UNSCOPE the task HUD mid-session and
                            // resurrect the cross-project leak this task fixes. A null here means
                            // "unregistered folder", not "no project"; keep the launch scope.
                            if (!string.IsNullOrEmpty(resolvedProjectId))
                            {
                                _hudTabContainer?.TaskHud?.SetProject(resolvedProjectId);
                            }
                            // Notes/Sessions are per-project: only UPGRADE their key to a
                            // canonical registered project path; never downgrade to a raw
                            // worktree folder (which has no notes and would blank the pane).
                            string canonNotesKey = TryResolveCanonicalProjectPath(resolvedProjectId, folderForUi);
                            if (!string.IsNullOrEmpty(canonNotesKey) &&
                                !string.Equals(canonNotesKey, _hudNotesProjectKey, StringComparison.OrdinalIgnoreCase))
                            {
                                _hudNotesProjectKey = canonNotesKey;
                                _hudNotes?.SetProject(canonNotesKey);
                                _hudSessions?.SetProject(canonNotesKey);
                            }
                            _hudDispatchedFolder = folderForUi;
                            // The tab's project name just moved (above), so the role beside it has to be
                            // re-judged and REPAINTED — task ad7f6721. Nothing here used to rebuild the title
                            // at all, so the tab sat stale until the next broker re-registration and THEN
                            // silently recomposed the old role with the new project name.
                            //
                            // NOT upgrade-only, unlike the HUD scopes above, and that difference is the point:
                            // they must never downgrade because an unresolved folder would unscope a pane into
                            // a global feed (e8c6b52f), whereas this pair has to record a departure faithfully
                            // or the badge outlives the project it belongs to. A no-match under a registry we
                            // could actually read IS a departure; only a lookup that never ran leaves it alone.
                            if (projectResolutionRan)
                            {
                                _currentProjectId = resolvedProjectId;
                                _currentProjectKnown = true;
                            }

                            // Not on a pane that has gone back to the start screen: ShowStartScreen sets the
                            // tab to "Home" but does NOT stop this timer, so an action queued before the
                            // process exited can still be delivered afterwards — and would repaint a dead
                            // pane's tab with the name and role of the session that just ended.
                            if (!_isStartScreenVisible)
                            {
                                // UpdateTabTitle also refreshes the status bar, which is why the explicit
                                // UpdateStatusBar() that used to sit here is gone rather than moved.
                                UpdateTabTitle();
                            }
                            else
                            {
                                // Start screen: keep only the status-bar refresh this block always did. It is
                                // hidden here, so this is inertia rather than need — kept because removing a
                                // pre-existing call is not this ticket's business. The UpdateTaskHudTerminalName
                                // that the other branch reaches is deliberately not replicated: it only pushes
                                // _customTitle, which this action never changes.
                                UpdateStatusBar();
                            }
                        }
                    }));

                    // Advance the change-detection cache ONLY on a genuine content change — never as a
                    // side effect of an awaitingRender-only re-delivery. Caching unconfirmed content here
                    // (set on the timer thread right after the queue-only BeginInvoke) is what let a
                    // raced/stale ack leave change-detection satisfied while the rows were still hidden,
                    // suppressing recovery (pipeline Run-1 debugger HIGH-2). The identity-generation
                    // re-check keeps a stale tick from writing the PRIOR identity's content back over
                    // the cache a rename/promotion just cleared (ab50355f codex-security HIGH).
                    // Nor across a launch boundary (task ec2ed636): a tick that straddled one had its
                    // session-id adoption refused, and caching its content would stop the next tick
                    // re-reading the file, so an idle new session would never be learned.
                    if (perTerminalChanged
                        && System.Threading.Volatile.Read(ref _statusLineIdentityGen) == identityGen
                        && _claudeSession.Generation == claudeLaunchGen)
                    {
                        _lastStatusLineContent = content;
                    }
                }
                catch
                {
                    // Silently ignore parse/IO errors — file may be mid-write
                }
            }, null, 1000, 2000); // Start after 1s, poll every 2s
        }

        /// <summary>
        /// Starts the working-tree dirty poll. Ticks every 10s, refreshes the
        /// HUD header strip + Git tab so working-tree edits that don't touch
        /// <c>.git/</c> (and so don't fire <c>RepoStateChanged</c>) still
        /// surface. Idempotent; also hooks <see cref="Form.Activated"/> for
        /// an on-focus refresh and triggers an immediate refresh on start.
        /// </summary>
        public void StartWorkingTreeDirtyPolling()
        {
            if (_isDisposing) return;
            if (_workingTreeDirtyTimer != null) return;

            _workingTreeDirtyTimer = new System.Windows.Forms.Timer { Interval = 10000 };

            // Only a pane the owner can see refreshes on the timer (task 47d8473b): the strip of a
            // tab behind another tab is not on screen, and becoming the active document refreshes it
            // through Activated below. Every pane polling every 10s was most of MT's CPU.
            _workingTreeDirtyTimer.Tick += (s, e) =>
            {
                if (IsOnScreenForDirtyStrip()) RefreshWorkingTreeDirty();
            };
            _workingTreeDirtyTimer.Start();

            // On-focus refresh — DockContent is a Form, so Activated fires when
            // this docked pane becomes the active document in the dock panel.
            this.Activated += OnDocActivatedForDirtyRefresh;

            // Kick an immediate refresh so the strip reflects current state
            // without waiting 10s for the first tick.
            RefreshWorkingTreeDirty();
        }

        /// <summary>
        /// Stops the working-tree dirty poll and unsubscribes the focus handler.
        /// </summary>
        public void StopWorkingTreeDirtyPolling()
        {
            if (_workingTreeDirtyTimer != null)
            {
                _workingTreeDirtyTimer.Stop();
                _workingTreeDirtyTimer.Dispose();
                _workingTreeDirtyTimer = null;
            }
            this.Activated -= OnDocActivatedForDirtyRefresh;
        }

        private void OnDocActivatedForDirtyRefresh(object sender, EventArgs e)
        {
            RefreshWorkingTreeDirty();
        }

        /// <summary>How old a shared worktree list the dirty strip accepts (task 47d8473b).</summary>
        private static readonly TimeSpan WorkingTreeListMaxAge = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Whether this pane's HUD strip is on screen: visible, not minimized with the main window,
        /// and the selected tab of its dock pane (a floating or sole pane counts as selected).
        /// </summary>
        private bool IsOnScreenForDirtyStrip()
        {
            if (_isDisposing || IsDisposed || !Visible) return false;
            if (DockPanel?.FindForm() is Form host && host.WindowState == FormWindowState.Minimized) return false;
            var pane = Pane;
            return pane == null || ReferenceEquals(pane.ActiveContent, this);
        }

        /// <summary>
        /// Computes the working-tree dirty count + current branch on a
        /// background thread and pushes the result to the HUD strip. Also
        /// kicks the Git tab to refresh so its per-worktree dirty counts
        /// stay live. Guarded by a single-flight flag so slow git operations
        /// don't pile up on the thread pool.
        /// </summary>
        private void RefreshWorkingTreeDirty()
        {
            if (_isDisposing) return;
            if (_workingTreeRefreshInFlight) return;

            string folder = _hudDispatchedFolder;
            var broker = _messageBroker;
            if (string.IsNullOrEmpty(folder) || broker == null) return;

            _workingTreeRefreshInFlight = true;
            System.Threading.Tasks.Task.Run(async () =>
            {
                int count = 0;
                string branch = "";
                string aggregateText = null;
                try
                {
                    var svc = broker.GitRepos?.GetOrCreate(folder);
                    if (svc != null)
                    {
                        count = svc.GetWorkingTreeSummaryCount();
                        branch = svc.CurrentBranch ?? "";
                    }

                    // Aggregate roll-up across ALL worktrees of this repo so the
                    // top dirty strip mirrors the Git tab's panel header
                    // ("5 uncommitted · 1 master · 4 worktrees (2)") instead of
                    // showing only the count for this terminal's bound worktree.
                    // Falls back to the single-worktree path if the list service
                    // isn't wired or returns no entries.
                    //
                    // **MUST mirror the format in Controls/HudGitPanel/hud-git.html
                    // renderUnifiedTree (~line 1610) — that helper builds the same
                    // string from the git_state_tree payload for the panel header.
                    // If you change the parts order/separators here, change them
                    // there too (cycle-5 dedup note).
                    var wtList = broker.WorktreeList;
                    if (wtList != null)
                    {
                        var entries = await wtList.GetWorktreesForRepoAsync(folder, WorkingTreeListMaxAge).ConfigureAwait(false);
                        if (entries != null && entries.Count > 0)
                        {
                            int mainDirty = 0;
                            int nonMainDirty = 0;
                            int nonMainDirtyTrees = 0;
                            string mainBranchLabel = "master";
                            foreach (var e in entries)
                            {
                                if (e == null) continue;
                                if (e.IsMain)
                                {
                                    mainDirty = e.DirtyCount;
                                    if (!string.IsNullOrEmpty(e.Branch)) mainBranchLabel = e.Branch;
                                }
                                else if (e.DirtyCount > 0)
                                {
                                    nonMainDirty += e.DirtyCount;
                                    nonMainDirtyTrees++;
                                }
                            }
                            int totalDirty = mainDirty + nonMainDirty;
                            count = totalDirty;
                            if (totalDirty > 0)
                            {
                                var parts = new System.Collections.Generic.List<string> { totalDirty + " uncommitted" };
                                if (mainDirty > 0) parts.Add(mainDirty + " " + mainBranchLabel);
                                if (nonMainDirtyTrees > 0)
                                {
                                    parts.Add(nonMainDirty + " worktree" + (nonMainDirtyTrees == 1 ? "" : "s")
                                        + " (" + nonMainDirtyTrees + ")");
                                }
                                aggregateText = string.Join(" · ", parts);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _debugLogService?.Trace("TerminalDocument.RefreshWorkingTreeDirty", $"{ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    _workingTreeRefreshInFlight = false;
                }

                try
                {
                    _hudTabContainer?.SetWorkingTreeDirty(count, branch, aggregateText);
                    _hudGit?.RequestRefresh(WorkingTreeListMaxAge);
                }
                catch { }
            });
        }

        /// <summary>
        /// Stops the status line polling timer.
        /// </summary>
        public void StopStatusLinePolling()
        {
            _statusLineTimer?.Dispose();
            _statusLineTimer = null;

            // Drop this terminal's session from the shared token meter so the singleton doesn't
            // retain every session for the app's lifetime (task f2702f69 — bounded retention).
            try
            {
                _messageBroker?.TokenMeter?.Forget(_lastTokenSessionId);
            }
            catch { /* best-effort */ }

            // Delete this terminal's scoped statusline files so %TEMP% doesn't accumulate
            // orphans. Clean up under BOTH identities when they differ (ab50355f Run-2
            // codex-security MEDIUM): polling follows StatusLineIdentity (the promoted name),
            // so a promoted tab cosmetically renamed would otherwise leave its ACTIVE file
            // behind under the promoted name — briefly adoptable by a later same-name
            // terminal via the newest-glob fallback. Safe-segment gated so a hostile title
            // can't traverse the delete path. Best-effort — missing/locked file is fine.
            try
            {
                if (!string.IsNullOrEmpty(_docId))
                {
                    var cleanupNames = new[] { StatusLineIdentity, CustomTitle };
                    foreach (string name in cleanupNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!IsSafeStatusLineSegment(name)) continue;
                        string filePath = Path.Combine(Path.GetTempPath(), $"mt-statusline-{name}-{_docId}.json");
                        if (File.Exists(filePath)) File.Delete(filePath);
                    }
                }
            }
            catch { /* best-effort cleanup */ }
        }

        /// <summary>
        /// Handles the Open Folder button click from the status bar.
        /// Opens the folder in Windows Explorer.
        /// </summary>
        private void OnOpenFolderRequested(object sender, string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;

            try
            {
                if (Directory.Exists(folderPath))
                {
                    Process.Start("explorer.exe", folderPath);
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalDocument", $"Failed to open folder: {ex.Message}");
            }
        }

        // --- Drag-and-drop from kanban board ---

        private Color? _originalBackColor;

        private bool TryParseTaskDragData(IDataObject data, out string taskId, out string title)
        {
            // Primary: use side-channel from TasksPanelControl (WebView2 postMessage)
            // WebView2 doesn't reliably pass HTML5 dataTransfer to WinForms OLE drag-drop
            if (TasksPanelControl.TryGetPendingDragData(out taskId, out title))
                return true;

            // Fallback: try OLE data (in case it works on some WebView2 versions)
            taskId = null;
            title = null;
            if (!data.GetDataPresent(DataFormats.Text)) return false;

            var text = data.GetData(DataFormats.Text) as string;
            if (string.IsNullOrEmpty(text)) return false;

            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("source", out var src) && src.GetString() == "multiterminal-kanban")
                {
                    taskId = root.GetProperty("taskId").GetString();
                    title = root.TryGetProperty("title", out var t) ? t.GetString() : "";
                    return !string.IsNullOrEmpty(taskId);
                }
            }
            catch { /* not JSON or wrong shape — not a kanban drag */ }

            return false;
        }

        private void OnTaskDragEnter(object sender, DragEventArgs e)
        {
            if (TryParseTaskDragData(e.Data, out _, out _))
            {
                e.Effect = DragDropEffects.Move | DragDropEffects.Copy;
                ShowDropHighlight();
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        private void OnTaskDragOver(object sender, DragEventArgs e)
        {
            e.Effect = TryParseTaskDragData(e.Data, out _, out _)
                ? DragDropEffects.Move | DragDropEffects.Copy
                : DragDropEffects.None;
        }

        private void OnTaskDragLeave(object sender, EventArgs e)
        {
            HideDropHighlight();
        }

        private void OnTaskDragDrop(object sender, DragEventArgs e)
        {
            HideDropHighlight();

            if (TryParseTaskDragData(e.Data, out var taskId, out var title))
            {
                TasksPanelControl.ClearPendingDragData();
                TaskDropped?.Invoke(this, new TaskDroppedEventArgs(taskId, title));
            }
        }

        private void ShowSpeakerState()
        {
            if (_speakerButton == null) return;
            _speakerButton.Text = _speaksReplies ? "\U0001F50A" : "\U0001F507";
            bool pulsing = _speakerPulse?.Enabled == true;
            _speakerButton.BackColor = pulsing && _speakerPulseBright
                ? (_speakerOnDark ? Color.FromArgb(40, 70, 110) : Color.FromArgb(200, 222, 250))
                : Color.Transparent;
            _speakerButton.ForeColor = _speakerProblem != null ? (_speakerOnDark ? Color.FromArgb(255, 180, 60) : Color.FromArgb(180, 95, 0))
                : _speaksReplies ? (_speakerOnDark ? Color.FromArgb(80, 180, 255) : Color.FromArgb(0, 95, 185))
                : (_speakerOnDark ? Color.FromArgb(140, 140, 160) : Color.FromArgb(120, 120, 140));
            _speakerToolTip.SetToolTip(_speakerButton, _speakerProblem != null ? "Speech stopped. " + _speakerProblem
                : (_speaksReplies ? "Replies are spoken. Click to turn off." : "Speak replies aloud.")
                    + (string.IsNullOrEmpty(_speakerVoiceName) ? string.Empty : "\nVoice: " + _speakerVoiceName + " (right-click to change)"));
        }

        private void ShowDropHighlight()
        {
            if (_originalBackColor.HasValue) return; // already highlighted
            _originalBackColor = _dropZone.BackColor;
            _dropZone.BackColor = Color.FromArgb(30, 80, 160);
            _dropZoneLabel.ForeColor = Color.White;
            _dropZoneLabel.Text = "\u2193 Drop to assign task";
        }

        private void HideDropHighlight()
        {
            if (!_originalBackColor.HasValue) return;
            _dropZone.BackColor = _originalBackColor.Value;
            _dropZoneLabel.ForeColor = Color.FromArgb(140, 140, 160);
            _dropZoneLabel.Text = "\u2193 Drop task here";
            _originalBackColor = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Prevent stray splitter events from saving bogus ratios during teardown
                _isDisposing = true;
                _suppressSplitterEvents = true;

                // Diagnostic: confirms whether the normal tab-close path reaches Dispose. If a tab
                // is closed but this never logs, DockPanelSuite skipped Dispose and the ContentRemoved
                // hook in MainForm is what tore the terminal down instead (task a9435da9).
                _debugLogService?.Info("TerminalDocument", $"Dispose docId={_docId} name='{CustomTitle}' terminalStarted={_isTerminalStarted}");

                _tabContextMenu?.Dispose();
                _tabContextMenu = null;

                // Unregister terminal from broker so the team leader name is released
                if (_messageBroker != null && !string.IsNullOrEmpty(_docId))
                {
                    _messageBroker.UnregisterTerminal(_docId);
                }

                StopStatusLinePolling();
                StopWorkingTreeDirtyPolling();

                _projectFileWatcher?.Dispose();
                _projectFileWatcher = null;

                if (_startScreen != null)
                {
                    _startScreen.Dispose();
                    _startScreen = null;
                }

                // Unsubscribe from activity updates
                if (_messageBroker?.ActivityService != null)
                {
                    _messageBroker.ActivityService.ActivityUpdated -= OnActivityUpdated;
                }

                // Unsubscribe from remoteMode change notifications
                if (_messageBroker != null)
                {
                    _messageBroker.RemoteModeChanged -= OnRemoteModeChanged;
                    _messageBroker.TaskActiveChanged -= OnBrokerTaskActiveChanged;
                }

                // Unsubscribe splitter events BEFORE disposing child controls
                // to prevent WinForms layout changes from firing save events
                if (_terminalHudSplitter != null)
                {
                    _terminalHudSplitter.SizeChanged -= OnHudSplitterSizeChanged;
                    _terminalHudSplitter.SplitterMoved -= OnHudSplitterMoved;
                }

                if (_hudTabContainer != null)
                {
                    _hudTabContainer.Dispose();
                    _hudTabContainer = null;
                }

                if (_dropZone != null)
                {
                    _dropZone.Dispose();
                    _dropZone = null;
                    _dropZoneLabel = null;
                    _speakerButton = null; // disposed with the drop zone
                    _speakerToolTip?.Dispose();
                    _speakerPulse?.Dispose();
                    _speakerPulse = null;
                    _speakerToolTip = null;
                }

                if (_statusBarSplitter != null)
                {
                    _statusBarSplitter.SplitterMoved -= OnStatusBarSplitterMoved;
                    _statusBarSplitter.Dispose();
                    _statusBarSplitter = null;
                }

                if (_statusBar != null)
                {
                    _statusBar.Dispose();
                    _statusBar = null;
                }

                if (_agentPanelSanityTimer != null)
                {
                    _agentPanelSanityTimer.Stop();
                    _agentPanelSanityTimer.Dispose();
                    _agentPanelSanityTimer = null;
                }

                if (_embeddedAgentPanel != null)
                {
                    _embeddedAgentPanel.Dispose();
                    _embeddedAgentPanel = null;
                }

                if (_terminalAgentSplitter != null)
                {
                    _terminalAgentSplitter.SizeChanged -= OnSplitterSizeChanged;
                    _terminalAgentSplitter.SplitterMoved -= OnAgentSplitterMoved;
                    _terminalAgentSplitter.Dispose();
                    _terminalAgentSplitter = null;
                }

                if (_terminal != null)
                {
                    _terminal.TitleChanged -= OnTerminalTitleChanged;
                    _terminal.ProcessExited -= OnTerminalProcessExited;
                    _terminal.ContextMenuRequested -= OnTerminalContextMenuRequested;
                    _terminal.ContextMenuDismissRequested -= OnTerminalContextMenuDismissRequested;
                    _terminal.ReturnToStartScreenRequested -= OnTerminalReturnToStartScreenRequested;
                    _terminal.Stop();
                    _terminal.Dispose();
                    _terminal = null;
                }

                _claudeSession.EndLaunch();   // task ec2ed636
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Gets the persist string for layout serialization: the type name and this pane's
        /// <see cref="PaneKey"/>, so the restore pairs the entry with its saved session by key (GH #74).
        /// </summary>
        protected override string GetPersistString()
        {
            return TerminalPersistString.For(PaneKey);
        }
    }

    /// <summary>
    /// Which Claude session is running in one pane right now (task ec2ed636), behind
    /// <see cref="TerminalDocument.CurrentClaudeSessionId"/>. Pure, so the launch fencing is testable
    /// without a WebView2-backed document.
    ///
    /// <para>The statusline poll runs on a thread-pool timer while launches begin and end on the UI
    /// thread, and the previous process's statusline file stays on disk after it exits. Three
    /// fences keep a dead session from being reported as running:</para>
    /// <list type="bullet">
    /// <item>a generation bumped at every launch boundary, which the poll captures before reading the
    /// file, so a tick that straddles a boundary adopts nothing;</item>
    /// <item>an active flag, so a tick that starts after an exit cannot adopt from the leftover file;</item>
    /// <item>the launch start time, so a new launch cannot adopt the previous process's file before
    /// its own Claude has written one.</item>
    /// </list>
    /// <para>Writes are under one lock; <see cref="SessionId"/> is a volatile read.</para>
    /// </summary>
    internal sealed class ClaudeSessionTracker
    {
        private readonly object _gate = new object();
        private long _generation;
        private bool _launchActive;
        private long _launchStartedMs;
        private volatile string _sessionId;
        private volatile string _pendingResumeId;

        /// <summary>The adopted session id of the running launch, or <c>null</c>.</summary>
        public string SessionId => _sessionId;

        /// <summary>
        /// The session the running launch was started to resume (<c>--resume &lt;id&gt;</c>), recorded at
        /// <see cref="BeginLaunch"/> so the launch prompt treats it as live BEFORE the statusline has
        /// reported anything (pipeline Run 1: two quick resumes of one old session). Cleared when the
        /// launch ends, and when a DIFFERENT session id is adopted (the resume forked or the user
        /// switched session); kept when the same id is adopted.
        /// </summary>
        public string PendingResumeSessionId => _pendingResumeId;

        /// <summary>The running launch's start time (Unix ms), or <c>null</c> when no launch is active.</summary>
        public long? ActiveLaunchStartedMs
        {
            get { lock (_gate) { return _launchActive ? _launchStartedMs : (long?)null; } }
        }

        /// <summary>Changes at every <see cref="BeginLaunch"/> and <see cref="EndLaunch"/>.</summary>
        public long Generation
        {
            get { lock (_gate) { return _generation; } }
        }

        /// <summary>
        /// A launch has started at <paramref name="nowMs"/> (Unix ms); no session is known yet. A launch
        /// that resumes a session passes its id as <paramref name="resumeSessionId"/>.
        /// </summary>
        public void BeginLaunch(long nowMs, string resumeSessionId = null)
        {
            lock (_gate)
            {
                _generation++;
                _launchActive = true;
                _launchStartedMs = nowMs;
                _sessionId = null;
                _pendingResumeId = string.IsNullOrWhiteSpace(resumeSessionId) ? null : resumeSessionId.Trim();
            }
        }

        /// <summary>The launch's process has ended (or is being stopped); no session is running.</summary>
        public void EndLaunch()
        {
            lock (_gate)
            {
                _generation++;
                _launchActive = false;
                _sessionId = null;
                _pendingResumeId = null;
            }
        }

        /// <summary>
        /// Adopts <paramref name="sessionId"/> as the running session if, and only if, the generation
        /// is still <paramref name="observedGeneration"/>, a launch is active, the file is this pane's
        /// own, and it was written no earlier than the launch started. Returns whether it adopted.
        /// </summary>
        public bool TryAdopt(long observedGeneration, string sessionId, long? fileTimestampMs, bool ownPaneFile)
            => TryAdopt(observedGeneration, sessionId, fileTimestampMs, ownPaneFile, out _, out _);

        /// <summary>
        /// <see cref="TryAdopt(long, string, long?, bool)"/>, also reporting whether the adoption CHANGED
        /// the running session (task 7d20e94c item 1). <paramref name="changed"/> is true only when it
        /// adopted AND the id differs (ordinal-ignore-case, the comparison the resume reservation uses)
        /// from the one held just before; <paramref name="previousSessionId"/> is that id, which is
        /// <c>null</c> for the first adoption of a launch because <see cref="BeginLaunch"/> forgets the
        /// last launch's session. The statusline re-reports the same id on every refresh, so this is
        /// what lets the pane raise <see cref="TerminalDocument.ClaudeSessionAdopted"/> once per change.
        /// Both outs are decided under the same lock as the write, so two racing ticks cannot both see
        /// one change.
        /// </summary>
        public bool TryAdopt(long observedGeneration, string sessionId, long? fileTimestampMs, bool ownPaneFile, out bool changed, out string previousSessionId)
        {
            changed = false;
            previousSessionId = null;
            if (string.IsNullOrEmpty(sessionId) || !ownPaneFile || fileTimestampMs == null) return false;
            lock (_gate)
            {
                if (observedGeneration != _generation || !_launchActive || fileTimestampMs.Value < _launchStartedMs)
                    return false;
                previousSessionId = _sessionId;
                changed = !string.Equals(previousSessionId, sessionId, StringComparison.OrdinalIgnoreCase);
                _sessionId = sessionId;
                if (_pendingResumeId != null && !string.Equals(_pendingResumeId, sessionId, StringComparison.OrdinalIgnoreCase))
                    _pendingResumeId = null;
                return true;
            }
        }
    }

    /// <summary>Args of <see cref="TerminalDocument.LaunchBegan"/> (task 7d20e94c item 1). Immutable.</summary>
    public sealed class PaneLaunchBeganEventArgs : EventArgs
    {
        /// <summary>The pane's DocId.</summary>
        public string DocId { get; }

        /// <summary>The launch identity the pane adopted; <c>null</c> when the launch had no name (or the Unassigned placeholder).</summary>
        public string TerminalName { get; }

        /// <summary>The working directory passed to StartTerminal, as given (may be null).</summary>
        public string WorkingDirectory { get; }

        /// <summary>The project id the launch carried; <c>null</c> for a launch with no project (e.g. "Launch as...").</summary>
        public string ProjectId { get; }

        /// <summary>A <see cref="PaneLaunchKind"/> value.</summary>
        public string Kind { get; }

        /// <summary>The session this launch resumes (trimmed), or <c>null</c> for a new session.</summary>
        public string ResumeSessionId { get; }

        /// <summary>
        /// The pane's Claude-session launch generation for this launch (pipeline Run 1): a
        /// <see cref="ClaudeSessionAdoptedEventArgs"/> carrying another generation belongs to another launch.
        /// </summary>
        public long LaunchGeneration { get; }

        public PaneLaunchBeganEventArgs(string docId, string terminalName, string workingDirectory, string projectId, string kind, string resumeSessionId, long launchGeneration)
        {
            DocId = docId;
            TerminalName = terminalName;
            WorkingDirectory = workingDirectory;
            ProjectId = projectId;
            Kind = kind;
            ResumeSessionId = resumeSessionId;
            LaunchGeneration = launchGeneration;
        }
    }

    /// <summary>Args of <see cref="TerminalDocument.BatchCloseRequested"/> (task 7d20e94c item 8 review fix). Immutable.</summary>
    public sealed class PaneBatchCloseRequestedEventArgs : EventArgs
    {
        public PaneBatchCloseRequestedEventArgs(IReadOnlyList<TerminalDocument> panes)
        {
            Panes = panes ?? Array.Empty<TerminalDocument>();
        }

        /// <summary>The panes to close, in tab order.</summary>
        public IReadOnlyList<TerminalDocument> Panes { get; }
    }

    /// <summary>Args of <see cref="TerminalDocument.ClaudeSessionAdopted"/> (task 7d20e94c item 1). Immutable.</summary>
    public sealed class ClaudeSessionAdoptedEventArgs : EventArgs
    {
        /// <summary>The pane's DocId.</summary>
        public string DocId { get; }

        /// <summary>The newly adopted session id (never null or empty).</summary>
        public string SessionId { get; }

        /// <summary>The id held just before within the same launch; <c>null</c> for a launch's first adoption.</summary>
        public string PreviousSessionId { get; }

        /// <summary>
        /// The launch generation the adoption was made under (pipeline Run 1). The event is posted, so a
        /// subscriber compares this with the launch it holds and drops an adoption of an earlier launch.
        /// </summary>
        public long LaunchGeneration { get; }

        public ClaudeSessionAdoptedEventArgs(string docId, string sessionId, string previousSessionId, long launchGeneration)
        {
            DocId = docId;
            SessionId = sessionId;
            PreviousSessionId = previousSessionId;
            LaunchGeneration = launchGeneration;
        }
    }

    /// <summary>
    /// Event args for save prompt request from terminal context menu.
    /// </summary>
    public class SavePromptRequestEventArgs : EventArgs
    {
        public string SelectedText { get; }
        public SavePromptRequestEventArgs(string selectedText)
        {
            SelectedText = selectedText;
        }
    }

    /// <summary>
    /// Event args for launching a terminal with a specific identity.
    /// </summary>
    public class LaunchAsIdentityEventArgs : EventArgs
    {
        public string IdentityName { get; }
        public LaunchAsIdentityEventArgs(string identityName)
        {
            IdentityName = identityName;
        }
    }

    /// <summary>
    /// Event args for directory change in terminal.
    /// </summary>
    public class DirectoryChangedEventArgs : EventArgs
    {
        public string Directory { get; }
        public DirectoryChangedEventArgs(string directory)
        {
            Directory = directory;
        }
    }

    /// <summary>
    /// Event args for a kanban task dropped onto a terminal.
    /// </summary>
    public class TaskDroppedEventArgs : EventArgs
    {
        public string TaskId { get; }
        public string Title { get; }
        public TaskDroppedEventArgs(string taskId, string title)
        {
            TaskId = taskId;
            Title = title;
        }
    }
}
