using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Interop;
using MultiTerminal.ActivityPanel;
using MultiTerminal.ChatPanel;
using MultiTerminal.TasksPanel;
using MultiTerminal.Controls;
using MultiTerminal.Dialogs;
using MultiTerminal.Docking;
using MultiTerminal.API;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Panels;
using MultiTerminal.Services;
using MultiTerminal.Services.Startup;
using MultiTerminal.InboxPanel;
using MultiTerminal.TaskLifecycleBoard;
using MultiTerminal.Terminal; // For FontSizeChangedEventArgs
using MultiTerminal.AgentPanel;
using MultiTerminal.StartScreen;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal
{
    /// <summary>
    /// Main application form with dockable terminal panels.
    /// </summary>
    public partial class MainForm : Form
    {
        private DockPanel _dockPanel;
        private ToolStrip _toolStrip; // Legacy — kept for fallback, replaced by _dashboardHeader
        private DashboardHeader.DashboardHeaderControl _dashboardHeader;
        private SettingsService _settings;
        private GridLayoutManager _gridManager;
        private TerminalTheme _currentTheme = TerminalTheme.Dark;
        // CA2213 pragma rationale for the field block below:
        // - ToolStrip* buttons are added to _toolStrip.Items and disposed transitively via _toolStrip?.Dispose() in Dispose(bool).
        // - *PanelDocument fields are DockContent panels registered with _dockPanel; disposed transitively via _dockPanel?.Dispose() in Dispose(bool).
        // - _lastActiveTerminal is a borrowed reference (points to whichever TerminalDocument is currently active); not owned.
        // - _mcpServer is deliberately not disposed here because OnFormClosing already called StopAsync; a second dispose would deadlock the UI thread.
        // - _projectService has explicit disposal added to Dispose(bool) below; the pragma is a no-op on it.
#pragma warning disable CA2213
        private ToolStripButton _themeButton;
        private ToolStripDropDownButton _gridDropdown;
        private ToolStripButton _settingsButton;
        private ToolStripButton _aboutButton;
        private PromptService _promptService;
        private ProjectService _projectService;
        private ToolStripDropDownButton _recentFoldersDropdown;
        private TerminalDocument _lastActiveTerminal;

        /// <summary>Floating windows already wired for <see cref="RestoreTerminalFocusOnActivate"/> (task 76a9d71a).</summary>
        private readonly HashSet<Form> _activationHookedWindows = new HashSet<Form>();
        private Models.Project _currentProject;

        // REST API Server for inter-terminal communication
        private MultiTerminalRestServer _mcpServer;
        // MultiRemote phone-gateway in-process host (Phase 2, task ca6c5344) — second,
        // independent Kestrel on :5100 serving the PWA. Started alongside the REST server.
        private MultiTerminal.API.Gateway.MultiRemoteGatewayHost _remoteGateway;
        private ChatPanelDocument _chatPanel;
        private SessionIndexingService _sessionIndexingService;
        private TaskDatabase _chatTaskDatabase; // Used for chat message persistence
        private OwnerProfileService _ownerProfileService;
        private SourceControlAccountService _sourceControlAccountService;
        private readonly Dictionary<string, TerminalDocument> _terminalDocMap = new();
        private ToolStripButton _chatPanelButton;
        private ToolStripButton _chatHistoryButton;
        private ToolStripButton _helpButton;
        private ActivityPanelDocument _activityPanel;
        private ToolStripButton _activityPanelButton;
        private TasksPanelDocument _tasksPanel;
        private ToolStripButton _tasksPanelButton;
        private DebugPanel _debugPanel;
        private ToolStripButton _debugPanelButton;
        private DebugLogService _debugLogService;

        // Phase 4 Track 3 worktree janitor — periodic 5-min sweep with 30-sec
        // startup delay. Disposed in OnFormClosing.
        private System.Threading.Timer _worktreeJanitorTimer;
        // Task 94356803: routes DELIVERED actionable janitor findings to the affected
        // project's team-lead inbox (+ phone push for the severe tier). Constructed in
        // StartWorktreeJanitor; stateless, nothing to dispose.
        private Services.JanitorAlertService _janitorAlerts;
        // fa1101db R2b idle-auto-on watcher — periodic 60s check. Disposed in OnFormClosing.
        private System.Threading.Timer _idleRemoteModeTimer;
        private ProfilePanel.ProfilePanelDocument _profilePanel;
        private ToolStripButton _profilePanelButton;
        private InboxPanelDocument _inboxPanel;
        private ToolStripButton _inboxPanelButton;
        private AttentionPanel.AttentionPanelDocument _attentionPanel;
        private OfficePanel.OfficePanelDocument _officePanel;
        private ToolStripButton _officePanelButton;
        private ToolStripButton _agentPanelButton;
        private ToolStripButton _hudButton;
        private readonly Dictionary<string, AgentProcess> _agentProcessMap = new();
        private readonly Dictionary<string, (AgentPanelControl Control, Panel Slot, TerminalDocument Terminal)> _embeddedAgentMap = new();
        private TeamWatcherService _teamWatcher;
        private Services.CodeGraphWatcher _codeGraphWatcher;

        /// <summary>
        /// Feeds observed tool activity into the attention rail (task edcdcdd5).
        /// </summary>
        /// <remarks>
        /// Task 2289bb8a built the whole clear path and never called it, so blocks set and never
        /// cleared and <c>Working</c> was unreachable. This field IS that missing caller — if it is
        /// ever left unconstructed again, the rail silently reverts to showing frozen state.
        /// </remarks>
        private MCPServer.Services.AgentActivityWatcher _agentActivityWatcher;
        private MCPServer.Services.TerminalLivenessReaper _terminalLivenessReaper;
        private FilePreviewPanel.FilePreviewPanelDocument _filePreviewPanel;
        private ToolStripButton _filePreviewPanelButton;
#pragma warning restore CA2213

        // Companion process manager — auto-launches external services on startup
        private Services.CompanionProcessManager _companionManager;

        // Shared project database for start screen — created once, disposed with form
        private Services.ProjectDatabase _sharedProjectDatabase;

        // MCP config service — generates .mcp.json for projects from the registry
        private Services.McpConfigService _mcpConfigService;

        // Gateway integration service — syncs MCP servers to the gateway's SQLite DB
        private Services.GatewayIntegrationService _gatewayService;

        // Oracle — always-on advisory agent (no project, no coding)
        private OracleService _oracleService;

        // Message injection queue to prevent focus race conditions
        private readonly Queue<(string messageId, string recipientId, string sender, string message, TaskCompletionSource<bool> completion)> _messageQueue = new();
        private bool _injectionInProgress = false;
        private readonly object _injectionLock = new object();
        private readonly object _terminalDocMapLock = new object();

        // Reverse map: agent name → terminal document (populated on terminal registration)
        private readonly Dictionary<string, TerminalDocument> _agentNameToTerminalDoc = new(StringComparer.OrdinalIgnoreCase);

        // Message deduplication cache - tracks recently delivered message IDs to prevent duplicates
        private readonly Dictionary<string, DateTime> _deliveredMessageCache = new Dictionary<string, DateTime>();
        private readonly object _deduplicationLock = new object();

        // Ticket 0ff1b520 item 4. Native delivery into a live Claude Code session, tried ahead of the
        // channel in OnMcpMessageDelivery. Interface-typed on purpose: everything that knows what the
        // unpublished wire protocol looks like lives behind this one seam, in NamedPipeSessionInjector.
        private MultiTerminal.MCPServer.Services.ISessionMessageInjector _sessionInjector;
        private const int DeduplicationCacheMinutes = 5; // Keep delivered message IDs for 5 minutes

        // For session restore with XML layout. Each terminal entry of the layout takes its saved
        // session from the pairing, by pane key where it has one (GH #74).
        private TerminalRestorePairing _terminalRestorePairing;
        private List<TerminalSessionInfo> _pendingTerminalSessions;

        // The terminal the focus borders and Attention rail were last moved to, by the active-pane
        // events or a click into a terminal body (GH #74). ActiveContentChanged and
        // ActiveDocumentChanged both report a docked tab switch, so the second report of the pane
        // already shown is skipped.
        private TerminalDocument _activeTerminalShown;

        // Supplies the dock panel's floating windows (GH #74); see InstallFloatWindowFactory.
        private IndependentFloatWindowFactory _floatWindowFactory;

        // Tracks agent names (CustomTitle) already materialized during the current restore so a
        // drifted layout.xml can't spawn a second same-named TerminalDocument — the durable half
        // of the duplicate-identity-restore status-bar fix (task d14048ef). Reset per RestoreSession.
        private readonly HashSet<string> _restoredTerminalTitles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Timer for polling pending message queue (retry delivery)
        private System.Windows.Forms.Timer _messageQueueTimer;
        private int _messageQueueCleanupCounter = 0;
        private const int CleanupIntervalTicks = 1800; // Every 1 hour at 2-second intervals (3600/2)

        // Timer for periodic session sync (imports JSONL files into session_lineage)
        private System.Windows.Forms.Timer _sessionSyncTimer;

        /// <summary>
        /// Event fired when all terminals have finished loading.
        /// </summary>
        public event EventHandler LoadingComplete;

        /// <summary>
        /// Event fired when the dashboard header WebView2 is fully loaded and ready to display.
        /// </summary>
        public event EventHandler DashboardContentReady;

        private readonly int _uiThreadId;
        private readonly System.Threading.SynchronizationContext _uiContext;

        /// <summary>
        /// Runs <paramref name="action"/> on the UI thread, whichever thread raised the event (GitHub #38).
        /// Use instead of <c>if (InvokeRequired) BeginInvoke(...); else ...</c>, which runs the work on the
        /// CALLING thread whenever this form has no handle (before it is shown, while it closes); see
        /// <see cref="Services.UiThreadDispatch"/>. With <paramref name="wait"/>, a call from another
        /// thread blocks until the action has run, when the form has a handle to do that through.
        /// </summary>
        private void RunOnUiThread(Action action, bool wait = false)
        {
            switch (Services.UiThreadDispatch.Decide(
                Environment.CurrentManagedThreadId == _uiThreadId, IsHandleCreated, IsDisposed || Disposing))
            {
                case Services.UiDispatch.RunHere:
                    action();
                    break;

                case Services.UiDispatch.InvokeThroughHandle:
                    if (wait)
                    {
                        // A failure INSIDE the action reaches the caller (PR #60 review: a spawn whose
                        // panel failed was otherwise reported as a success); only a failure of Invoke
                        // itself (closed or handle destroyed in between) is swallowed, by the helper.
                        // Deliberately outside the try below, whose catches would swallow it again.
                        Services.UiThreadDispatch.InvokeRethrowingActionFailure(work => Invoke(work), action);
                        break;
                    }

                    try
                    {
                        BeginInvoke(action);
                    }
                    catch (ObjectDisposedException) { /* closed in between */ }
                    catch (InvalidOperationException) { /* handle destroyed in between */ }
                    break;

                case Services.UiDispatch.PostToUiContext:
                    if (_uiContext == null)
                    {
                        _debugLogService?.Warning("MainForm", "RunOnUiThread: no UI synchronization context; work dropped.");
                        break;
                    }

                    try
                    {
                        _uiContext.Post(_ =>
                        {
                            if (!IsDisposed && !Disposing) action();
                        }, null);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // The UI thread's marshaling window is gone too (the app is exiting).
                        _debugLogService?.Warning("MainForm", $"RunOnUiThread: UI thread unavailable ({ex.Message}); work dropped.");
                    }

                    break;

                case Services.UiDispatch.Drop:
                    break;
            }
        }

        public MainForm()
        {
            // Captured first, on the UI thread, for RunOnUiThread (GitHub #38).
            _uiThreadId = Environment.CurrentManagedThreadId;
            _uiContext = System.Threading.SynchronizationContext.Current;

            InitializeComponent();
            // Same .ico as the exe's Win32 icon (GH #36); without this the window shows WinForms' default.
            if (AppIcon.Value != null) Icon = AppIcon.Value;
            InitializeDockPanel();
            InitializeDashboardHeader();
            LoadSettings();
            ApplyTheme(isInitialLoad: true);

            _debugLogService?.Trace("MainForm", "Calling InitializeMcpServerAndChatPanel...");
            // Initialize MCP server BEFORE RestoreSession so panels can be properly initialized
            // when restored from layout (panels need broker for WebView2 initialization)
            InitializeMcpServerAndChatPanel();
            _debugLogService?.Trace("MainForm", "InitializeMcpServerAndChatPanel completed");

            // Launch companion processes (ClaudeRemote, Caddy, etc.) in background
            // Uses the shared instance from the REST server so the API controller sees tracked PIDs
            _companionManager = _mcpServer.CompanionProcessManager;
            _ = System.Threading.Tasks.Task.Run(() => _companionManager.StartAll());

            // Run once at startup, off the UI thread, and never touch the real app-data folder in tests.
            if (!ProductionDataGuard.IsUnderTestHost())
            {
                _ = System.Threading.Tasks.Task.Run(() =>
                    LaunchCommandBuilder.SweepStaleForcedStatuslineTempFiles(
                        LaunchCommandBuilder.GetForcedStatuslineDirectory(),
                        TimeSpan.FromHours(1),
                        DateTime.UtcNow));
            }

            // Defer RestoreSession to after the form is shown to avoid blocking the constructor
            // This prevents WebView2 initialization from blocking the UI thread during startup
            _debugLogService?.Trace("MainForm", "Deferring RestoreSession until form is shown...");
            _debugLogService?.Trace("MainForm", "Constructor completed, exiting...");
            this.Shown += (s, e) =>
            {
                _debugLogService?.Trace("MainForm", "===== SHOWN EVENT FIRED =====");
                ShowOwnerProfileDialogIfNeeded();
                RestoreSession();
                // Task 3e1c09b8: offer the Claude terminals the previous run had open. Posted so the
                // restored panes are laid out first and this handler's other work is not held by a modal.
                BeginInvoke(new Action(OfferStartupRestore));
                StartWorktreeJanitor();
                StartIdleRemoteModeWatcher();
                // Posted, not called: a modal dialog here would hold the rest of this handler's work.
                BeginInvoke(new Action(WarnIfClaudeIntegrationMissing));
            };
        }

        /// <summary>
        /// Task cb4883b6: warns ONCE, visibly, when new terminals would start without MultiTerminal's
        /// agent tools — MCP server or plugin missing from THIS account's profile (the elevated-install
        /// trap), or no node on PATH. Every one of these used to be silent: the terminal opened and the
        /// agent just had no tools. "Don't show again" is keyed to the exact problem set, so a deliberate
        /// custom install is not nagged but a new, different problem still surfaces.
        /// </summary>
        private void WarnIfClaudeIntegrationMissing()
        {
            try
            {
                string indexJs = Services.CentralMcpConfig.DefaultMcpIndexJs;
                var pluginDirs = LaunchCommandBuilder.ExpectedMtPluginPaths;
                var problems = Services.ClaudeIntegrationCheck.Find(
                    indexJs, pluginDirs,
                    Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"),
                    File.Exists, Directory.Exists);

                if (problems.Count > 0)
                    _debugLogService?.Warning("MainForm", $"Claude integration incomplete: {Services.ClaudeIntegrationCheck.Fingerprint(problems)}");

                string suppressed = _settings?.Get(Services.ClaudeIntegrationCheck.SuppressedFingerprintKey);
                if (!Services.ClaudeIntegrationCheck.ShouldWarn(problems, suppressed))
                    return;

                var answer = MessageBox.Show(
                    DialogOwner(),
                    Services.ClaudeIntegrationCheck.BuildMessage(problems, indexJs, pluginDirs),
                    "MultiTerminal: agent tools unavailable",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (answer == DialogResult.No)
                    _settings?.Set(Services.ClaudeIntegrationCheck.SuppressedFingerprintKey, Services.ClaudeIntegrationCheck.Fingerprint(problems));
            }
#pragma warning disable CA1031 // A diagnostic must never take the app down.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _debugLogService?.Warning("MainForm", $"Claude integration check failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Spin up the Phase 4 Track 3 janitor timer: first fire 30 seconds
        /// after startup, then every 5 minutes. The janitor reconciles
        /// task_worktrees rows against on-disk and git state. Disposed in
        /// OnFormClosing.
        /// </summary>
        private void StartWorktreeJanitor()
        {
            try
            {
                var broker = _mcpServer?.Broker;
                if (broker?.WorktreeJanitor == null) return;

                // Task 94356803: directed alerts for actionable findings. Routing rules live
                // in JanitorAlertService; MainForm only supplies the primitives. TeamLead is
                // only on the RICH project model, hence _sharedProjectDatabase (the broker's
                // cached project DTO doesn't carry it).
                _janitorAlerts = new Services.JanitorAlertService(
                    resolveTask: id =>
                    {
                        var task = broker.GetTask(id);
                        return task == null ? (null, null) : (task.Title, task.ProjectId);
                    },
                    resolveTeamLead: projectId => _sharedProjectDatabase?.GetRichProject(projectId)?.TeamLead,
                    defaultRecipient: () => broker.DefaultInboxRecipient,
                    sendInbox: (recipient, taskId, taskTitle, type, summary, createdBy) =>
                        broker.CreateInboxNotification(recipient, taskId, taskTitle, null, null, type, summary, createdBy)?.Success == true,
                    sendSeverePush: (title, body) => { _ = SendJanitorSeverePushAsync(title, body); });

                _worktreeJanitorTimer = new System.Threading.Timer(
                    _ =>
                    {
                        try
                        {
                            broker.WorktreeJanitor.SweepAsync(
                                getProjectPathForTask: id => broker.TryGetProjectPathForTask(id),
                                recordActivity: (action, content, relatedId) =>
                                {
                                    try
                                    {
                                        // Return whether the feed write persisted so the janitor's dedup
                                        // only remembers delivered lines (a silently-failed write is retried).
                                        bool delivered = broker.RecordActivity(new MCPServer.Models.ActivityEvent
                                        {
                                            Terminal = "Janitor",
                                            Type = "worktree",
                                            Action = action,
                                            Content = content,
                                            RelatedId = relatedId,
                                        });

                                        // Task 94356803: a DELIVERED actionable line also alerts a human
                                        // (team-lead inbox; severe tier pushes). Strictly after the dedup
                                        // + persist gate so alerts inherit once-per-condition semantics.
                                        // Best-effort: an alert failure must never affect the delivered
                                        // return value — that would corrupt the janitor's dedup memory.
                                        // But it must stay OBSERVABLE (pipeline Run-1 adversary MEDIUM):
                                        // dedup will suppress this condition until it changes/clears, so a
                                        // failed alert is logged loudly with the full condition identity —
                                        // it will NOT be retried automatically.
                                        if (delivered && Services.JanitorAlertService.IsActionable(action))
                                        {
                                            try
                                            {
                                                bool alerted = _janitorAlerts?.TryAlert(action, content, relatedId) ?? false;
                                                if (!alerted)
                                                {
                                                    _debugLogService?.Warning("Janitor", $"alert NOT delivered (will not auto-retry — condition is now dedup-suppressed): action={action} relatedId={relatedId ?? "<none>"} content={content}");
                                                }
                                            }
                                            catch (Exception alertEx)
                                            {
                                                _debugLogService?.Error("Janitor", $"alert routing failed for action={action} relatedId={relatedId ?? "<none>"}: {alertEx.Message}");
                                            }
                                        }

                                        return delivered;
                                    }
                                    catch (Exception ex) { _debugLogService?.Error("Janitor", $"activity log failed: {ex.Message}"); return false; }
                                },
                                tryDeferredPruneRetry: id => broker.TryDeferredPruneRetryAsync(id),
                                tryMergeForTask: (id, root) => broker.TryAutoMergeForTaskAsync(id, root)).GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            _debugLogService?.Error("Janitor", $"Sweep threw: {ex.Message}");
                        }
                    },
                    state: null,
                    dueTime: TimeSpan.FromSeconds(30),
                    period: TimeSpan.FromMinutes(5));
                _debugLogService?.Trace("MainForm", "Worktree janitor timer started (30s startup, 5m cadence).");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Failed to start worktree janitor: {ex.Message}");
            }
        }

        /// <summary>
        /// The quiet plugin check (task 4dc459e4): three minutes after startup, at most once a day, posts one
        /// Inbox notice to the Owner when GitHub main has a newer plugin. Never installs; the Owner does that
        /// from Settings. <c>MULTITERMINAL_PLUGIN_UPDATE_CHECK=0</c> turns it off.
        /// </summary>
        private void StartPluginUpdateCheck()
        {
            var broker = _mcpServer?.Broker;
            var settings = _settings;
            if (broker == null || settings == null) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                    using var updater = new Services.PluginUpdateService { Log = m => _debugLogService?.Warning("PluginUpdate", m) };
                    await updater.RunStartupCheckAsync(
                        settings,
                        postNotice: text =>
                        {
                            string owner = broker.DefaultInboxRecipient;
                            return !string.IsNullOrEmpty(owner)
                                && broker.CreateInboxNotification(owner, null, null, null, null,
                                    Services.PluginUpdateService.InboxType, text, Services.PluginUpdateService.SenderName)?.Success == true;
                        },
                        log: message => _debugLogService?.Info("PluginUpdate", message)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("PluginUpdate", $"Startup check failed: {ex.Message}");
                }
            });
        }

        private Services.GitHubWatchService _gitHubWatch;

        /// <summary>
        /// Builds and starts the GitHub watch (task 92eeeb47). After the REST host is up, so the
        /// loopback push it sends has a listener. The token comes from the project's linked source
        /// control account, and only from a GitHub one.
        /// </summary>
        private void StartGitHubWatch()
        {
            try
            {
                var db = _sharedProjectDatabase;
                var broker = _mcpServer?.Broker;
                if (db == null || broker == null || _gitHubWatch != null) return;

                // CA2000: the watch service owns the feed it is given and disposes it in Dispose.
#pragma warning disable CA2000
                _gitHubWatch = new Services.GitHubWatchService(
                    db,
                    projects: () => db.GetAllRichProjects(),
                    gitHubTokenForAccount: accountId =>
                    {
                        var account = _sourceControlAccountService?.GetAll()
                            .FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
                        if (account == null || !string.Equals(account.Provider, "github", StringComparison.OrdinalIgnoreCase))
                            return null;
                        return _sourceControlAccountService.GetToken(accountId);
                    },
                    feed: new Services.GitHubIssueFeed(),
                    // To Do at the board's top priority (task e4924065, Owner decision): issues and PRs
                    // are work to resolve quickly, not suggestions to weigh.
                    createTicket: (title, description, projectId) =>
                    {
                        var created = broker.CreateTask(title, description, "GitHub",
                            Services.GitHubWatchService.TicketStatus, Services.GitHubWatchService.TicketPriority, projectId);
                        return created != null && created.Success ? created.TaskId : null;
                    },
                    // An ordinary notification, not forced: it follows the remote-mode gate like
                    // any other (pipeline Run 1; the janitor's forced "error" push is for rare,
                    // severe alerts only). That gate drops it while the Owner is at the desk, so
                    // the same text also goes to the Owner's Inbox, which is all Notify mode
                    // would otherwise leave (pipeline Run 2).
                    push: (title, body) =>
                    {
                        string owner = broker.DefaultInboxRecipient;
                        if (!string.IsNullOrEmpty(owner))
                            broker.CreateInboxNotification(owner, null, null, null, null, "github_watch", $"{title}: {body}", "GitHub");
                        _ = SendOwnerNotificationAsync(title, body, "info", "GitHub", forcePush: false, logSource: "GitHubWatch");
                    },
                    log: message => _debugLogService?.Info("GitHubWatch", message));
#pragma warning restore CA2000
                // Task e4924065. The service raises these on a pool thread; panes are UI objects.
                _gitHubWatch.CountsChanged += projectId => PostUi(() => RefreshGitHubBands(projectId));
                // Task 81d0e597: a failed check shows (and the next good one clears) without waiting for a tick.
                _gitHubWatch.CheckRecorded += projectId => PostUi(() => RefreshGitHubBands(projectId));
                _gitHubWatch.NoticesQueued += projectId => PostUi(() => DeliverGitHubNotices(projectId));
                // Each tick also refreshes the bands: PATCH /api/projects/{id} and update_project change
                // the Repository URL without any event MainForm hears (pipeline Run 1), so a REST or MCP
                // edit shows within a minute.
                _gitHubWatch.Ticked += () => PostUi(() =>
                {
                    DeliverAllGitHubNotices();
                    RefreshGitHubBands(null);
                });
                broker.ProjectsUpdated += (s, e) => PostUi(() => RefreshGitHubBands(null));
                _gitHubWatch.Start();
                PostUi(() => RefreshGitHubBands(null));
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("GitHubWatch", $"Could not start: {ex.Message}");
            }
        }

        /// <summary>Runs <paramref name="action"/> on the UI thread if the form is still alive; a closing form drops it.</summary>
        private void PostUi(Action action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated) BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // The form is closing; nothing left to show.
            }
        }

        /// <summary>
        /// Shows each terminal's GitHub band (task e4924065): the repo of the project the pane belongs
        /// to (<see cref="TerminalDocument.SettingsProjectId"/>), with the open issue and PR counts
        /// while that project is watched, and the last check's failure if it failed (task 81d0e597,
        /// decided by <see cref="Services.GitHubBandModel.Build"/>). A pane outside any project, or in
        /// one with no github.com repo, has no band. <paramref name="onlyProjectId"/> limits it to one
        /// project's panes.
        /// </summary>
        private void RefreshGitHubBands(string onlyProjectId)
        {
            try
            {
                var db = _sharedProjectDatabase;
                if (db == null || _dockPanel == null) return;

                var bands = new Dictionary<string, Services.GitHubHeader>(StringComparer.Ordinal);
                foreach (var doc in _dockPanel.Contents.OfType<TerminalDocument>())
                {
                    if (doc == null || doc.IsDisposed) continue;
                    string projectId = doc.SettingsProjectId;
                    if (onlyProjectId != null && !string.Equals(projectId, onlyProjectId, StringComparison.Ordinal)) continue;
                    if (string.IsNullOrEmpty(projectId))
                    {
                        doc.SetGitHubBand(Services.GitHubHeader.Hidden);
                        continue;
                    }

                    if (!bands.TryGetValue(projectId, out var band))
                    {
                        // One entry per repository on the project's watch list (ticket a923589f). Watching off:
                        // the links without counts nobody refreshes, and no failure or warning.
                        var project = db.GetRichProject(projectId);
                        band = Services.GitHubBandModel.BuildHeader(project, repoName => db.GetGitHubWatchState(projectId, repoName));
                        bands[projectId] = band;
                    }
                    doc.SetGitHubBand(band);
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Info("GitHubWatch", $"Header band refresh failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Opens the page a GitHub band link names (task e4924065). The URL is built here from the
        /// project's own repo; the header only says which of the three pages. The failure link (task
        /// 81d0e597) names one of two MT forms instead: Source Control Accounts (the dialog Settings'
        /// own button opens; Settings is one page with no tabs to open it on) or the project settings.
        /// </summary>
        private void OnPaneGitHubLinkRequested(object sender, GitHubLinkRequestedEventArgs e)
        {
            try
            {
                if (e.Target == Services.GitHubBandModel.AccountsTarget)
                {
                    if (_sourceControlAccountService == null) return;
                    var accounts = new SourceControlAccountsDialog(_sourceControlAccountService);
                    new WindowInteropHelper(accounts) { Owner = this.Handle };
                    accounts.ShowDialog();
                    // A fixed token is used at the next check; show the band's state as it is now.
                    RefreshGitHubBands(e.ProjectId);
                    return;
                }
                if (e.Target == Services.GitHubBandModel.ProjectTarget)
                {
                    OpenProjectSettings(e.ProjectId);
                    return;
                }

                // The page named a repository; it must be on THIS project's watch list, and the URL is built
                // here from our own parsed copy of it, never from what the page sent (ticket a923589f).
                var project = _sharedProjectDatabase?.GetRichProject(e.ProjectId);
                string url = Services.GitHubWatchList.ResolveLink(project, e.Target, e.Repo);
                if (url == null) return;
                using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("GitHubWatch", $"Could not open the GitHub page: {ex.Message}");
            }
        }

        // 1 while a delivery for that project is in flight, so a tick and an attention change cannot
        // send the same notices twice.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _gitHubNoticeInFlight =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        // Set when notices are queued, cleared when the database says none are left, so an attention
        // change (which fires often) only queries the database while there is something to deliver.
        private int _gitHubNoticesMaybePending = 1;

        // Ids already injected whose delete has not landed yet (pipeline Run 1). A later send skips
        // them, so a delete that failed after a good injection cannot repeat the message.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _gitHubNoticesDelivered =
            new System.Collections.Concurrent.ConcurrentDictionary<long, byte>();

        /// <summary>The live panes launched as a project's PM, i.e. the agents a notice can go to.</summary>
        private List<TerminalDocument> ProjectManagerPanes(string projectId) =>
            _dockPanel == null
                ? new List<TerminalDocument>()
                : _dockPanel.Contents.OfType<TerminalDocument>()
                    .Where(doc => doc != null && !doc.IsDisposed && doc.HasActiveLaunch
                        && doc.DisplayedRole == MultiTerminal.Terminal.TerminalRole.ProjectManager
                        && !string.IsNullOrEmpty(doc.OriginalAgentName)
                        && (projectId == null || string.Equals(doc.LaunchProjectId, projectId, StringComparison.Ordinal)))
                    .ToList();

        private void DeliverAllGitHubNotices()
        {
            if (System.Threading.Volatile.Read(ref _gitHubNoticesMaybePending) == 0) return;
            try
            {
                // A delete that failed after a good injection: try it again, so the row goes.
                if (!_gitHubNoticesDelivered.IsEmpty)
                {
                    var stuck = _gitHubNoticesDelivered.Keys.ToList();
                    _sharedProjectDatabase?.DeleteGitHubPendingNotices(stuck);
                    foreach (long id in stuck) _gitHubNoticesDelivered.TryRemove(id, out _);
                }

                // No PM pane open at all: nothing could be delivered, so skip the database
                // (an attention change fires often; pipeline Run 1).
                if (ProjectManagerPanes(null).Count == 0) return;

                var projects = _sharedProjectDatabase?.GetProjectsWithGitHubPendingNotices();
                if (projects == null) return;
                if (projects.Count == 0)
                {
                    System.Threading.Interlocked.Exchange(ref _gitHubNoticesMaybePending, 0);
                    return;
                }
                foreach (var projectId in projects) DeliverGitHubNotices(projectId);
            }
            catch (Exception ex)
            {
                _debugLogService?.Info("GitHubWatch", $"Notice sweep failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Tells a project's agent about its queued GitHub items (task e4924065), if it is at a pause.
        /// UI thread. The agent is every live pane launched as that project's PM; one at a pause gets
        /// the message (<see cref="Services.GitHubAgentNotices.IsPaneAtPause"/>). Just before the
        /// injection the pause and the name-to-pane binding are checked again, so a turn that started
        /// meanwhile, or the name now held by another pane, gets nothing (pipeline Run 1). Delivered
        /// rows are deleted by id; anything not delivered waits for the next try (the agent's next
        /// attention change or the watch's next tick).
        /// </summary>
        private void DeliverGitHubNotices(string projectId)
        {
            System.Threading.Interlocked.Exchange(ref _gitHubNoticesMaybePending, 1);
            var db = _sharedProjectDatabase;
            var broker = _mcpServer?.Broker;
            if (db == null || broker == null || _dockPanel == null || string.IsNullOrEmpty(projectId)) return;

            var panes = ProjectManagerPanes(projectId);
            if (panes.Count == 0) return;
            if (!_gitHubNoticeInFlight.TryAdd(projectId, 0)) return;

            bool handedOff = false;
            try
            {
                var notices = db.GetGitHubPendingNotices(projectId)
                    .Where(n => !_gitHubNoticesDelivered.ContainsKey(n.Id)).ToList();
                if (notices.Count == 0) return;

                var snapshot = broker.AgentAttention?.Snapshot() ?? (IReadOnlyList<AgentAttentionEntry>)Array.Empty<AgentAttentionEntry>();
                var target = panes.FirstOrDefault(doc => Services.GitHubAgentNotices.IsPaneAtPause(
                    snapshot, doc.CurrentClaudeSessionId, doc.OriginalAgentName, doc.ActiveLaunchStartedUtc, DateTime.UtcNow));
                if (target == null) return;

                // Captured on the UI thread; the delivery task reads only these and the broker.
                string name = target.OriginalAgentName;
                string docId = target.DocId;
                string sessionId = target.CurrentClaudeSessionId;
                DateTime? launchStarted = target.ActiveLaunchStartedUtc;
                long launchGeneration = target.LaunchGeneration;
                var terminal = broker.GetTerminal(name);
                int? port = terminal?.ChannelPort;
                if (!string.Equals(terminal?.DocId, docId, StringComparison.OrdinalIgnoreCase) || !HasSessionRoute(name, port)) return;

                string projectName = db.GetRichProject(projectId)?.Name ?? "this project";
                string message = Services.GitHubAgentNotices.BuildMessage(projectName, notices);
                var ids = notices.Select(n => n.Id).ToList();

                handedOff = true;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Again, immediately before the write: still this pane's name, the same launch
                        // (a relaunch under the same name and DocId is a different session; pipeline
                        // Run 2), still at a pause, and every notice still queued (watching turned off
                        // or the project deleted removes them).
                        // ...and the same Claude session: a /clear keeps the launch but starts another,
                        // and the next sweep can choose afresh for it (pipeline Run 3).
                        bool samePane = string.Equals(broker.GetTerminal(name)?.DocId, docId, StringComparison.OrdinalIgnoreCase)
                                        && target.LaunchGeneration == launchGeneration
                                        && (sessionId == null || string.Equals(target.CurrentClaudeSessionId, sessionId, StringComparison.Ordinal));
                        bool stillPaused = Services.GitHubAgentNotices.IsPaneAtPause(
                            broker.AgentAttention?.Snapshot(), sessionId, name, launchStarted, DateTime.UtcNow);
                        var stillQueued = db.GetGitHubPendingNotices(projectId).Select(n => n.Id).ToHashSet();
                        if (!samePane || !stillPaused || !ids.All(stillQueued.Contains)) return;

                        bool ok = await DeliverToSessionAsync(name, port, Services.GitHubAgentNotices.SenderName, message).ConfigureAwait(false);
                        if (ok)
                        {
                            foreach (long id in ids) _gitHubNoticesDelivered[id] = 0;
                            db.DeleteGitHubPendingNotices(ids);
                            foreach (long id in ids) _gitHubNoticesDelivered.TryRemove(id, out _);
                            _debugLogService?.Info("GitHubWatch", $"Told {name} about {ids.Count} new GitHub item(s) for {projectName}.");
                        }
                        else
                        {
                            _debugLogService?.Info("GitHubWatch", $"Could not reach {name}; {ids.Count} GitHub notice(s) stay queued.");
                        }
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Warning("GitHubWatch", $"Notice delivery to {name} failed: {ex.Message}");
                    }
                    finally
                    {
                        _gitHubNoticeInFlight.TryRemove(projectId, out _);
                    }
                });
            }
            catch (Exception ex)
            {
                _debugLogService?.Info("GitHubWatch", $"Notice delivery for {projectId} failed: {ex.Message}");
            }
            finally
            {
                if (!handedOff) _gitHubNoticeInFlight.TryRemove(projectId, out _);
            }
        }

        /// <summary>
        /// Task 94356803: severe-tier janitor push (HALF-MERGED checkout — manual cleanup
        /// needed). Loopback POST to our own :5050 notifications endpoint with forcePush,
        /// which bypasses the remote-mode gate (Owner-approved: rare + severe warrants a
        /// buzz even at the desk) and reuses the controller's gateway-secret/type handling.
        /// Fire-and-forget best-effort: the janitor sweep must never block on push I/O, and
        /// a client-side timeout doesn't cancel server-side delivery (the controller doesn't
        /// flow the request's cancellation into the gateway forward).
        /// </summary>
        private System.Threading.Tasks.Task SendJanitorSeverePushAsync(string title, string body) =>
            SendOwnerNotificationAsync(title, body, "error", "Janitor", forcePush: true, logSource: "Janitor");

        /// <summary>
        /// A notification to the Owner through our own <c>/api/notifications</c>, best-effort and
        /// never throwing. <paramref name="forcePush"/> bypasses the remote-mode gate; only the
        /// janitor's severe alert uses it.
        /// </summary>
        private async System.Threading.Tasks.Task SendOwnerNotificationAsync(
            string title, string body, string notificationType, string agentName, bool forcePush, string logSource)
        {
            try
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    notification_type = notificationType,
                    title,
                    message = body,
                    agent_name = agentName,
                });
                using var content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                string url = "http://localhost:5050/api/notifications" + (forcePush ? "?forcePush=true" : "");
                using var response = await _loopbackHttpClient.PostAsync(url, content);
                if (!response.IsSuccessStatusCode)
                {
                    _debugLogService?.Warning(logSource, $"Notification rejected: HTTP {(int)response.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning(logSource, $"Notification failed: {ex.Message}");
            }
        }

        /// <summary>
        /// fa1101db R2b — idle auto-on watcher. Every 60s (first fire 60s after startup) checks
        /// whether the desk has been quiet long enough (broker setting "idleRemoteOnMinutes",
        /// default 30 min) to flip remote mode ON so phone notifications/permission prompts flow
        /// while the user is away. Auto-ON only; a desktop signal turns it back off instantly.
        /// Disposed in OnFormClosing.
        /// </summary>
        private void StartIdleRemoteModeWatcher()
        {
            try
            {
                var broker = _mcpServer?.Broker;
                if (broker == null) return;
                _idleRemoteModeTimer = new System.Threading.Timer(
                    _ =>
                    {
                        try { broker.CheckIdleRemoteAutoOn(); }
                        catch (Exception ex) { _debugLogService?.Error("IdleRemote", $"check threw: {ex.Message}"); }
                    },
                    state: null,
                    dueTime: TimeSpan.FromSeconds(60),
                    period: TimeSpan.FromSeconds(60));
                _debugLogService?.Trace("MainForm", "Idle remote-mode watcher started (60s cadence, default 30m threshold).");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Failed to start idle remote-mode watcher: {ex.Message}");
            }
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            Text = $"MultiTerminal v{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
            Size = new Size(1200, 800);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(30, 30, 30);
            Opacity = 0;  // Start invisible, show after session restore

            // Handle form closing
            FormClosing += OnFormClosing;

            ResumeLayout(false);
        }

        /// <summary>
        /// Global keyboard shortcuts pressed in a WinForms control of the main window. A key pressed
        /// inside a WebView2 never arrives here (the WinForms WebView2 raises its accelerator keys as
        /// KeyDown on itself and never calls ProcessCmdKey), so Ctrl+Shift+H inside a terminal is
        /// handled by that terminal (<see cref="WebViewTerminalRenderer.IsReturnToStartScreenKey"/>).
        /// </summary>
        protected override bool ProcessCmdKey(ref System.Windows.Forms.Message msg, Keys keyData)
        {
            if (HandleGlobalShortcut(this, Control.FromChildHandle(msg.HWnd), keyData))
                return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>
        /// The global shortcuts, for this window and for every floating window (GH #74), for keys
        /// pressed in WinForms controls only (see <see cref="ProcessCmdKey"/>): such keys reach the
        /// TOP-LEVEL form's ProcessCmdKey, which for a pane in a floating window is that window, so it
        /// hands them here with itself and the control the key was addressed to. A shortcut acts only on
        /// a pane in the window it was pressed in, the pane holding that control when there is one
        /// (<see cref="GridLayoutManager.ContentForKey{T}"/>): Ctrl+Shift+H stops a terminal, and from a
        /// floating window whose pane is not a terminal it must not reach for one the Owner cannot see
        /// (pipeline security finding). True when the key was handled.
        /// </summary>
        private bool HandleGlobalShortcut(Form source, Control origin, Keys keyData)
        {
            if (WebViewTerminalRenderer.IsReturnToStartScreenKey(keyData))
            {
                var terminal = GridLayoutManager.ContentForKey<TerminalDocument>(_dockPanel, source, origin);
                if (terminal != null)
                    terminal.ReturnToStartScreen();
                else
                    _debugLogService?.Info("MainForm", $"Ctrl+Shift+H in {(source is FloatWindow ? "a floating window" : "the main window")}: no terminal pane there, nothing stopped");
                return true;
            }

            return false;
        }

        /// <summary>
        /// The one way to change the dock panel's theme after construction: a new theme carries the
        /// library's default floating-window factory, so the factory is installed again with it.
        /// </summary>
        private void SetDockPanelTheme(ThemeBase theme)
        {
            _dockPanel.Theme = theme;
            InstallFloatWindowFactory();
        }

        /// <summary>
        /// Makes every floating window an ordinary application window (GH #74): taskbar button,
        /// minimise and restore of its own, shortcuts handed to <see cref="HandleGlobalShortcut"/>. The
        /// factory lives on the dock panel's theme, so this runs after EVERY theme assignment.
        /// </summary>
        private void InstallFloatWindowFactory()
        {
            _floatWindowFactory ??= new IndependentFloatWindowFactory(HandleGlobalShortcut, CloseFloatingWindow);
            _floatWindowFactory.InstallOn(_dockPanel);
        }

        /// <summary>
        /// A floating window's close button (GH #74, phase 3). Its terminals close as ONE batch
        /// (<see cref="CloseTerminalBatch"/>): every "also close helpers?" question first, then the
        /// panes; a Cancel closes nothing in the window, its tool panels included. Then the other panes
        /// close the way the library would close them (hidden when they hide on close). Returns false
        /// while MT is shutting down, leaving the close to the library: the shutdown has already saved
        /// the session and owns every pane.
        /// </summary>
        private bool CloseFloatingWindow(FloatWindow window)
        {
            if (window == null || _paneLaunches?.IsShuttingDown == true)
                return false;

            // The library's own rule for what its close button closes: floated contents with a close button.
            var contents = window.NestedPanes
                .SelectMany(pane => pane.Contents)
                .Where(c => c.DockHandler.DockState == DockState.Float && c.DockHandler.CloseButton)
                .ToList();

            if (!CloseTerminalBatch(contents.OfType<TerminalDocument>().ToList()))
                return true;

            // MT may have begun exiting while a question was up; its shutdown pass owns the panels now.
            if (_paneLaunches?.IsShuttingDown == true)
                return true;

            foreach (var content in contents.Where(c => !(c is TerminalDocument)))
            {
                try
                {
                    if (content.DockHandler.HideOnClose)
                        content.DockHandler.Hide();
                    else
                        content.DockHandler.Close();
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"Closing a floating window's panel failed: {ex.Message}");
                }
            }

            return true;
        }

        private void InitializeDockPanel()
        {
            _dockPanel = new DockPanel
            {
                Dock = DockStyle.Fill,
                Theme = new WeifenLuo.WinFormsUI.Docking.VS2015DarkTheme(),
                DocumentStyle = DocumentStyle.DockingWindow,
                // On for the attention dot on terminal tabs (task 51a8a17b). Every document gets an
                // icon: a terminal's is blank until its agent needs the Owner, and any other document
                // is given the blank one in OnDockContentAdded so no stray app icon appears.
                ShowDocumentIcon = true
            };

            // Configure dock panel
            _dockPanel.DockBackColor = Color.FromArgb(30, 30, 30);

            // Floating windows are real windows (GH #74). A pane floated without a size of its own
            // (DockState.Float) opens at this size; the library's default is 300x300.
            _dockPanel.DefaultFloatWindowSize = new Size(900, 600);
            InstallFloatWindowFactory();

            // Handle active document changes
            _dockPanel.ActiveDocumentChanged += OnActiveDocumentChanged;
            _dockPanel.ActiveContentChanged += OnActiveContentChanged;

            // Alt+Tab back into a floating window must give its bordered pane focus too (task 76a9d71a).
            _dockPanel.ContentAdded += OnContentAddedForActivation;

            // Robustly tear a terminal down when its tab is closed. ContentRemoved is
            // DockPanelSuite's authoritative "this content left the panel" signal — unlike
            // relying on TerminalDocument.Dispose, which WebView2-hosted docs can skip on a
            // tab-close, leaving an orphaned claude process + a still-registered agent (task a9435da9).
            _dockPanel.ContentRemoved += OnDockContentRemoved;

            _dockPanel.ContentAdded += OnDockContentAdded;

            Controls.Add(_dockPanel);

            _gridManager = new GridLayoutManager(_dockPanel);

            // Initialize services
            _debugLogService?.Trace("MainForm", "Creating PromptService...");
            _promptService = new PromptService();
            _debugLogService?.Trace("MainForm", "Creating ProjectService...");
            _projectService = new ProjectService();
            _projectService.RegistryChangedExternally += OnRegistryChangedExternally;
            _debugLogService?.Trace("MainForm", "Creating SessionIndexingService...");
            _sessionIndexingService = new SessionIndexingService();
            _debugLogService?.Trace("MainForm", "Creating TaskDatabase for chat persistence...");
            _chatTaskDatabase = new TaskDatabase();
            // bb2b0104: these services now open and own their OWN connection to multiterminal.db
            // (one owner per connection) instead of borrowing _chatTaskDatabase's handle. Disposed
            // in Dispose(bool). _chatTaskDatabase remains solely the chat-message persistence instance.
            _ownerProfileService = new OwnerProfileService();
            _sourceControlAccountService = new SourceControlAccountService();
            _debugLogService?.Trace("MainForm", "TaskDatabase created successfully");

            // One-time migration: seed the legacy single GitHub account into the new
            // multi-account store. Idempotent + wrapped in try/catch so it never blocks startup.
            MigrateLegacyGitHubAccount();

            // Shared project database for the start screen (one connection, shared across all terminals)
            _sharedProjectDatabase = new Services.ProjectDatabase();

            // Ticket c8ee0eec: the one project lookup behind every Claude profile decision. The launch
            // decision (DecideLaunchClaudeProfile), the profile pickers, and the session readers and
            // writers (ClaudeProfileDataRoots, items 10/11) all ask this same wiring which project owns
            // a folder.
            Services.ClaudeProfileProjectLookup.Configure(_sharedProjectDatabase, _projectService);
            Services.ClaudeProfileDataRoots.Configure(m => _debugLogService?.Warning("ClaudeProfile", m));

            // Item 33: the session services and REST controllers hold an agent NAME; this is how they
            // reach the profile of the terminal that agent runs in, instead of deciding by folder.
            Services.ClaudeProfilePaneLookup.Configure(FindPaneClaudeProfileForAgent);

            // Create debug log service (available immediately)
            _debugLogService = new DebugLogService();

            // Wire the write-contention diagnostics sink (a5ac5f71) as early as possible so the
            // startup window — where the SQLITE_BUSY failures live — is covered from the first write.
            Services.WriteContentionDiagnostics.SetLogger(_debugLogService);

            // Same for the Phase 2 write gate: it logs gate fall-throughs (a write proceeding UNGATED
            // after the acquire timeout) and long queue waits. Both are startup-window signals, so wire
            // it in the same breath — an unwired gate still gates correctly, it just logs to Debug only.
            Services.SqliteWriteGate.SetLogger(_debugLogService);

            // The launch-time .mcp.json heal (a796e5f9) logs what it did, so a repair at launch is traceable.
            Services.LaunchCommandBuilder.SetLogger(_debugLogService);

            // Stopping a Codex plugin broker that holds a worktree being pruned is logged, so a kill is traceable.
            Services.CodexBrokerReaper.SetLogger(_debugLogService);

            // Task 4dc459e4: repair a plugin update interrupted between its two renames, before anything can
            // launch a terminal (with the shared root missing, GetMtPluginPath would fall through to the
            // default location). On the UI thread on purpose: a background run could race the first launch,
            // and the normal case is a few existence checks; only a real repair moves a folder. A root another
            // MultiTerminal is updating is skipped after at most StartupReconcileLockWait.
            Services.PluginUpdateService.ReconcileRoots(LaunchCommandBuilder.ExpectedMtPluginPaths,
                Services.PluginUpdateService.RealSwapFileSystem.Instance,
                m => _debugLogService?.Warning("PluginUpdate", m),
                Services.PluginUpdateService.StartupReconcileLockWait);

            // Initialize McpConfigService — used by the project settings form's Sync MCP config and at launch
            // Pass debug log callback so CLI errors are visible in the debug panel
            _mcpConfigService = new Services.McpConfigService(_sharedProjectDatabase,
                (source, msg) => _debugLogService?.Info(source, msg));

            // Initialize GatewayIntegrationService and wire it to McpConfigService
            _gatewayService = new Services.GatewayIntegrationService(
                (source, msg) => _debugLogService?.Info(source, msg));
            _mcpConfigService.GatewayService = _gatewayService;

            // Heal %APPDATA%\multiterminal\.mcp.json if it is missing or broken (a working one is left
            // alone), so LaunchCommandBuilder can pass it per-launch via --mcp-config. The installer never
            // writes this file — its opt-in global step writes ~/.claude.json instead — so without this,
            // terminals on installed machines got no core MCP servers (GitHub #8).
            _gatewayService.EnsureGatewayRegistered();

            // Create panel instances early so they can be restored from layout
            // They will be initialized with MCP broker later in InitializeMcpServerAndChatPanel
            _chatPanel = new ChatPanelDocument();
            _activityPanel = new ActivityPanelDocument();
            _tasksPanel = new TasksPanelDocument();
            _profilePanel = new ProfilePanel.ProfilePanelDocument();
            _inboxPanel = new InboxPanelDocument();
            _attentionPanel = new AttentionPanel.AttentionPanelDocument();
            WireAttentionPanel();
            _officePanel = new OfficePanel.OfficePanelDocument();
            _debugPanel = new DebugPanel();
            _debugPanel.Initialize(_debugLogService);
            _filePreviewPanel = new FilePreviewPanel.FilePreviewPanelDocument();
            _filePreviewPanel.DebugLogService = _debugLogService;

        }

        /// <summary>
        /// One-time, idempotent migration of the legacy single GitHub credential
        /// (owner_profile.github_username + the MultiTerminal:GitHubToken secret) into the
        /// new multi-account source_control_accounts store. Runs on every startup but is a
        /// no-op once any account exists. Wrapped in try/catch so a hiccup never blocks startup.
        /// </summary>
        private void MigrateLegacyGitHubAccount()
        {
            try
            {
                // Idempotency: if any account already exists, the migration has run (or the
                // user is already managing accounts) — never touch the legacy fields again.
                if (_sourceControlAccountService.GetAll().Count > 0)
                    return;

                var profile = _ownerProfileService.GetProfile();
                if (profile == null || !profile.HasGitHubToken)
                    return;

                string token = _ownerProfileService.GetGitHubToken();
                if (string.IsNullOrEmpty(token))
                    return; // has_github_token flag set but secret missing — nothing to migrate.

                string displayName = string.IsNullOrWhiteSpace(profile.GitHubUsername)
                    ? "GitHub"
                    : profile.GitHubUsername;

                var account = _sourceControlAccountService.Add(new SourceControlAccount
                {
                    DisplayName = displayName,
                    Provider = "github",
                    // username is NOT NULL; GitHubUsername can be blank even when a token
                    // exists, so reuse the guaranteed-non-empty displayName as the fallback.
                    Username = string.IsNullOrWhiteSpace(profile.GitHubUsername)
                        ? displayName
                        : profile.GitHubUsername,
                });

                if (_sourceControlAccountService.SaveToken(account.Id, token))
                {
                    // Only clear the legacy credential once the token is safely re-stored
                    // under MultiTerminal:SourceAccount:<id>, so a failure can't lose the token.
                    _ownerProfileService.RemoveGitHubToken();
                    _ownerProfileService.ClearGitHubUsername();
                    _debugLogService?.Info("MainForm",
                        $"Migrated legacy GitHub account '{displayName}' to source_control_accounts ({account.Id}).");
                }
                else
                {
                    // Token re-store failed: roll back the orphan row (has_token=0) so the
                    // GetAll().Count>0 idempotency guard doesn't permanently block retries.
                    // Leave the legacy credential in place so the next boot can retry cleanly.
                    _sourceControlAccountService.Delete(account.Id);
                    _debugLogService?.Info("MainForm",
                        $"Legacy GitHub account migration: SaveToken failed; rolled back account {account.Id} for retry.");
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Legacy GitHub account migration failed: {ex.Message}");
                _debugLogService?.Info("MainForm", $"Legacy GitHub account migration failed: {ex.Message}");
            }
        }

        private void InitializeMcpServerAndChatPanel()
        {
            // Guard against double initialization
            if (_mcpServer != null)
                return;

            try
            {
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 1: About to create REST API server");
                // Create REST API server. Pass MainForm's existing _projectService so the REST DI
                // shares the ONE ProjectService instance the CodeGraphWatcher subscribes to (G8) —
                // otherwise the container creates a second instance and project-creation events
                // (ProjectUpdated) fire on an instance the watcher never hears.
                _mcpServer = new MultiTerminalRestServer(5050, _projectService);
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 2: REST API server created");

                if (_mcpServer == null)
                {
                    throw new InvalidOperationException("Failed to create MCP server instance");
                }

                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 3: Checking Broker");
                if (_mcpServer.Broker == null)
                {
                    throw new InvalidOperationException("MCP server Broker is null after construction");
                }
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 4: Broker is not null");

                // Wire up debug logging service
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 5: About to wire up debug logging");
                _mcpServer.Broker.DebugLogService = _debugLogService;
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 6: About to call _debugLogService.Info");
                _debugLogService.Info("MainForm", "MCP Server created, debug logging initialized");
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 7: Debug logging initialized");

                // Wire up SessionLineageService — uses the broker's shared TaskDatabase
                _mcpServer.Broker.SessionLineageService = new Services.SessionLineageService(_mcpServer.Broker.TaskDb);

                // Set DefaultInboxRecipient from owner profile (so inbox notifications go to the actual user, not a hardcoded name)
                var ownerProfile = _ownerProfileService?.GetProfile();
                if (ownerProfile?.FullName != null)
                {
                    _mcpServer.Broker.DefaultInboxRecipient = ownerProfile.FullName.Split(' ')[0]; // First name
                }

                // Wire up KnowledgeDatabase — institutional memory (owns its own multiterminal.db connection; bb2b0104).
                // Still takes TaskDb to read the IsFts5Available flag (a bool, not the handle).
                _mcpServer.Broker.KnowledgeDb = new Services.KnowledgeDatabase(_mcpServer.Broker.TaskDb);

                // Wire up SessionMemoryDatabase — vector-embedded session chunks (owns its own connection; bb2b0104).
                _mcpServer.Broker.SessionMemoryDb = new Services.SessionMemoryDatabase(_mcpServer.Broker.TaskDb);

                // Wire up CodeGraphDatabase — Roslyn-based C# code indexer (owns its own connection; bb2b0104).
                var codeGraphDb = new Services.CodeGraphDatabase();
                _mcpServer.Broker.CodeGraphDb = codeGraphDb;
                _mcpServer.Broker.CodeGraphQuery = new Services.CodeGraphQuery(codeGraphDb);

                // Wire up CodeGraphIndexCoordinator — single global permit shared by the manual REST
                // index trigger and the background CodeGraphWatcher so reindexes never run concurrently.
                _mcpServer.Broker.CodeGraphIndexCoordinator = new Services.CodeGraphIndexCoordinator(
                    codeGraphDb, _mcpServer.Broker.CodeGraphQuery);

                // Wire up CodeGraphWatcher — background service that debounce-reindexes registered C#
                // roots on .cs changes so the code graph stays fresh without manual index_code_graph runs.
                _codeGraphWatcher = new Services.CodeGraphWatcher(
                    _projectService,
                    codeGraphDb,
                    _mcpServer.Broker.CodeGraphQuery,
                    _mcpServer.Broker.CodeGraphIndexCoordinator)
                {
                    DebugLogService = _debugLogService
                };
                _codeGraphWatcher.Start();

                // AgentActivityWatcher is NOT constructed here. It needs Broker.ActivityFeedService,
                // which the REST host assigns inside StartAsync — later than this line. The first
                // cut lived here behind a null-guard, so it logged "Not started" on every launch and
                // the rail never moved (task edcdcdd5). See StartAgentActivityWatcher().

                // Wire up WikiGeneratorService — produces per-subsystem markdown articles
                _mcpServer.Broker.WikiGenerator = new Services.WikiGeneratorService(
                    _mcpServer.Broker.CodeGraphQuery,
                    _mcpServer.Broker.KnowledgeDb);

                // Wire up GitRepoManager — per-project git read-layer cache for HUD Git tab + dashboard widget
                _mcpServer.Broker.GitRepos = new Services.GitRepoManager();

                // Wire up WorktreeListService — supplies the HUD Git tab's switcher (parent + linked worktrees)
                _mcpServer.Broker.WorktreeList = new Services.WorktreeListService(
                    _mcpServer.Broker.TaskDb, _mcpServer.Broker);

                // Wire up GitAttributionService — Phase 2 overlays for the HUD Git tab (agent / task / pipeline-status chips + contamination banner)
                _mcpServer.Broker.GitAttribution = new Services.GitAttributionService(_mcpServer.Broker.TaskDb);

                // Wire up BranchMetadataService — per-branch outcome strings for the HUD Git tree (HudGitRenderer reads via broker; REST controllers get their own DI instance)
                _mcpServer.Broker.BranchMetadata = new Services.BranchMetadataService(_mcpServer.Broker);

                StartSpokenReplies();

                // Wire up ChangelogAttributionService (Phase 4b, task d42423e3 D3) — drives the HUD Git
                // auto-link pass that routes .claude/project.json changelog edits to the right kanban
                // task instead of "Needs a quick task". Parser list is built explicitly per D3 ("no
                // registry on day one") — new file formats (CHANGELOG.md, RELEASES.md) plug in by
                // adding their IChangelogParser to this list.
                _mcpServer.Broker.ChangelogAttribution = new Services.ChangelogAttributionService(
                    new System.Collections.Generic.List<Services.IChangelogParser>
                    {
                        new Services.ProjectJsonChangelogParser(),
                    });

                // Note: Session memory crash recovery moved to after _mcpServer.StartAsync()
                // so that ProjectService is available (it's wired during server startup)

                // Clean up stale session_agent_map entries (sessions stuck as "active" from past crashes)
                try
                {
                    int cleaned = _mcpServer.Broker.TaskDb.CleanupStaleActiveSessions();
                    if (cleaned > 0)
                        _debugLogService?.Info("MainForm", $"Cleaned up {cleaned} stale active sessions in session_agent_map");
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"session_agent_map cleanup failed: {ex.Message}");
                }

                // One-time cleanup: remove orphan empty note-tab rows that older
                // terminals created by keying HUD Notes/Sessions to a worktree path
                // (root cause of task 0ef06717). Only empty rows whose path isn't a
                // registered project are removed; non-empty rows are always kept.
                //
                // FAIL CLOSED: this is a destructive op gated entirely by the keep-set.
                // If the authoritative project enumeration throws or yields nothing, an
                // empty keep-set would make EVERY empty note row (incl. real projects'
                // empty default tabs) look like an orphan. So we only purge when the
                // ProjectDatabase enumeration succeeds AND produced at least one path.
                // Both identity fields (SourcePath and Path) are added to the keep-set,
                // matching how note tabs are now keyed (SourcePath ?? Path).
                try
                {
                    var keepPaths = new List<string>();
                    bool authoritativeOk = false;
                    try
                    {
                        // GetAllRichProjects (not GetAllProjects): the rich Models.Project
                        // carries SourcePath, which is the primary note-tab key field.
                        var dbProjects = _sharedProjectDatabase?.GetAllRichProjects();
                        if (dbProjects != null)
                        {
                            authoritativeOk = true;
                            foreach (var p in dbProjects)
                            {
                                if (!string.IsNullOrEmpty(p.SourcePath)) keepPaths.Add(p.SourcePath);
                                if (!string.IsNullOrEmpty(p.Path)) keepPaths.Add(p.Path);
                            }
                        }
                    }
                    catch { authoritativeOk = false; }
                    try
                    {
                        var regProjects = _mcpServer.Broker.ProjectService?.GetAllRegisteredProjects();
                        if (regProjects != null)
                            foreach (var p in regProjects)
                                if (!string.IsNullOrEmpty(p.Path)) keepPaths.Add(p.Path);
                    }
                    catch { /* secondary source — best-effort, doesn't gate the purge */ }

                    if (!authoritativeOk || keepPaths.Count == 0)
                    {
                        _debugLogService?.Info("MainForm", "Skipped orphan note-tab purge — project enumeration unavailable/empty (fail-closed to avoid deleting legitimate tabs)");
                    }
                    else
                    {
                        int purged = _mcpServer.Broker.TaskDb.PurgeOrphanEmptyNoteTabs(keepPaths);
                        if (purged > 0)
                            _debugLogService?.Info("MainForm", $"Purged {purged} orphan empty note-tab row(s) keyed to non-registered (worktree) paths");
                    }
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"orphan note-tab purge failed: {ex.Message}");
                }

                // Auto-sync Claude Code sessions on startup (background, non-blocking)
                // Scans all registered projects from SQLite, not just CWD
                var startupLineageService = _mcpServer.Broker.SessionLineageService;
                var startupDebugLog = _debugLogService;
                var startupProjectDb = _sharedProjectDatabase;
                var startupBroker = _mcpServer.Broker;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        var projects = startupProjectDb?.GetAllProjects();
                        if (projects == null || projects.Count == 0)
                            return;

                        int totalImported = 0, totalSkipped = 0, totalFailed = 0;

                        foreach (var project in projects)
                        {
                            if (string.IsNullOrEmpty(project.Path))
                                continue;

                            string claudeFolder = Services.SessionLineageService.GetClaudeProjectFolder(project.Path);
                            if (claudeFolder == null)
                                continue;

                            var result = startupLineageService.SyncNewSessions(claudeFolder);
                            totalImported += result.Imported;
                            totalSkipped += result.Skipped;
                            totalFailed += result.Failed;
                        }

                        if (totalImported > 0)
                        {
                            startupDebugLog?.Info("MainForm", $"Session sync (startup): {totalImported} imported, {totalSkipped} skipped, {totalFailed} failed across {projects.Count} projects");
                            startupBroker.FireSessionLineageUpdated(null);
                        }
                    }
                    catch (Exception ex)
                    {
                        startupDebugLog?.Error("MainForm", $"Session sync startup error: {ex.Message}");
                    }
                });

                // Note: Profiles are set to offline in MessageBroker constructor before loading

                _debugLogService?.Error("InitializeMcpServerAndChatPanel", "Step 8: Wiring ServerError event");
                _mcpServer.ServerError += (s, ex) =>
                {
                    // A :5050 "address already in use" bind failure is owned by the dedicated
                    // port-contention path (TryStartRestServerWithContentionHandlingAsync →
                    // classified Retry/Exit dialog). StartAsync raises ServerError before it
                    // rethrows, so without this guard the user would see this raw stack-trace
                    // dialog FIRST and the friendly one second — repeated on every Retry
                    // (task 4fec40e2). Let the contention handler be the sole voice for that case.
                    if (StartupPortContentionClassifier.IsAddressInUse(ex))
                        return;

                    var errorMsg = $"MCP Server error: {ex.Message}\n\nStack Trace:\n{ex.StackTrace}";
                    _debugLogService.Error("MainForm", $"MCP Server error: {ex.Message}");

                    // Show error in UI
                    try
                    {
                        Invoke(new Action(() =>
                        {
                            MessageBox.Show(errorMsg, "MCP Server Runtime Error",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }));
                    }
                    catch { /* Ignore invoke errors */ }
                };

                // Initialize panels with MCP broker (panels were created in InitializeDockPanel)
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 9: Checking chat panel");
                if (_chatPanel == null)
                {
                    throw new InvalidOperationException("Chat panel is null - InitializeDockPanel may not have run");
                }

                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 10: Initializing chat panel");
                _chatPanel.Initialize(_mcpServer.Broker);
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 11: Wiring chat panel events");
                _chatPanel.InjectRequested += OnChatInjectRequested;
                _chatPanel.ReplyRequested += OnChatReplyRequested;
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 12: Initializing tasks panel");
                _tasksPanel.SetDebugLogService(_debugLogService);
                _tasksPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService, _settings);
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 13: Wiring tasks panel events");
                WireTasksPanelEvents(_tasksPanel);

                // Save zoom level to settings whenever user ctrl+wheels in a standalone panel
                _chatPanel.ZoomChanged += (s, zoom) => _settings?.SetChatPanelZoom(zoom);

                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Initializing inbox panel");
                _inboxPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.DefaultInboxRecipient);
                _mcpServer.Broker.AgentAttention.AttentionChanged += OnAgentAttentionChanged;

                // A superseded session (task cafd47b9) removes a CARD without changing any surviving
                // entry, so the change event alone would leave the ghost on screen until something
                // unrelated happened to fire. Both events drive the same full rebuild.
                _mcpServer.Broker.AgentAttention.AttentionRemoved += OnAgentAttentionChanged;
                RefreshPaneAttention();
                RefreshAttentionPanel();

                // Initialize dashboard header alongside other panels (not deferred — deferring
                // caused the header to never appear if RestoreSession hit any issue)
                _dashboardHeader?.Initialize(_mcpServer.Broker);

                // Persist chat messages to database
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 14: Wiring MessageSent event");
                _mcpServer.Broker.MessageSent += OnChatMessageSent;

                // Push notification support - map terminal IDs to documents
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 15: Wiring TerminalRegistered event");
                _mcpServer.Broker.TerminalRegistered += OnMcpTerminalRegistered;
                _mcpServer.Broker.MessagingCredentialsStored += OnMessagingCredentialsStored;

                // A closed terminal takes its attention card with it (task edcdcdd5). Before this,
                // Remove/MarkOffline had no caller at all, so the rail kept cards for terminals that
                // no longer existed.
                _mcpServer.Broker.TerminalDisconnected += OnMcpTerminalDisconnectedForAttention;
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 16: Setting OnMessageDelivery");
                _mcpServer.Broker.OnMessageDelivery = OnMcpMessageDelivery;

                // Ticket 0ff1b520 item 4. Shares the broker's credential store — the same instance the
                // REST layer writes when a terminal's SessionStart hook posts its ingress. Constructed
                // unconditionally: it is inert until credentials exist, and the env off switch is
                // checked per call so it can be disabled without a rebuild.
                _sessionInjector = new MultiTerminal.MCPServer.Services.NamedPipeSessionInjector(
                    _mcpServer.Broker.MessagingCredentials,
                    msg => _debugLogService?.Trace("NativeInject", msg));

                // Browser tab support - route tab requests to correct terminal
                _mcpServer.Broker.BrowserTabRequested += OnBrowserTabRequested;

                // AC2: when the broker swaps an agent's active task, push a
                // task_active_changed event over the agent's channel so the
                // auto-cd hook can react. Subscriber lives in MainForm because
                // the broker is HTTP-free.
                _mcpServer.Broker.TaskActiveChanged += OnBrokerTaskActiveChanged;

                // Task db4b18c6: broadcast worktree_pruning to every live
                // terminal before the broker runs PruneForTaskAsync, so any
                // agent (assignee or helper/subagent) with cwd inside the
                // worktree can cd out before Windows holds an open handle.
                _mcpServer.Broker.WorktreePruning += OnBrokerWorktreePruning;

                // Task be599e08: hook-driven /clear → session-start. The SessionStart(source=clear)
                // hook POSTs to /api/terminals/inject; the broker raises TerminalInjectRequested and
                // we resolve the agent to its terminal and inject "initializing..." so the cleared
                // session gets a turn and runs /multiterminal:session-start. Replaces the unreliable
                // keystroke-sniffing detection (which is kept as a deduped fallback).
                _mcpServer.Broker.TerminalInjectRequested += OnBrokerTerminalInjectRequested;

                // Wire up spawn callback for programmatic terminal spawning
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 17: Checking SpawnService");
                if (_mcpServer.SpawnService == null)
                {
                    throw new InvalidOperationException("SpawnService is null");
                }
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 18: Setting OnSpawnRequested");
                _mcpServer.SpawnService.OnSpawnRequested = (agentName, agentType, workingDir, initialPrompt, spawnerName, spawnerDocId, requestedModel, helperWorktreePath) =>
                    OnSpawnRequested(agentName, agentType, workingDir, initialPrompt, spawnerName, spawnerDocId, requestedModel, helperWorktreePath, fromPhone: false);
                _mcpServer.SpawnService.OnPhoneSpawnRequested = (agentName, workingDir, spawnerName) =>
                    OnSpawnRequested(agentName, null, workingDir, null, spawnerName, null, null, null, fromPhone: true);
                _mcpServer.SpawnService.OnSpawnAgentRequested = OnSpawnAgentRequested;
                _mcpServer.SpawnService.OnCloseRequested = OnSpawnedPaneCloseRequested;
                _mcpServer.SpawnService.Jobs.Collected += OnSpawnJobCollected;
                if (_mcpServer.ProjectOpenService != null)
                {
                    _mcpServer.ProjectOpenService.OnOpenRequested = OnProjectOpenRequested;
                    _mcpServer.ProjectOpenService.OnOpenStateRequested = OnProjectOpenStateRequested;
                }
                if (_mcpServer.GitHubForkService != null)
                {
                    _mcpServer.GitHubForkService.Accounts = () => _sourceControlAccountService?.GetAll();
                    _mcpServer.GitHubForkService.TokenForAccount = id => _sourceControlAccountService?.GetToken(id);
                    _mcpServer.GitHubForkService.Confirm = ConfirmForkAsync;
                }

                // The launch record (task 7d20e94c): one recorder per MT process, on the broker's
                // database, which is open from here on. Panes are created after this (session restore
                // runs later in the constructor), so no launch precedes it.
                _paneLaunchRecorder = new PaneLaunchRecorder(_mcpServer.Broker.TaskDb, _debugLogService);
                _paneLaunches = new PaneLaunchTracker(_paneLaunchRecorder);

                // Gloss backfill writer (task a455e295). The broker decides WHETHER to run one and
                // throttles them; MainForm owns process spawning, so it supplies the how.
                _mcpServer.Broker.GlossWriterSpawner = SpawnGlossWriterAsync;
                _debugLogService?.Trace("InitializeMcpServerAndChatPanel", "Step 19: All wiring complete");

                // Start native agent team watcher
                InitializeTeamWatcher();

                // Initialize and start Oracle advisory agent (always-on, dockable/floatable)
                InitializeOracle();

                // Writes the mtclaude command and puts its folder on the user PATH once (ticket 6c688883).
                // Independent of the REST start, not ordered with it: it runs whether or not the REST host binds,
                // so a port conflict or a declined retry cannot leave the command missing or stale (pipeline
                // Run 1, Codex). Nothing needs it before REST; it only has to happen at every startup.
                _ = Task.Run(() => StandaloneLauncher.EnsureInstalled(
                    StandaloneLauncher.ResolveBinDirectory(), addToUserPath: true,
                    message => _debugLogService?.Info("StandaloneLauncher", message),
                    LaunchCommandBuilder.GetMtPluginPath()));

                // Start MCP server in background
                Task.Run(async () =>
                {
                    try
                    {
                        // Bind the :5050 REST host. If the port is already taken, show a
                        // Retry/Exit dialog that classifies the holder (another MultiTerminal
                        // vs a foreign process) instead of a dead-API error (task 4fec40e2).
                        // A false return means the user chose to exit — stop the init chain.
                        if (!await TryStartRestServerWithContentionHandlingAsync().ConfigureAwait(false))
                        {
                            return;
                        }

                        // Crash recovery: index any unflushed sessions from previous runs
                        // Must run after StartAsync so ProjectService is wired.
                        //
                        // Runs on its OWN background task rather than inline in this (already off-UI-thread)
                        // startup chain. Inline, every step below (activity watcher, liveness reaper, GitHub
                        // watch, plugin check, phone gateway) waited for it, and one long-lived session that
                        // finally went idle is indexed in one go: PR #105 reports a 45 MB transcript taking
                        // minutes, with those services starting that much later. Nothing below reads the
                        // session-memory index, so none of it needs to wait; search returns more as indexing
                        // catches up. It stops when MT closes (_crashRecoveryStop).
                        _ = Task.Run(RunCrashRecoveryIndexing);

                        // The REST host has assigned Broker.ActivityFeedService by now, so the
                        // attention rail's poller can actually be built (task edcdcdd5).
                        StartAgentActivityWatcher();

                        // Disconnects terminals whose Claude process died without a teardown, so the
                        // event-driven panels drop them too (task d1151661 item 3).
                        StartTerminalLivenessReaper();

                        // Checks projects' GitHub repos for new issues and PRs (task 92eeeb47).
                        StartGitHubWatch();

                        // Shows each session's open subagents and reminds it about idle ones (ticket b3590495).
                        StartIdleSubagentSweep();

                        // Once a day, asks GitHub whether a newer MultiTerminal plugin exists (task 4dc459e4).
                        StartPluginUpdateCheck();

                        // Wire terminal stream resolver: resolves any terminal identifier
                        // (terminal ID, DocId, or agent name) to its ConPtyTerminal instance
                        _mcpServer.TerminalStreamService?.SetTerminalResolver(idOrNameOrDocId =>
                        {
                            // Use MessageBroker to resolve flexible identifiers to a terminal info
                            var termInfo = _mcpServer.Broker.GetTerminal(idOrNameOrDocId);
                            if (termInfo == null) return null;

                            // Look up the TerminalDocument by the terminal's registered ID
                            lock (_terminalDocMapLock)
                            {
                                if (_terminalDocMap.TryGetValue(termInfo.Id, out var doc))
                                    return doc.Terminal?.ConPty;
                            }
                            return null;
                        });

                        // Start the MultiRemote phone gateway (Phase 2, task ca6c5344) as a
                        // second in-process host on :5100. Independent of the :5050 REST host;
                        // a failure here must not break the MCP/chat path, so it's isolated.
                        try
                        {
                            // Hand the gateway MT's live, fully-wired service singletons so its
                            // in-process controllers/handlers call them directly (no :5050 hop).
                            // Constructed here — after _mcpServer.StartAsync() and all broker/
                            // spawn/stream UI wiring — so every instance below is live. Port is
                            // the fallback only; MultiRemote:Port in appsettings.json wins.
                            _remoteGateway = CreateGatewayHost();
                            await _remoteGateway.StartAsync();
                            _debugLogService?.Info("MainForm", $"MultiRemote gateway started on {_remoteGateway.Url}");

                            // Wire the Multi-Connect restart hook (task 642c14e3, item 2) so the
                            // Settings tab / config endpoints can re-apply restart-required fields
                            // (port, VapidSubject, NotificationSecret, relay BaseUrl) without a full
                            // app relaunch.
                            MultiTerminal.API.Gateway.MultiConnectConfig.GatewayRestarter = RestartGatewayAsync;
                        }
                        catch (Exception gwEx)
                        {
                            _debugLogService?.Error("MainForm", $"MultiRemote gateway failed to start: {gwEx.Message}");
                        }

                        Invoke(new Action(() =>
                        {
                            _chatPanel?.UpdateConnectionStatus(true);
                            _activityPanel?.Initialize(_mcpServer.Broker.ActivityService, _mcpServer.PoolCoordinator, _mcpServer.Broker, _mcpServer.Broker.TaskDb);
                            _officePanel?.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService);
                            if (_officePanel != null)
                                _officePanel.ZoomChanged += (s, zoom) => _settings?.SetOfficePanelZoom(zoom);
                            _profilePanel?.SetMessageBroker(_mcpServer.Broker);
                            // Refresh projects dropdown now that ProjectService is wired to broker
                            _tasksPanel?.RefreshProjects();
                            var successMsg = $"MCP Server started successfully on port {_mcpServer.Port} at {_mcpServer.Url}";
                            _debugLogService?.Info("MainForm", successMsg);

                            // Also write to status (if status bar exists, we'll add it later)
                            Text = $"MultiTerminal - REST API: Running on port {_mcpServer.Port}";
                        }));
                    }
                    catch (Exception ex)
                    {
                        var detailedError = $"Failed to start MCP server: {ex.Message}\n\n" +
                                          $"Type: {ex.GetType().Name}\n\n" +
                                          $"Stack Trace:\n{ex.StackTrace}";

                        if (ex.InnerException != null)
                        {
                            detailedError += $"\n\nInner Exception: {ex.InnerException.Message}\n" +
                                           $"Inner Stack Trace:\n{ex.InnerException.StackTrace}";
                        }

                        _debugLogService?.Error("MainForm", detailedError);
                        Invoke(new Action(() =>
                        {
                            MessageBox.Show(detailedError + "\n\nThe Chat feature will not be available.",
                                "MCP Server Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }));
                    }
                });
            }
            catch (Exception ex)
            {
                var errorMsg = $"Failed to initialize MCP server: {ex.Message}\n\n" +
                              $"Type: {ex.GetType().Name}\n\n" +
                              $"Stack Trace:\n{ex.StackTrace}";

                if (ex.InnerException != null)
                {
                    errorMsg += $"\n\nInner Exception: {ex.InnerException.Message}\n" +
                               $"Inner Stack Trace:\n{ex.InnerException.StackTrace}";
                }

                // Write to log file for debugging
                try
                {
                    var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "multiterminal", "startup-error.log");
                    File.WriteAllText(logPath, $"{DateTime.Now}\n\n{errorMsg}\n\n{ex.ToString()}");
                }
                catch { }

                _debugLogService?.Error("MainForm", errorMsg);
                MessageBox.Show(errorMsg + $"\n\nLog file: {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "multiterminal", "startup-error.log")}\n\nThe Chat feature will not be available.",
                    "MCP Server Initialization Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Start the :5050 REST host, converting an "address already in use" bind failure into
        /// a friendly Retry/Exit dialog (task 4fec40e2). Returns true once the host is bound,
        /// false if the user chose to exit. Non-contention failures propagate to the caller's
        /// existing generic startup-error handler unchanged.
        /// </summary>
        private async Task<bool> TryStartRestServerWithContentionHandlingAsync()
        {
            while (true)
            {
                try
                {
                    await _mcpServer.StartAsync().ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex) when (StartupPortContentionClassifier.IsAddressInUse(ex))
                {
                    _debugLogService?.Error("MainForm", $":5050 bind failed (address already in use): {ex.Message}");

                    if (ResolvePortContentionDialog(_mcpServer.Port) == DialogResult.Retry)
                    {
                        continue; // user freed the port (or wants another attempt)
                    }

                    // User chose to exit — tear down the app rather than run with a dead API.
                    try
                    {
                        Invoke(new Action(Application.Exit));
                    }
                    catch (Exception exitEx)
                    {
                        // The window handle may not be created yet if the bind failed very early
                        // (Invoke throws). Fall back to a hard exit so a held port can't leave a
                        // headless dead-API process running (task 4fec40e2 debugger MEDIUM).
                        _debugLogService?.Error("MainForm", $"Application.Exit during port-contention exit failed, forcing process exit: {exitEx.Message}");
                        Environment.Exit(0);
                    }

                    return false;
                }
            }
        }

        /// <summary>
        /// Probe + classify the current :5050 holder and show the Retry/Cancel dialog. The
        /// probe/lookup/message decisions belong to the pure StartupPortContentionClassifier;
        /// this method is only the WinForms glue. Returns the user's choice (Retry or Cancel).
        /// </summary>
        private DialogResult ResolvePortContentionDialog(int port)
        {
            var probe = StartupHealthProbe.Probe(port);
            // Always resolve the real OS owner: needed both to name a foreign holder AND to
            // cross-check a marker-positive probe against the actual socket owner — a hostile
            // process can echo our public marker but cannot fake which PID owns :5050
            // (task 4fec40e2 security finding).
            PortHolderInfo holder = TcpPortOwnerLookup.Lookup(port);
            // Verify a marker-positive probe against the OS-resolved owner's process identity,
            // NOT the spoofable HTTP body (task 4fec40e2). A genuine second MultiTerminal owns the
            // socket under this same executable name; a foreign squatter does not.
            string expectedProcessName;
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                expectedProcessName = self.ProcessName;
            }
            catch (Exception)
            {
                expectedProcessName = "MultiTerminal";
            }

            var verdict = StartupPortContentionClassifier.ClassifyWithOwner(probe, holder, expectedProcessName);

            string message = StartupPortContentionClassifier.BuildMessage(verdict, port, probe, holder);
            string caption = verdict == PortContentionVerdict.MultiTerminalAlreadyRunning
                ? "MultiTerminal already running"
                : "MultiTerminal — port in use";

            DialogResult result = DialogResult.Cancel;
            try
            {
                Invoke(new Action(() =>
                {
                    result = MessageBox.Show(message, caption, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
                }));
            }
            catch (Exception ex)
            {
                // If we can't even show the dialog (e.g. no window handle yet), default to exit.
                _debugLogService?.Error("MainForm", $"Port-contention dialog failed to show: {ex.Message}");
                result = DialogResult.Cancel;
            }

            return result;
        }

        // Serializes Multi-Connect gateway restarts so two rapid Save/Restart clicks can't
        // race a half-disposed host against a fresh StartAsync (task 642c14e3, item 2).
        private readonly System.Threading.SemaphoreSlim _gatewayRestartLock = new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>
        /// Builds a MultiRemote gateway host from MT's live service singletons. Single source of the
        /// ctor arg list + port fallback so the startup and restart paths can't drift (task 642c14e3).
        /// Port 5100 is only the fallback — the host resolves the effective port from settings/appsettings.
        /// </summary>
        private MultiTerminal.API.Gateway.MultiRemoteGatewayHost CreateGatewayHost()
            => new MultiTerminal.API.Gateway.MultiRemoteGatewayHost(
                5100,
                _mcpServer?.Broker,
                _mcpServer?.SpawnService,
                _mcpServer?.TerminalStreamService,
                _sharedProjectDatabase);

        /// <summary>
        /// Restarts the MultiRemote phone gateway in-process (StopAsync → Dispose → reconstruct →
        /// StartAsync) so restart-required Multi-Connect fields — gateway port, VapidSubject,
        /// NotificationSecret, relay BaseUrl — re-apply WITHOUT a full app relaunch (task 642c14e3,
        /// item 2). The new host re-reads the resolver, so settings.txt changes take effect here.
        /// Wired to <see cref="MultiTerminal.API.Gateway.MultiConnectConfig.GatewayRestarter"/> at
        /// startup; the Settings tab / config endpoints invoke it. Throws on failure so callers can
        /// surface a clear pass/fail to the user.
        /// </summary>
        public async Task RestartGatewayAsync()
        {
            await _gatewayRestartLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var old = _remoteGateway;
                _remoteGateway = null;
                if (old != null)
                {
                    try { await old.StopAsync().ConfigureAwait(false); } catch (Exception ex) { _debugLogService?.Error("MainForm", $"Gateway stop during restart failed: {ex.Message}"); }
                    try { old.Dispose(); } catch (Exception ex) { _debugLogService?.Error("MainForm", $"Gateway dispose during restart failed: {ex.Message}"); }
                }

                // Reconstruct with the same live service singletons the original used. Port is the
                // fallback only — the new host resolves the effective port from settings/appsettings.
                // Dedicated local + finally dispose so a failed StartAsync can't leak the host (CA2000);
                // null it after ownership transfers to the field on success.
                MultiTerminal.API.Gateway.MultiRemoteGatewayHost fresh = null;
                try
                {
                    fresh = CreateGatewayHost();
                    await fresh.StartAsync().ConfigureAwait(false);
                    _remoteGateway = fresh;
                    _debugLogService?.Info("MainForm", $"MultiRemote gateway restarted on {fresh.Url}");
                    fresh = null;
                }
                finally
                {
                    fresh?.Dispose();
                }
            }
            finally
            {
                _gatewayRestartLock.Release();
            }
        }

        private async void OnChatInjectRequested(object sender, InjectMessageEventArgs e)
        {
            // Find the terminal by identity using _terminalDocMap (more reliable than _dockPanel.Documents).
            // Never by TabText: that is display text, and a placeholder tab titled "Proj" would take a
            // message meant for an agent named "Proj" (158d60ac).
            TerminalDocument targetTerminal = null;
            lock (_terminalDocMapLock)
            {
                targetTerminal = TerminalDocument.FindByIdentity(_terminalDocMap.Values, e.TerminalName);
            }

            if (targetTerminal != null)
            {
                // TEST: Removed Activate() to prevent focus stealing
                // targetTerminal.Activate();
                // await Task.Delay(50);  // Let activation settle
                await targetTerminal.InjectInputAsync(e.Content);
            }
        }

        /// <summary>
        /// Subscribes every host-side handler the kanban board needs. Call this at every
        /// TasksPanelDocument creation site — the board has three, and an event wired at only one
        /// of them is dead on the other two with no error anywhere (task 60665c6c).
        /// </summary>
        /// <param name="panel">The freshly constructed board.</param>
        private void WireTasksPanelEvents(TasksPanelDocument panel)
        {
            panel.InjectRequested += OnChatInjectRequested; // Reuse same inject handler
            panel.ZoomChanged += (s, zoom) => _settings?.SetTasksPanelZoom(zoom);

            // Board HUD layout persistence (task f5744489). Wired HERE, with the board's other
            // events, for the reason in this method's summary: the board has three construction
            // sites, and anything wired at only one of them is dead at the other two with no error.
            //
            // No cross-panel propagation loop, unlike the TerminalDocument zoom fan-out: those three
            // sites are alternative ways to create THE board, not three simultaneous boards, so
            // there is no sibling to propagate to. Writing to settings is the whole job.
            panel.HudTabZoomChanged += (s, e) => _settings?.SetHudTabZoom(e.ZoomKey, e.Zoom);
            panel.HudSplitRatioChanged += (s, ratio) => _settings?.SetTasksPanelHudSplitRatio(ratio);
        }

        // OnPlanGraphRequested was DELETED here (task f5744489), and it is worth recording what it
        // did rather than leaving a silent gap. It turned "which card was clicked" into "whose HUD
        // do I commandeer": the assignee's terminal if one could be matched by name, otherwise
        // merely _lastActiveTerminal — so an UNASSIGNED card landed in whichever terminal the Owner
        // happened to touch last, a terminal chosen by accident and now displaying a ticket it had
        // no relationship to.
        //
        // No host-side resolution replaces it, because the question no longer arises. The board's
        // own HUD lives in the board's panel and shows the selected card; nothing has to decide
        // whose window to borrow. See TasksPanelDocument.BuildBoardHud.

        private async void OnChatReplyRequested(object sender, ReplyMessageEventArgs e)
        {
            // Find the terminal by the sender's identity using _terminalDocMap (more reliable than
            // _dockPanel.Documents). Never by TabText, which is display text (158d60ac).
            TerminalDocument targetTerminal = null;
            lock (_terminalDocMapLock)
            {
                targetTerminal = TerminalDocument.FindByIdentity(_terminalDocMap.Values, e.SenderName);
            }

            if (targetTerminal != null)
            {
                // Inject a prompt to reply to the message
                // Using the mcp__multiterminal__send_reply tool with the message ID
                string replyPrompt = $"Reply to message {e.MessageId}: ";

                // TEST: Removed Activate() to prevent focus stealing
                // targetTerminal.Activate();
                // await Task.Delay(50);  // Let activation settle
                await targetTerminal.InjectInputAsync(replyPrompt);
            }
        }

        private void OnChatMessageSent(object sender, MCPServer.Models.Message message)
        {
            // Persist chat message to centralized database
            Task.Run(() =>
            {
                var logPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "multiterminal", "chat-save.log");

                void Log(string msg) {
                    var line = $"{DateTime.Now:HH:mm:ss.fff} {msg}\n";
                    _debugLogService?.Info("ChatSave", $"{msg}");
                    try { System.IO.File.AppendAllText(logPath, line); } catch { }
                }

                try
                {
                    Log($"START: From={message.From}, To={message.To}, Id={message.Id}");

                    _chatTaskDatabase.SaveChatMessage(
                        message.Id,
                        message.From,
                        message.To,
                        message.Content,
                        message.Timestamp,
                        message.IsBroadcast
                    );
                    Log($"SUCCESS - saved message {message.Id}");
                }
                catch (Exception ex)
                {
                    Log($"FAILED: {ex.GetType().Name}: {ex.Message}");
                    Log($"Stack: {ex.StackTrace}");
                }
            });
        }

        /// <summary>
        /// Handles a hook-driven terminal injection request (POST /api/terminals/inject, raised
        /// via MessageBroker.TerminalInjectRequested). Resolves the agent name to its
        /// TerminalDocument and routes through the shared, deduped post-/clear trigger on the UI
        /// thread. This is the reliable replacement for keystroke-sniffing /clear detection
        /// (task be599e08) — the SessionStart(source=clear) hook fires on every /clear.
        /// </summary>
        private void OnBrokerTerminalInjectRequested(object sender, TerminalInjectEventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnBrokerTerminalInjectRequested(sender, e)));
                return;
            }

            TerminalDocument targetDoc = null;
            lock (_terminalDocMapLock)
            {
                if (!string.IsNullOrWhiteSpace(e.AgentName))
                    _agentNameToTerminalDoc.TryGetValue(e.AgentName, out targetDoc);
            }

            if (targetDoc?.Terminal == null)
            {
                _debugLogService?.Info("MainForm", $"TerminalInjectRequested: no live terminal for agent '{e.AgentName}'");
                return;
            }

            // Kind=="submit" (task 1d6e599d): type the text and press Enter as a normal
            // prompt submission. Used by the self-clear MCP tool to submit "/clear" into the
            // agent's own terminal. Best-effort, fire-and-forget — matches the broker's
            // "delivery is the subscriber's responsibility" contract. NOT routed through the
            // post-/clear dedup trigger (that's for the SessionStart(source=clear) recovery).
            // Kind=="compact-continue" (ticket c0ebcfd4): the plugin reports a finished compaction.
            // Only the pane that armed it, and only once, gets the continue prompt.
            if (string.Equals(e.Kind, "compact-continue", StringComparison.OrdinalIgnoreCase))
            {
                StartCompactContinue(targetDoc, e);
                return;
            }

            // Kind=="compact-starting" (ticket c0ebcfd4): the plugin's PreCompact hook names the trigger,
            // so only a MANUAL compaction can claim the request (see CompactContinueGate).
            if (string.Equals(e.Kind, "compact-starting", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(targetDoc.DocId, e.DocId, StringComparison.Ordinal))
                {
                    targetDoc.Terminal.NoteCompactionStarting(string.Equals(e.Text, "manual", StringComparison.Ordinal));
                }
                else
                {
                    _debugLogService?.Trace("MainForm", $"compact-starting for '{e.AgentName}': docId does not match the pane registered under that name; ignored");
                }

                return;
            }

            if (string.Equals(e.Kind, "submit", StringComparison.OrdinalIgnoreCase))
            {
                // An agent-requested /compact (compact_my_context) waits for an empty input line, then
                // arms THIS pane to continue once the compaction finishes (InjectCompactWhenLineClearAsync).
                if (e.ContinueAfterCompact && e.Text != null && e.Text.StartsWith("/compact", StringComparison.Ordinal))
                {
                    _ = InjectCompactWhenLineClearAsync(targetDoc, e);
                    return;
                }

                // An agent-requested /clear (clear_my_context) with a continueWith note (ticket cc2e51ff): the pane
                // holds the note BEFORE the /clear is typed, so the post-clear prompt the SessionStart hook asks for
                // carries it into the fresh session. Every agent /clear arms, a blank note included, so an older note
                // is never attached to this clear; a /clear that could not be typed disarms it again (pipeline Run 1).
                bool agentClear = e.Text != null && e.Text.Trim().Equals("/clear", StringComparison.Ordinal);
                var clearTerminal = targetDoc.Terminal;
                if (agentClear)
                {
                    // Any older note is dropped now; this clear's note is armed when its /clear is typed.
                    clearTerminal.ArmClearContinue(null);
                    // Typed only once the agent's turn is over (ticket f7b472c9): clear_my_context runs inside that
                    // turn, and a /clear typed then waits in Claude Code's input queue, where a message delivered
                    // before the turn ends is submitted together with it and nothing is cleared.
                    StartAgentClearWhenIdle(targetDoc, e);
                    return;
                }

                _ = targetDoc.InjectInputAsync(e.Text).ContinueWith(
                    t => _debugLogService?.Error("MainForm", $"TerminalInjectRequested(submit) for '{e.AgentName}' faulted: {t.Exception?.GetBaseException().Message}"),
                    System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                return;
            }

            // Default (Kind=="clear-trigger"): funnel through the deduped trigger so the hook
            // path and the keystroke fallback can't double-inject for the same /clear.
            targetDoc.Terminal.TriggerClearSessionStart("hook", e.Text);
        }

        /// <summary>
        /// Types an agent-requested <c>/compact</c> once the pane's input line is empty and nobody has
        /// typed for a moment (<see cref="CompactInjectWait"/>, live TEST 4 of ticket c0ebcfd4: typed into
        /// the Owner's half-written text, the two were submitted as one ordinary message). Arms the
        /// continue only then, so the Owner's typing that was waited out does not count against it.
        /// A line that never clears drops the request. Runs on the UI thread.
        /// </summary>
        private async System.Threading.Tasks.Task InjectCompactWhenLineClearAsync(TerminalDocument targetDoc, TerminalInjectEventArgs e)
        {
            var terminal = targetDoc.Terminal;
            var started = DateTime.UtcNow;
            bool waited = false;
            try
            {
                while (true)
                {
                    if (terminal.IsDisposed || !terminal.IsLiveForInjection)
                    {
                        _debugLogService?.Info("MainForm", $"compact request for '{e.AgentName}' dropped: the pane is no longer running");
                        return;
                    }

                    var step = CompactInjectWait.Decide(terminal.InputLineHasTypedText, terminal.LastUserInputUtc, started, DateTime.UtcNow);
                    if (step == CompactInjectStep.Inject) break;
                    if (step == CompactInjectStep.GiveUp)
                    {
                        _debugLogService?.Warning("MainForm", $"compact request for '{e.AgentName}' dropped: the input line held typed text for {CompactInjectWait.MaxWait.TotalMinutes:0} minutes");
                        return;
                    }

                    if (!waited)
                    {
                        waited = true;
                        _debugLogService?.Info("MainForm", $"compact request for '{e.AgentName}': someone is typing in the pane; waiting for the line to clear");
                    }

                    await System.Threading.Tasks.Task.Delay(CompactInjectWait.Poll);
                }

                terminal.ArmCompactContinue();
                DateTime injectedAt = DateTime.UtcNow;

                // The Enter goes only if nobody typed since just before the text was written (ticket 354f1efa
                // pipeline Run 1): an Owner who starts typing during the settle keeps their text unsent.
                var submit = await terminal.InjectAndSubmitUnlessTypedAsync(e.Text, CompactSubmitCheck.EnterSettleMs);
                if (submit.Outcome != GuardedSubmitOutcome.Submitted || submit.Epoch is not long epoch)
                {
                    terminal.DisarmCompactContinue();
                    _debugLogService?.Warning("MainForm", submit.Outcome == GuardedSubmitOutcome.OwnerTyped
                        ? $"compact request for '{e.AgentName}': someone typed while it was being entered, so it was left unsent in the input line"
                        : $"compact request for '{e.AgentName}' could not be submitted (the pane could not be asked)");
                    return;
                }

                // Its own catch: a failure while verifying must not disarm a /compact that went in.
                try
                {
                    await VerifyCompactSubmittedAsync(terminal, e, injectedAt, epoch);
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"compact request for '{e.AgentName}': verifying the submit faulted: {ex.GetBaseException().Message}");
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"TerminalInjectRequested(submit) for '{e.AgentName}' faulted: {ex.GetBaseException().Message}");
                if (!terminal.IsDisposed) terminal.DisarmCompactContinue();
            }
        }

        /// <summary>
        /// Checks that the /compact just typed was submitted, and presses Enter once more when its text is
        /// still in the input line and nobody has typed (ticket 354f1efa; the decisions are
        /// <see cref="CompactSubmitCheck"/>'s). Never a third Enter; the continue request stays armed. UI thread.
        /// </summary>
        private async System.Threading.Tasks.Task VerifyCompactSubmittedAsync(Controls.TerminalControl terminal, TerminalInjectEventArgs e, DateTime injectedAt, long inputEpoch)
        {
            bool enterResent = false;
            while (true)
            {
                await System.Threading.Tasks.Task.Delay(CompactSubmitCheck.CheckDelay);
                if (terminal.IsDisposed || !terminal.IsLiveForInjection)
                {
                    return;
                }

                bool started = terminal.LastCompactionStartingUtc is DateTime startedAt && startedAt >= injectedAt;
                bool? stillInLine = null;
                if (!started)
                {
                    string screen = await terminal.ReadScreenNearCursorAsync(CompactSubmitCheck.RowsAbove);
                    if (screen != null)
                    {
                        stillInLine = CompactSubmitCheck.LineStillHolds(screen, e.Text);
                    }
                }

                bool someoneTyped = terminal.InputLineHasTypedText || (terminal.LastUserInputUtc is DateTime typedAt && typedAt >= injectedAt);
                var step = CompactSubmitCheck.Decide(started, stillInLine, someoneTyped, enterResent);

                if (step == CompactSubmitStep.Verified)
                {
                    string how = started ? "compaction started" : "input line cleared";
                    string extra = enterResent ? ", after one extra Enter" : "";
                    _debugLogService?.Info("MainForm", $"compact request for '{e.AgentName}' submitted ({how}{extra})");
                    return;
                }

                if (step == CompactSubmitStep.NotVerified)
                {
                    string why;
                    if (stillInLine == null) why = "the screen could not be read";
                    else if (enterResent) why = "its text is still in the input line after one extra Enter";
                    else why = "someone typed in the pane, so no Enter was sent";
                    _debugLogService?.Warning("MainForm", $"compact request for '{e.AgentName}' not verified as submitted: {why}");
                    return;
                }

                // SendEnterAgain: one more Enter, sent by the page only if nobody typed since the inject.
                _debugLogService?.Warning("MainForm", $"compact request for '{e.AgentName}': the /compact is still in the input line; pressing Enter once more");
                enterResent = true;
                bool? sent = await terminal.SendEnterUnlessTypedSinceAsync(inputEpoch);
                if (sent != true)
                {
                    _debugLogService?.Warning("MainForm", sent == false
                        ? $"compact request for '{e.AgentName}': someone typed in the pane, so the extra Enter was not sent"
                        : $"compact request for '{e.AgentName}': the extra Enter could not be sent");
                    return;
                }
            }
        }

        /// <summary>
        /// After a compaction the pane asked for (compact_my_context), waits until the agent is idle,
        /// types the continue prompt and checks that a turn started (ticket c0ebcfd4). The decisions
        /// are <see cref="CompactContinueSequencer"/>'s; this only wires the pane and the feed to it.
        /// Called on the UI thread.
        /// </summary>
        private void StartCompactContinue(TerminalDocument targetDoc, TerminalInjectEventArgs e)
        {
            // The pane is named by the hook's MULTITERMINAL_DOC_ID, so a caller that only knows the
            // agent's name cannot fire another pane's continue. Checked BEFORE consuming, so a stray
            // report leaves a genuine armed request in place.
            if (!string.Equals(targetDoc.DocId, e.DocId, StringComparison.Ordinal))
            {
                _debugLogService?.Info("MainForm", $"compact-continue for '{e.AgentName}': docId does not match the pane registered under that name; ignored");
                return;
            }

            var terminal = targetDoc.Terminal;
            if (!terminal.TryConsumeCompactContinue())
            {
                _debugLogService?.Trace("MainForm", $"compact-continue for '{e.AgentName}': not armed, or not a manual compaction; nothing to do");
                return;
            }

            // The runner polls SQLite, so it runs off the UI thread; everything that touches the pane
            // is marshalled back here.
            var runner = new CompactContinueRunner(
                _mcpServer?.Broker?.ActivityFeedService,
                e.AgentName,
                paneAlive: () => OnUiThread(() => !terminal.IsDisposed && terminal.IsLiveForInjection, false),
                lastUserInput: () => OnUiThread(() => terminal.LastUserInputUtc, (DateTime?)null),
                type: text => OnUiThread(() => terminal.TypeAndSubmitAsync(text), System.Threading.Tasks.Task.CompletedTask),
                sendEnter: () => OnUiThread(() => terminal.SendEnterAsync(), System.Threading.Tasks.Task.FromResult(false)),
                log: msg => _debugLogService?.Info("MainForm", msg),
                // The input line accepts typing for the whole compaction, so any keystroke since the
                // request was armed counts. The /compact's own Enter is a lone CR, which
                // TerminalControl.CountsAsUserInput excludes, so no timing window (pipeline runs 3-4).
                ownerInputSinceUtc: terminal.CompactArmedUtc);

            _ = System.Threading.Tasks.Task.Run(runner.RunAsync).ContinueWith(
                t => _debugLogService?.Error("MainForm", $"compact-continue for '{e.AgentName}' faulted: {t.Exception?.GetBaseException().Message}"),
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// Types an agent-requested <c>/clear</c> once its pane is idle (ticket f7b472c9), the way the compact
        /// continue waits (<see cref="CompactContinueRunner"/>: a TURN_END with no later work, or 10 s with no
        /// activity over healthy feed reads, read from the feed position taken here, when the request arrived).
        /// MT's own messages to the pane are held meanwhile (<see cref="ClearMessageHold"/>). Not typed when
        /// someone types in the pane after the request or has text on its input line, or the agent is still
        /// working after 5 min (a permission prompt would take the Enter): the note is dropped, the hold released,
        /// and a warning logged. With no activity feed it is typed at once, as before. A newer request for the
        /// same pane supersedes this one: this one then types nothing and leaves the newer one's note and hold alone.
        /// </summary>
        private void StartAgentClearWhenIdle(TerminalDocument targetDoc, TerminalInjectEventArgs e)
        {
            var terminal = targetDoc.Terminal;
            var requestedUtc = DateTime.UtcNow;
            int generation = terminal.MessageHold.Begin(requestedUtc);

            var feed = _mcpServer?.Broker?.ActivityFeedService;
            long? watermark = null;
            try
            {
                if (feed != null) watermark = feed.GetMaxActivityId();
            }
            catch (Exception ex)
            {
                // The runner takes it at its first read instead.
                _debugLogService?.Trace("MainForm", $"agent /clear for '{e.AgentName}': feed position not read now ({ex.Message})");
            }

            bool typed = false;
            bool superseded = false;

            // On the UI thread. The continue note is armed, and the note and the hold marked typed, right BEFORE the
            // /clear goes in: the note expires 2 min after it is armed and the wait for the turn can be longer, and
            // in an idle pane the clear runs at once, so its SessionStart hook can arrive before a mark made after
            // typing. A /clear that could not be typed undoes both below.
            System.Threading.Tasks.Task<bool> TypeClear()
            {
                if (!terminal.MessageHold.IsCurrent(generation))
                {
                    superseded = true;
                    return System.Threading.Tasks.Task.FromResult(false);
                }

                if (terminal.InputLineHasTypedText)
                {
                    _debugLogService?.Warning("MainForm", $"agent /clear for '{e.AgentName}': the input line has text on it; not typing into it");
                    return System.Threading.Tasks.Task.FromResult(false);
                }

                terminal.ArmClearContinue(e.ContinueAfterClear);
                terminal.NoteClearContinueTyped();
                terminal.MessageHold.ClearTyped(DateTime.UtcNow);
                return targetDoc.InjectInputAsync("/clear");
            }

            var runner = new CompactContinueRunner(
                feed,
                e.AgentName,
                paneAlive: () => OnUiThread(() => !terminal.IsDisposed && terminal.IsLiveForInjection, false),
                lastUserInput: () => OnUiThread(() => terminal.LastUserInputUtc, (DateTime?)null),
                type: _ => OnUiThread(
                    () => TypeClear().ContinueWith(
                        t =>
                        {
                            if (t.IsFaulted)
                                _debugLogService?.Warning("MainForm", $"agent /clear for '{e.AgentName}': typing failed ({t.Exception?.GetBaseException().Message})");
                            typed = t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && t.Result;
                        },
                        System.Threading.Tasks.TaskScheduler.Default),
                    System.Threading.Tasks.Task.CompletedTask),
                sendEnter: () => System.Threading.Tasks.Task.FromResult(false),
                log: msg => _debugLogService?.Info("MainForm", msg),
                ownerInputSinceUtc: requestedUtc,
                text: "/clear",
                label: "agent /clear",
                verifyAfterTyping: false,
                initialWatermark: watermark);

            void Undo()
            {
                if (superseded || !terminal.MessageHold.IsCurrent(generation))
                {
                    _debugLogService?.Info("MainForm", $"agent /clear for '{e.AgentName}': superseded by a newer request; not typed");
                    return;
                }

                terminal.DisarmClearContinue();
                terminal.MessageHold.Release(generation);
                _debugLogService?.Warning("MainForm", $"/clear for '{e.AgentName}' was not typed; its continue note was dropped");
            }

            async System.Threading.Tasks.Task RunAsync()
            {
                if (feed == null)
                {
                    _debugLogService?.Warning("MainForm", $"agent /clear for '{e.AgentName}': no activity feed, so the turn's end cannot be seen; typing it now");
                    typed = await OnUiThread(TypeClear, System.Threading.Tasks.Task.FromResult(false)).ConfigureAwait(false);
                }
                else
                {
                    await runner.RunAsync().ConfigureAwait(false);
                }

                if (!typed) Undo();
            }

            _ = System.Threading.Tasks.Task.Run(RunAsync).ContinueWith(
                t =>
                {
                    _debugLogService?.Error("MainForm", $"agent /clear for '{e.AgentName}' faulted: {t.Exception?.GetBaseException().Message}");
                    Undo();
                },
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>Runs <paramref name="func"/> on the UI thread; <paramref name="fallback"/> once the form is closing or gone.</summary>
        private T OnUiThread<T>(Func<T> func, T fallback)
        {
            try
            {
                if (IsDisposed || Disposing) return fallback;
                return InvokeRequired ? (T)Invoke(func) : func();
            }
            catch (ObjectDisposedException)
            {
                return fallback;
            }
            catch (InvalidOperationException)
            {
                return fallback;
            }
        }

        private void OnBrowserTabRequested(object sender, BrowserTabEventArgs e)
        {
            // Thread id, not InvokeRequired: a request before this form has a handle must not build the
            // tab's WebView2 on the REST thread (GitHub #38).
            if (Environment.CurrentManagedThreadId != _uiThreadId)
            {
                RunOnUiThread(() => OnBrowserTabRequested(sender, e), wait: true);
                return;
            }

            // Resolve terminal ID/name to a TerminalDocument
            var terminal = _mcpServer.Broker.GetTerminal(e.TerminalId);
            if (terminal == null)
            {
                _debugLogService?.Warning("MainForm", $"BrowserTabRequested: terminal not found: {e.TerminalId}");
                return;
            }

            TerminalDocument targetDoc = null;
            lock (_terminalDocMapLock)
            {
                _terminalDocMap.TryGetValue(terminal.Id, out targetDoc);
            }

            // Fallback: search by DocId or name
            if (targetDoc == null)
            {
                targetDoc = _gridManager.GetAllTerminalDocuments()
                    .FirstOrDefault(t =>
                        t.DocId == terminal.DocId ||
                        (t.CustomTitle?.Equals(terminal.Name, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            if (targetDoc == null)
            {
                _debugLogService?.Info("MainForm", $"BrowserTabRequested: no TerminalDocument found for {e.TerminalId}");
                return;
            }

            switch (e.Action)
            {
                case "open":
                    // Page messages are buffered in BrowserTabPage._receivedMessages and retrieved
                    // on demand via get_browser_messages — no push wiring needed. (Previously every
                    // page postMessage was written to the agent's inbox, which the now-removed
                    // InboxMonitor turned into a [cm] nudge typed into the host terminal.)
                    var page = targetDoc.AddBrowserTab(e.TabId, e.Title, e.Url, e.HtmlContent, _currentTheme.IsDark);
                    // Task 2be35d18: an agent's tab does not keep focus it took while loading.
                    if (page != null)
                        page.AfterPageLoad = p => { if (!p.IsDisposed) KeepFocusAfterWebLoad($"Browser tab '{p.Title}'", p.HasKeyboardFocus); };
                    break;
                case "update":
                    targetDoc.SetBrowserContent(e.TabId, e.Title, e.Url, e.HtmlContent);
                    break;
                case "close":
                    targetDoc.RemoveBrowserTab(e.TabId);
                    break;
                case "execute_script":
                    _ = HandleExecuteScriptAsync(targetDoc, e);
                    break;
                case "get_console_logs":
                    _ = HandleGetConsoleLogsAsync(targetDoc, e);
                    break;
                case "get_element_content":
                    _ = HandleGetElementContentAsync(targetDoc, e);
                    break;
                case "capture_screenshot":
                    _ = HandleCaptureScreenshotAsync(targetDoc, e);
                    break;
                case "post_message":
                    _ = HandlePostMessageAsync(targetDoc, e);
                    break;
                case "get_messages":
                    _ = HandleGetMessagesAsync(targetDoc, e);
                    break;
            }
        }

        private async Task HandleExecuteScriptAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult("{\"error\": \"Tab not found\"}");
                    return;
                }
                var result = await tab.ExecuteScriptAsync(e.Script);
                e.ResultTcs?.TrySetResult(result);
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
        }

        private async Task HandleGetConsoleLogsAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult("[]");
                    return;
                }
                var logs = await tab.GetConsoleLogsAsync(e.Limit);
                var json = System.Text.Json.JsonSerializer.Serialize(logs);
                e.ResultTcs?.TrySetResult(json);
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
        }

        private async Task HandleGetElementContentAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult("{\"error\": \"Tab not found\"}");
                    return;
                }
                var result = await tab.GetElementContentAsync(e.Selector, e.Property);
                e.ResultTcs?.TrySetResult(result);
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
        }

        private async Task HandleCaptureScreenshotAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult(null);
                    return;
                }
                var pngBytes = await tab.CaptureScreenshotAsync();
                if (pngBytes == null || pngBytes.Length == 0)
                {
                    e.ResultTcs?.TrySetResult(null);
                    return;
                }
                var base64 = Convert.ToBase64String(pngBytes);
                e.ResultTcs?.TrySetResult(base64);
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
        }

        private Task HandlePostMessageAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult("{\"error\": \"Tab not found\"}");
                    return Task.CompletedTask;
                }
                tab.PostMessageToPage(e.MessageData);
                e.ResultTcs?.TrySetResult("{\"success\": true}");
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
            return Task.CompletedTask;
        }

        private Task HandleGetMessagesAsync(TerminalDocument doc, BrowserTabEventArgs e)
        {
            try
            {
                var tab = doc.GetBrowserTab(e.TabId);
                if (tab == null)
                {
                    e.ResultTcs?.TrySetResult("[]");
                    return Task.CompletedTask;
                }
                var messages = tab.GetReceivedMessages(e.Limit);
                var json = System.Text.Json.JsonSerializer.Serialize(messages);
                e.ResultTcs?.TrySetResult(json);
            }
            catch (Exception ex)
            {
                e.ResultTcs?.TrySetException(ex);
            }
            return Task.CompletedTask;
        }

        private void OnMcpTerminalRegistered(object sender, TerminalInfo e)
        {
            // Ignore temporary subagents (e.g. "Agent Alice") - they are internal Claude Code
            // subagents that should not change the parent terminal's tab or appear in activity
            if (IsTemporaryAgent(e.Name))
            {
                _debugLogService?.Info("MainForm", $"Ignoring temporary agent registration: {e.Name}");
                return;
            }

            // The attention card exists from the moment the terminal does, not from its first
            // notification 10-15s later (task edcdcdd5). Pre-registration raises this event before
            // the shell even launches, which is the earliest point the agent has a name.
            //
            // EXCEPT the "Unassigned" sentinel. Session restore registers every terminal under that
            // shared name and the broker later RENAMES the TerminalInfo in place (no disconnect is
            // ever raised for "Unassigned"), so a card minted here would be a permanent phantom
            // shared by N terminals. The broker skips profile creation for it for the same reason.
            // The card appears on the real-name re-registration seconds later (pipeline run 1).
            if (!IsUnassignedSentinel(e.Name))
            {
                try
                {
                    _mcpServer?.Broker?.AgentAttention?.NoteTerminalStarted(e.Name);
                }
                catch (Exception attnEx)
                {
                    // Must not abort the terminal-to-document mapping below.
                    _debugLogService?.Error("AttentionPanel", $"Card creation on register failed: {attnEx.Message}");
                }

                // A pane can learn its name here while an entry for that name already exists, which
                // raises no attention change (task 51a8a17b, pipeline Run 2). Posted, so it runs on
                // the UI thread after the mapping below.
                try
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(RefreshPaneAttention));
                }
                catch (InvalidOperationException)
                {
                    // The form is tearing down; nothing to colour.
                }
            }

            // Map the MCP terminal ID to the TerminalDocument. The decision lives in
            // TerminalRegistrationBinder so it can be unit-tested (task 19a26090): docId first, and a
            // registration that also echoes that pane's launch nonce is the pane's own process and binds
            // there unconditionally. Otherwise name match, the 1:1 guard and the fd3437e6 nonce gate,
            // unchanged. No last-resort fallback: the old _lastActiveTerminal fallback misrouted two
            // terminals registering in quick succession.
            //
            // Snapshot, resolve and commit run as ONE step on the UI thread (task 5e1dea4c), for every
            // route: the pane's nonce, title and identity only change on the UI thread, so a binding
            // decided and committed there cannot be overtaken by the pane ending its launch and being
            // relaunched. See TerminalRegistrationRouter for why this beat a per-route generation check.
            // This event fires on an MCP server background thread. The step is POSTED, not invoked
            // (task cd0c3383, kept when 5e1dea4c's router arrived): a synchronous Invoke made the
            // register_terminal request wait for a UI thread that is busy right after startup, when
            // most terminals register (measured 2026-12-11: 11.7 s for the first one). The router runs
            // snapshot, resolve and commit together whenever the step runs, so deferring it keeps
            // 5e1dea4c's guarantee; posts run in order. PostRegistrationStep catches and logs what the
            // step throws (the synchronous Invoke used to hand that back to the broker's RaiseSafe)
            // and logs a step it cannot post.
            TerminalRegistrationRouter.Route(
                step => PostRegistrationStep(e.Name, step),
                () => _gridManager.GetAllTerminalDocuments(),
                d => new PaneIdentity(d.DocId, d.OriginalAgentName, d.CustomTitle, d.LaunchNonce),
                e.Name, e.DocId, e.LaunchNonce,
                (binding, targetDoc) => CommitRegistrationBinding(e, binding, targetDoc));

            // Auto-seed activity data for new terminal so Activity Panel shows it immediately.
            // Through the broker's bounded registration-write path (task cd0c3383), not a direct
            // UpdateActivity: that waits up to the write gate's 10s default on the register_terminal
            // request thread, behind a code-graph chunk right after startup. Now it waits at most
            // ConnectedActivitySeedBudgetMs, then lands in the background in registration order.
            _mcpServer?.Broker?.SeedConnectedActivity(e.Name);

            _debugLogService?.Info("MainForm", $"Terminal registered: {e.Name}, seeded initial activity");
        }

        /// <summary>
        /// Posts a registration's binding step to the UI thread (task cd0c3383). An exception in the step is
        /// logged, not left to the WinForms ThreadException dialog: posted work has no caller to rethrow to.
        /// A step that cannot be posted (no handle yet, or the form is closing) is logged by name; the
        /// terminal's next registration binds it.
        /// </summary>
        private void PostRegistrationStep(string name, Action step)
        {
            void Run()
            {
                try
                {
                    step();
                }
#pragma warning disable CA1031 // Posted UI work: any failure is logged; the terminal still works over its channel or inbox.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _debugLogService?.Error("MainForm", $"Registration binding for '{name}' failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            try
            {
                if (!IsDisposed && !Disposing && IsHandleCreated)
                {
                    BeginInvoke(new Action(Run));
                    return;
                }
            }
            catch (InvalidOperationException)
            {
                // The handle went away between the check and the post; logged below.
            }

            _debugLogService?.Warning("MainForm", $"Registration binding for '{name}' not posted: the window is not ready or is closing. Its next registration binds it.");
        }

        /// <summary>
        /// Logs a registration's binding and, when it bound a pane, commits it: routing maps, tab
        /// title, identity. Runs on the UI thread inside the same step that resolved the binding
        /// (<see cref="TerminalRegistrationRouter"/>), so the pane cannot have changed launch since.
        /// </summary>
        private void CommitRegistrationBinding(TerminalInfo e, PaneBinding binding, TerminalDocument targetDoc)
        {
            switch (binding.Route)
            {
                case PaneBindingRoute.None:
                    _debugLogService?.Info("MainForm", $"Terminal '{e.Name}' (id={e.Id}, docId={e.DocId}) could not be mapped to any TerminalDocument — channel/inbox delivery still works.");
                    break;
                case PaneBindingRoute.CollisionReResolved:
                case PaneBindingRoute.CollisionUnbound:
                    _debugLogService?.Info("MainForm", $"Registration collision: '{e.Name}' (id={e.Id}, docId={e.DocId}) first resolved to a document already bound to '{binding.BoundIdentity}' without proving it launched there. Refusing to clobber it; re-resolved to {(targetDoc == null ? "nothing" : $"docId={targetDoc.DocId}")}.");
                    if (targetDoc == null)
                        _debugLogService?.Warning("MainForm", $"No document matches '{e.Name}' — skipping tab/identity update to avoid clobbering another terminal.");
                    break;
                case PaneBindingRoute.NonceDenied:
                    // Log only WHETHER a nonce was presented — never the value (it's a live secret).
                    _debugLogService?.Warning("MainForm", $"Placeholder adoption DENIED (nonce mismatch): registration '{e.Name}' (id={e.Id}, docId={e.DocId}, noncePresented={!string.IsNullOrEmpty(e.LaunchNonce)}) does not prove origin for an unclaimed doc. Refusing to promote it onto this placeholder.");
                    break;
                case PaneBindingRoute.ProvenOwnLaunch:
                    if (binding.BoundIdentity != null && !binding.BoundIdentity.Equals(e.Name, StringComparison.OrdinalIgnoreCase))
                        _debugLogService?.Info("MainForm", $"Registration '{e.Name}' proved it launched in docId={e.DocId} (nonce match); it replaces that pane's previous identity '{binding.BoundIdentity}' (restored title or earlier launch). task 19a26090");
                    break;
            }

            if (targetDoc == null) return;

            // No stale-launch re-check here any more (19a26090 had one for the proven route): the
            // binding was resolved against the pane's CURRENT nonce in this same UI-thread step, so a
            // registration proven against an ended launch no longer resolves as proven at all.
            lock (_terminalDocMapLock)
            {
                _terminalDocMap[e.Id] = targetDoc;
                // Maintain reverse lookup: agent name → terminal document
                if (!string.IsNullOrEmpty(e.Name))
                    _agentNameToTerminalDoc[e.Name] = targetDoc;
            }

            if (!string.IsNullOrEmpty(e.Name))
                targetDoc.CustomTitle = e.Name;  // Display the Claude name in the tab
            // Broker-confirmed registration is an authoritative identity source for
            // OnBrokerTaskActiveChanged filtering and statusline lookup. A registration that
            // PROVED it is this pane's own process (docId + nonce, task 19a26090) replaces
            // whatever identity the pane carried — a restored title or an earlier launch.
            // Anything weaker only promotes first-wins (cycle-7 codex-adversary HIGH fix), and
            // neither the "Unassigned" placeholder nor an empty name replaces a real identity.
            if (binding.Route == PaneBindingRoute.ProvenOwnLaunch && !string.IsNullOrEmpty(e.Name) && !TerminalRegistrationBinder.IsUnassigned(e.Name))
                targetDoc.AdoptLaunchIdentity(e.Name);
            else
                targetDoc.PromoteOriginalAgentName(e.Name);
            targetDoc.UpdateStatusBar();     // Update the terminal banner with name, avatar, and task
        }

        /// <summary>
        /// ORACLE BOOTSTRAP: when Oracle's native messaging credentials arrive, send it the digest
        /// processing message (ticket 0ff1b520, item 15). The only trigger since item 16 removed the
        /// channel-port one from <see cref="OnMcpTerminalRegistered"/>: MT no longer launches with the
        /// channel flag, so a channel port is no longer a sign that Oracle can be reached.
        /// Once per app session (<see cref="OracleBootstrapGate"/>) to avoid duplicate digest tasks on
        /// crash restarts. Raised on the REST thread that handled <c>POST /api/messaging/credentials</c>;
        /// the bootstrap is fire-and-forget and touches no UI.
        /// </summary>
        private void OnMessagingCredentialsStored(object sender, string terminalName)
        {
            if (!_oracleBootstrap.TryClaim(terminalName)) return;
            _ = SendOracleBootstrapAsync(terminalName);
        }

        /// <summary>
        /// Send Oracle its bootstrap message once its native messaging ingress is known.
        /// Oracle processes the daily digest and creates suggestion tasks.
        /// </summary>
        /// <param name="registeredName">
        /// The name Oracle actually registered under. The caller's gate matches it against
        /// <see cref="OracleService.OracleName"/> case-INsensitively, so this, not the canonical
        /// constant, is the name to address: it is the exact key the credentials were stored under.
        /// </param>
        private async Task SendOracleBootstrapAsync(string registeredName)
        {
            try
            {
                // Small delay to let Oracle's session fully initialize
                await Task.Delay(3000);

                string bootstrapMessage = "You just started up with MultiTerminal. " +
                    "Run the /daily-intel skill to process the digest pipeline. Do NOT call get_daily_digest directly — you MUST use /daily-intel. " +
                    "Then let the Owner know you're online and ready.";

                // Native only (null port). No MT terminal authorizes the channel since item 16, so a
                // channel "delivery" could be accepted and never reach the session.
                bool delivered = await DeliverToSessionAsync(registeredName, null, "System", bootstrapMessage);
                if (delivered)
                {
                    _debugLogService?.Info("MainForm", "Oracle bootstrap message delivered");
                }
                else
                {
                    // Undelivered, so Oracle's next credential post (a restart or /clear) may try again.
                    _oracleBootstrap.Release();
                    _debugLogService?.Warning("MainForm", "Oracle bootstrap message delivery failed");
                }
            }
            catch (Exception ex)
            {
                _oracleBootstrap.Release();
                _debugLogService?.Error("MainForm", $"Oracle bootstrap failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Closes the terminal pane with this DocId for close_helper (task 7f389704), on the UI thread.
        /// Authorization happened in SpawnController; this only closes. <c>Close()</c> is what the tab's
        /// ✕ and its "Close" menu item do, so OnDockContentRemoved runs the same teardown: unregister,
        /// drop from the doc map, kill the process tree. Searches <c>Contents</c>, not <c>Documents</c>,
        /// because Documents leaves out a floated terminal and a floated helper must still be closable.
        /// Returns whether a pane with that DocId was open; throws if it was open but is not out of the
        /// dock and disposed afterwards, so close_helper never reports a close that did not happen.
        /// </summary>
        private async Task<bool> OnSpawnedPaneCloseRequested(string docId)
        {
            bool found = false;
            await Task.Run(() =>
            {
                Invoke(new Action(() =>
                {
                    var doc = _dockPanel.Contents.OfType<TerminalDocument>()
                        .FirstOrDefault(d => string.Equals(d.DocId, docId, StringComparison.Ordinal));
                    if (doc == null || doc.IsDisposed)
                        return;

                    found = true;
                    _debugLogService?.Info("MainForm", $"close_helper: closing pane docId={docId} name='{doc.CustomTitle}' (task 7f389704)");

                    // BEFORE Close (task 7d20e94c): the launch ends close_helper, and the pane_closed
                    // that Close raises through OnDockContentRemoved finds no open launch left.
                    _paneLaunches?.OnHelperClosedBySpawner(docId);

                    // Item 8: a close_helper close never asks about the closed pane's own helpers.
                    _panesClosedByMt.Add(docId);
                    try
                    {
                        doc.Close();
                    }
                    finally
                    {
                        _panesClosedByMt.Remove(docId);
                    }

                    // Pipeline Run 1 (Codex adversary): do not report "closed" on the strength of Close()
                    // alone. OnDockContentRemoved only QUEUES the Dispose that kills the process tree, so
                    // do it here, synchronously; Dispose is idempotent and the queued one re-checks
                    // IsDisposed. Then require the teardown to be visible: out of the dock and disposed.
                    // Anything else throws, which the controller reports as a 500, not a success.
                    if (!doc.IsDisposed)
                        doc.Dispose();

                    if (doc.DockPanel != null || !doc.IsDisposed)
                        throw new InvalidOperationException($"Pane {docId} did not close (still docked: {doc.DockPanel != null}, disposed: {doc.IsDisposed}).");
                }));
            });
            return found;
        }

        /// <summary>
        /// The "Max helpers at once" limit for a spawn into <paramref name="projectId"/> (null: no project).
        /// The one place the limit is read (ticket 6294c8d9).
        /// </summary>
        private int ResolveHelperLimit(string projectId)
        {
            // Read from the project row, not the Project passed in: OnSpawnRequested's project comes from
            // DiscoverProject (the folder's project.json), which does not carry this setting.
            int? projectValue = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(projectId))
                    projectValue = _sharedProjectDatabase?.GetRichProject(projectId)?.MaxHelpers;
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("HelperLimit", $"Project '{projectId}': reading Max helpers at once failed, using the global setting: {ex.Message}");
            }

            int global = _settings?.GetMaxHelpersAtOnce() ?? MaxHelpersSetting.Default;
            return MaxHelpersSetting.Effective(projectValue, global);
        }

        /// <summary>
        /// The refusal for a spawn when the project (or, with no project, this spawner) already has its
        /// limit of helpers open, or null. UI thread only: it must run in the same UI-thread call that
        /// creates the pane, so no other spawn can create one between the count and the creation.
        /// </summary>
        private string CheckHelperLimit(string limitProjectId, string limitProjectName, string spawnerName)
        {
            // A pane counts against the project it was LIMITED under (a helper in a subfolder or task
            // worktree has no launch project but a limit project), else its launch project.
            // Contents, not Documents: Documents leaves out a pane floated into its own window (ticket 00166111).
            // A terminal the Owner started from the phone is not an agent's helper for this count.
            var panes = _dockPanel.Contents.OfType<TerminalDocument>()
                .Where(d => !d.IsDisposed)
                .Select(d => new HelperLimitPolicy.OpenPane(d.LaunchedAsHelper && !d.StartedFromPhone, d.IsTerminalStarted, d.HelperLimitProjectId ?? d.LaunchProjectId, d.LaunchSpawnerName));
            int open = HelperLimitPolicy.CountOpenHelpers(panes, limitProjectId, spawnerName);
            int limit = ResolveHelperLimit(limitProjectId);
            return HelperLimitPolicy.RefusalOrNull(open, limit, limitProjectName ?? limitProjectId);
        }

        /// <summary>
        /// The registered projects' folders (path and source path) for <see cref="HelperLimitPolicy.FindLimitProject"/>.
        /// A database read, so called off the UI thread before the spawn's Invoke. Never throws: a failed read
        /// gives no folders, and a spawn outside a project.json folder then counts as no project.
        /// </summary>
        private List<HelperLimitPolicy.RegisteredProject> ReadHelperLimitProjects()
        {
            var result = new List<HelperLimitPolicy.RegisteredProject>();
            try
            {
                foreach (var p in _sharedProjectDatabase?.GetAllRichProjects() ?? new List<Models.Project>())
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Id))
                        continue;
                    if (!string.IsNullOrWhiteSpace(p.Path))
                        result.Add(new HelperLimitPolicy.RegisteredProject(p.Id, p.Name, p.Path));
                    if (!string.IsNullOrWhiteSpace(p.SourcePath))
                        result.Add(new HelperLimitPolicy.RegisteredProject(p.Id, p.Name, p.SourcePath));
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("HelperLimit", $"Reading the registered projects failed; a spawn outside a project folder counts as no project: {ex.Message}");
            }

            return result;
        }

        /// <summary>
        /// Callback for spawning new teammate terminals via MCP tool.
        /// </summary>
        private async Task<(bool success, string docId, string error, string terminalName)> OnSpawnRequested(
            string agentName,
            string agentType,
            string workingDir,
            string initialPrompt,
            string spawnerName,
            string spawnerDocId,
            string requestedModel,
            string helperWorktreePath,
            bool fromPhone)
        {
            try
            {
                _debugLogService?.Info("MainForm", $"Spawn requested: {agentName} ({agentType}) in {workingDir}{(helperWorktreePath == null ? string.Empty : $", worktree {helperWorktreePath}")}");

                // A model name from the spawner goes onto a command line (ticket b0d2f090): refuse an invalid one
                // before anything is created, whatever route the request came by.
                {
                    string askedModel = ClaudeModelLaunchPolicy.Normalize(requestedModel);
                    if (askedModel != null && !ClaudeModelLaunchPolicy.IsDefaultToken(askedModel) && !ClaudeModelLaunchPolicy.IsValidModelName(askedModel))
                        return (false, null, "model is not a valid model name (letters, digits, dots and hyphens, with an optional [1m] suffix). No pane was created.", null);
                }

                // Oracle is always-on — reject spawn requests, it's managed by OracleService
                if (agentName.Equals(OracleService.OracleName, StringComparison.OrdinalIgnoreCase))
                    return (false, null, "Oracle is always-on and managed by OracleService. Send messages directly.", null);

                // Names the broker deliberately lets several panes SHARE cannot be a helper's identity
                // (pipeline Run 2, debugger): "Unassigned" is exempt from uniqueness, and "Agent …" is
                // the temporary-subagent shape. Everything below keys liveness and the first-question
                // trigger on the NAME, so a shared one could read another pane's evidence.
                if (agentName.Equals("Unassigned", StringComparison.OrdinalIgnoreCase) || IsTemporaryAgent(agentName))
                    return (false, null, $"'{agentName}' cannot be a helper's name: it is a shared/temporary identity. Choose a distinct name.", null);

                // Default working directory if not provided. Resolved here rather than inside the UI
                // lambda so it can be validated before anything is created.
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    workingDir = System.IO.Path.Combine(
                        System.IO.Directory.GetParent(System.IO.Directory.GetCurrentDirectory())?.FullName ?? "",
                        "Deploy");
                }

                // cwd validation (pipeline Run 1, Codex security + adversary). The deleted
                // TerminalSpawner required an absolute, local, existing directory before Process.Start;
                // routing through the builder with an EXPLICIT cwd bypasses ResolveWorkingDirectory's
                // own check, so without this a relative, missing or UNC path reaches
                // BuildForcedStatuslineFlag (which probes <cwd>\.claude\settings.local.json) and the
                // launch, and the caller gets a generic failure instead of the reason. Same rule as
                // the builder, same helper.
                if (!Services.LaunchCommandBuilder.IsUsableProjectPath(workingDir))
                    return (false, null, $"workingDir must be an absolute, local (non-UNC), existing directory: '{workingDir}'", null);

                _debugLogService.Info("MainForm", $"Spawning teammate: {agentName} ({agentType})");

                // What AddNewTerminal ACTUALLY created (pipeline Run 1, debugger HIGH). The broker keeps
                // every name it has launched for the whole session, so the second spawn of any name is
                // refused by the name gate; with atomicIdentityUniqueness that refusal becomes a
                // deterministic "-2" suffix under the broker lock instead of a silent pool placeholder.
                // Everything below — liveness, prompt delivery, the name reported back — keys on the
                // resolved identity, never on the requested one.
                //
                // There is deliberately NO TerminalRegistered wait any more. MT's own pre-registration
                // raises that event synchronously INSIDE AddNewTerminal, before the shell starts, so a
                // wait keyed on the requested name either completed trivially (the pane exists) or —
                // when the name had been suffixed — never matched and reported a misleading timeout.
                // The return value is the proof the pane exists; what it does NOT prove is that the
                // helper booted, and the response says so (ready:false).
                string resolvedName = null;
                string resolvedDocId = null;

                // Spawn terminal on UI thread. A builder bootstrap failure is captured here and
                // returned as the spawn's error — never a MessageBox on an API path.
                string bootstrapError = null;

                // Set when the helper's Claude profile cannot be honoured (ticket c8ee0eec). Returned as
                // the spawn's error, like bootstrapError: the spawner is told, and no pane is left behind.
                string profileRefusal = null;

                // Set when the project already has its limit of helpers open (ticket 6294c8d9).
                string limitRefusal = null;
                await Task.Run(() =>
                {
                    // Read off the UI thread: the limit project for a folder with no project.json.
                    var limitProjects = ReadHelperLimitProjects();

                    Invoke(new Action(() =>
                    {
                        // Route through LaunchCommandBuilder like every other launch path (task
                        // 77d1182f). The old hardcoded "claude --dangerously-skip-permissions" had
                        // neither --plugin-dir nor the channel flag, so a spawned terminal booted as
                        // a bare Claude session: no SessionStart hook, no identity, no channel, and
                        // invisible to the MT roster. The builder is what every docked terminal uses.
                        var kind = Models.TerminalKindHelper.ParseOrDefault(agentType);

                        // Project context is recovered from the cwd. It only enriches the launch
                        // (projectId env var, gateway profile, MCP config sync); a missing or
                        // malformed .claude/project.json must not block a spawn.
                        Models.Project project = null;
                        try
                        {
                            project = _projectService?.DiscoverProject(workingDir);
                        }
                        catch (Exception ex)
                        {
                            _debugLogService?.Warning("MainForm", $"Spawn: project discovery failed for '{workingDir}', launching without project context: {ex.Message}");
                        }

                        // Max helpers at once (ticket 6294c8d9), before anything is created or registered.
                        // The count and AddNewTerminal below run in this ONE UI-thread call, and every pane is
                        // created on the UI thread, so two spawns arriving together are serialised here: the
                        // second one counts the first one's pane (already started, so IsTerminalStarted).
                        // The LIMIT project is decided apart from the launch project: DiscoverProject reads only
                        // this folder's project.json, so a helper sent into a project subfolder or a task
                        // worktree would otherwise count as "no project" and escape the project's limit. The
                        // pane is still launched with `project` (model, worktree and role follow it).
                        string limitProjectId = project?.Id, limitProjectName = project?.Name;
                        if (string.IsNullOrWhiteSpace(limitProjectId))
                        {
                            var owner = HelperLimitPolicy.FindLimitProject(workingDir, limitProjects);
                            limitProjectId = owner?.Id;
                            limitProjectName = owner?.Name;
                        }

                        // The limit is on agents: the Owner's own phone starts are not refused (ticket 00166111).
                        if (!fromPhone)
                            limitRefusal = CheckHelperLimit(limitProjectId, limitProjectName, spawnerName);
                        if (limitRefusal != null)
                            return;

                        // The cwd is passed EXPLICITLY. BuildFlags reads the cwd's
                        // .claude/settings.local.json to merge the project's hooks/deny before it
                        // decides whether dropping the LOCAL settings source is safe; computed
                        // against the project-resolved default instead, a spawn into a project dir
                        // would run under --dangerously-skip-permissions with that project's local
                        // hooks/deny silently stripped (the fail-closed case BuildForcedStatuslineFlag
                        // documents).
                        var spawnModel = DecideLaunchClaudeModel(ClaudeModelRole.Helper, project?.Id, workingDir, requestedModel, $"helper '{agentName}'");
                        var launchCmd = WithLaunchExtraArgs(
                            Services.LaunchCommandBuilder.BuildCommand(kind, project, workingDirectory: workingDir, model: spawnModel.Model),
                            kind, project?.Id, workingDir, agentName, $"helper '{agentName}'", attended: false);
                        if (!string.IsNullOrEmpty(launchCmd.BootstrapError))
                        {
                            // Not HandleBootstrapErrorIfAny: that shows a modal MessageBox, which
                            // would block an API-driven spawn until a human clicks. The caller has
                            // an error channel; use it.
                            bootstrapError = launchCmd.BootstrapError;
                            return;
                        }

                        // Claude profile (ticket c8ee0eec), decided before anything is created or synced.
                        // A folder that belongs to a project takes that project's profile, read from the
                        // database; a folder no project owns takes the SPAWNER's profile, so a helper
                        // sent to a scratch folder stays on the account its spawner works under.
                        string helperLabel = $"helper '{agentName}' in '{workingDir}'";
                        string spawnerProfileName = FindSpawnerClaudeProfileName(spawnerDocId, spawnerName, out string spawnerRefusal);
                        if (spawnerRefusal != null)
                        {
                            profileRefusal = spawnerRefusal;
                            return;
                        }

                        // Nobody watches a helper start, so a profile that has never run Claude refuses
                        // it (item 20) instead of leaving it on a sign-in prompt.
                        var profileDecision = DecideLaunchClaudeProfile(null, workingDir, helperLabel, spawnerProfileName, unattended: true);
                        if (!profileDecision.CanLaunch)
                        {
                            profileRefusal = profileDecision.Refusal;
                            return;
                        }

                        string gatewayProfile = ResolveGatewayProfile(project);

                        // Same guard as OnStartScreenProjectLaunched: only sync project-scoped MCP
                        // config when the cwd is a real project root, never the user-profile fallback.
                        if (Services.LaunchCommandBuilder.IsDistinctProjectRoot(project, workingDir))
                        {
                            try
                            {
                                _mcpConfigService?.EnsureMcpConfigsForProjectWithGateway(project.Id, workingDir, project.Name);
                            }
                            catch (Exception ex)
                            {
                                _debugLogService?.Error("MainForm", $"Spawn: MCP config sync failed: {ex.Message}");
                            }
                        }
                        else
                        {
                            _debugLogService?.Warning("MainForm", $"Spawn: MCP config sync skipped — '{workingDir}' is not a registered project root.");
                        }

                        _debugLogService?.Info("MainForm", $"Spawning {agentName} ({kind}) with fresh session in '{workingDir}'");

                        // atomicIdentityUniqueness: a held name is suffixed under the broker lock rather
                        // than refused into a pool placeholder; the tuple is what was ACTUALLY made.
                        (resolvedName, resolvedDocId) = AddNewTerminal(
                            workingDirectory: workingDir,
                            fontSize: null,
                            forceTabMode: false,
                            identityName: agentName,
                            autoRunCommand: launchCmd.AutoRunCommand,
                            spawnerName: spawnerName,
                            projectId: project?.Id,
                            gatewayProfile: gatewayProfile,
                            atomicIdentityUniqueness: true,
                            inheritedClaudeProfileName: spawnerProfileName,
                            onClaudeProfileRefused: refusal => profileRefusal = refusal,
                            launchKind: Services.PaneLaunchKind.From(kind),
                            yieldFocusToTyping: true,
                            subagentModel: kind == Models.TerminalKind.ClaudeCode ? spawnModel.SubagentModel : null,
                            helperWorktreePath: helperWorktreePath);

                        if (fromPhone && !string.IsNullOrEmpty(resolvedDocId))
                        {
                            var phoneDoc = _dockPanel.Contents.OfType<TerminalDocument>().FirstOrDefault(d => d.DocId == resolvedDocId);
                            if (phoneDoc != null)
                                phoneDoc.StartedFromPhone = true;
                        }

                        // Record the limit project on the new pane (ticket 6294c8d9) in this same UI-thread
                        // call, so the next spawn's count sees it. Only when it differs from the launch project.
                        if (!string.IsNullOrEmpty(resolvedDocId) && !string.IsNullOrWhiteSpace(limitProjectId)
                            && !string.Equals(limitProjectId, project?.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            var limitDoc = _gridManager.GetAllTerminalDocuments().FirstOrDefault(d => d.DocId == resolvedDocId);
                            if (limitDoc != null)
                                limitDoc.HelperLimitProjectId = limitProjectId;
                        }

                        // Task 7d20e94c: the helper's launch row points at the launch its PROVEN spawner
                        // pane is running (spawnerDocId comes from the caller's launch nonce, never from
                        // the typed spawnerName). Not for a pool placeholder, which is reported as a
                        // failed spawn below. The helper's LaunchBegan already fired inside
                        // AddNewTerminal; LinkSpawner also copes with it arriving later.
                        if (!string.IsNullOrEmpty(resolvedDocId) && !string.IsNullOrEmpty(spawnerDocId)
                            && HelperResume.IsHelperName(agentName, resolvedName))
                        {
                            _paneLaunches?.LinkSpawner(resolvedDocId, spawnerDocId);
                        }
                    }));
                });

                if (limitRefusal != null)
                {
                    _debugLogService?.Info("MainForm", $"Spawn of '{agentName}' refused at the helper limit: {limitRefusal}");
                    return (false, null, limitRefusal, null);
                }

                if (bootstrapError != null)
                    return (false, null, $"Launch command could not be built: {bootstrapError}", null);

                if (profileRefusal != null)
                    return (false, null, profileRefusal, null);

                if (string.IsNullOrEmpty(resolvedDocId))
                    return (false, null, "Terminal document was not created (see the MainForm debug log).", null);

                if (!HelperResume.IsHelperName(agentName, resolvedName))
                {
                    // Both the requested name and its suffixed candidates were refused, so the pane came
                    // up as a pool placeholder. Say so — with the pane's actual name — rather than let
                    // a timeout describe it. Effectively unreachable with atomic uniqueness; kept loud
                    // because the alternative is an orphan nobody can address.
                    string placeholder = string.IsNullOrEmpty(resolvedName) ? "(unnamed)" : resolvedName;
                    _debugLogService?.Warning("MainForm", $"Spawn: the name '{agentName}' was refused; pane '{placeholder}' (DocId {resolvedDocId}) exists as a placeholder. Initial prompt NOT delivered ({(initialPrompt ?? string.Empty).Length} chars).");
                    return (false, resolvedDocId, $"The name '{agentName}' was refused by the broker; a placeholder pane '{placeholder}' was created instead. Address it by that name or close it.", resolvedName);
                }

                if (!string.Equals(resolvedName, agentName, StringComparison.OrdinalIgnoreCase))
                    _debugLogService?.Info("MainForm", $"Spawn: '{agentName}' was already held on this MultiTerminal; helper registered as '{resolvedName}'.");

                _debugLogService.Info("MainForm", $"Terminal spawned for {resolvedName} (DocId: {resolvedDocId}) — pane created; helper not yet booted.");

                // Auto-initialization is handled by OnClaudeCodeDetected when Claude Code's
                // banner appears in output. That handler uses atomic TypeInput (character-by-character
                // via xterm.js) which is reliable and avoids the double-injection bug caused by
                // the old InjectInputAsync retry loop. No injection needed here.

                // The helper's job, if the caller supplied one, is delivered separately and later
                // (task 77d1182f). It used to be accepted and dropped: the parameter was in this
                // signature and never read, so a spawner had to drive the terminal afterwards via
                // /api/terminals/{name}/submit, which chunks and was observed truncating a command.
                // Keyed on the RESOLVED name and the document we just created, not on the request.
                if (!string.IsNullOrWhiteSpace(initialPrompt))
                {
                    QueueInitialPromptDelivery(resolvedName, resolvedDocId, initialPrompt, spawnerName, workingDir);
                }

                return (true, resolvedDocId, null, resolvedName);
            }
            catch (Exception ex)
            {
                _debugLogService.Error("MainForm", $"Spawn failed: {ex.Message}");
                return (false, null, $"Exception during spawn: {ex.Message}", null);
            }
        }

        /// <summary>
        /// Holds a spawned helper's initial prompt until the helper COLLECTS it (task 8b270b37, Owner
        /// decision 2026-09-16), and reports a job nobody collected.
        ///
        /// <para>WHY PULL — both push paths lost jobs silently. Typed, the trailing CR could become a
        /// newline in the composer and leave the job unsent. Sent over the channel, a message that went
        /// out before Claude Code had started listening for channel messages was dropped: live, Lv1x2's job
        /// went 41ms early and vanished while the channel server answered 200 "delivered" (that 200 only
        /// means the frame was written to stdout). A helper asking for its job is ready by definition.</para>
        ///
        /// <para>HOW — the job goes into <see cref="SpawnJobStore"/> keyed by docId. The helper's
        /// SessionStart hook tells it to call <c>get_my_spawn_job</c>, which POSTs
        /// <c>/api/spawn/job/{docId}/collect</c>. Line breaks are kept: nothing is typed.</para>
        ///
        /// <para>GIVE-UP — not collected within 120s: the SPAWNER gets a <c>spawn_failed</c> INBOX message
        /// (copied to the Owner when the spawner is not a live terminal). This covers every way the job can
        /// fail to arrive, including a helper that never boots and a helper whose first turn never starts,
        /// because in every one of those cases nobody collects it. A collection after the report still
        /// works and is logged as late.</para>
        /// </summary>
        private void QueueInitialPromptDelivery(string agentName, string docId, string initialPrompt, string spawnerName, string workingDir)
        {
            const int giveUpMs = 120_000;
            string job = initialPrompt.Trim();
            var jobs = _mcpServer.SpawnService.Jobs;

            if (!jobs.TryAdd(docId, agentName, spawnerName, job))
            {
                // A docId names one pane, so this is a bug in the caller, not a helper failure. Report it
                // anyway: the spawner was told the job travels with the spawn, and it will not.
                ReportUndeliveredSpawnJob(
                    agentName,
                    job.Length,
                    spawnerName,
                    workingDir,
                    $"MT could not store it (DocId '{docId}' already has a job, or the DocId is blank)",
                    "Nothing was sent to the helper.");
                return;
            }

            // An ATTEMPT, not an outcome. The receipt is the "collected" line logged by the Collected
            // subscriber; until that appears, nothing has reached the helper.
            _debugLogService?.Info("MainForm", $"Holding initial prompt for {agentName} (DocId {docId}, {job.Length} chars) until the helper collects it — outcome to follow.");

            _ = Task.Delay(giveUpMs).ContinueWith(
                _ =>
                {
                    if (!jobs.TryClaimGiveUpReport(docId))
                        return;

                    ReportUndeliveredSpawnJob(
                        agentName,
                        job.Length,
                        spawnerName,
                        workingDir,
                        $"the helper did not collect it within {giveUpMs / 1000}s (it never booted, its plugin did not load, or its first turn never started)",
                        "Nothing has reached the helper. Look at its pane before acting: if it is now working, it collected the job late and MT's log will say so.");
                },
                TaskScheduler.Default);
        }

        /// <summary>
        /// Logs the receipt for a collected spawn job. Subscribed once to <see cref="SpawnJobStore.Collected"/>.
        /// </summary>
        private void OnSpawnJobCollected(object sender, PendingSpawnJob entry)
        {
            double seconds = ((entry.CollectedUtc ?? DateTime.UtcNow) - entry.CreatedUtc).TotalSeconds;
            if (entry.GiveUpReported)
            {
                _debugLogService?.Warning("MainForm", $"Initial prompt for {entry.AgentName} was collected LATE, {seconds:F1}s after the spawn and after spawn_failed was already sent to {entry.SpawnerName}. The helper has its job; that report is now wrong.");
                return;
            }

            _debugLogService?.Info("MainForm", $"Initial prompt for {entry.AgentName} was collected by the helper {seconds:F1}s after the spawn ({entry.JobLength} chars).");
        }

        /// <summary>
        /// The failure REPORT for a spawn job that did not reach its helper. The disposition is a parameter
        /// because what the recipient should DO differs by failure.
        /// </summary>
        private void ReportUndeliveredSpawnJob(string agentName, int jobLength, string spawnerName, string workingDir, string reason, string disposition)
        {
            _debugLogService?.Warning("MainForm", $"Initial prompt for {agentName} NOT delivered ({jobLength} chars): {reason}");

            // Loud to the spawner — in the store an AGENT actually reads. Pipeline Run 2 caught the
            // first version writing RecordNotification → notification_events: the attention rail
            // drops an unknown raw type (MapState → Unknown) and get_inbox / the Inbox panel read
            // inbox_messages, which that call never touches — so the promised signal reached nobody.
            // CreateInboxNotification is what get_inbox surfaces. And because spawnerName is
            // caller-supplied and unvalidated (a typo, a stale env, or the phone app's
            // "ClaudeRemote"), a message to a name that is not a live terminal is written a second
            // time to the Owner's inbox so it cannot be lost either way.
            string summary = $"Helper {agentName}'s job ({jobLength} chars) was NOT delivered: {reason}. {disposition} Spawner: {spawnerName}. Working dir: {workingDir}.";
            try
            {
                // The write's result is CHECKED (pipeline Run 3). CreateInboxNotification swallows
                // its own SQLite failure into Success=false; ignoring that is how an earlier version
                // of this block "sent" a message that reached nobody.
                var toSpawner = _mcpServer.Broker.CreateInboxNotification(
                    userId: spawnerName,
                    taskId: null,
                    taskTitle: null,
                    checklistItemIndex: null,
                    checklistItemName: null,
                    type: "spawn_failed",
                    summary: summary,
                    createdBy: "MultiTerminal");
                if (!toSpawner.Success)
                    _debugLogService?.Warning("MainForm", $"spawn_failed inbox write for spawner '{spawnerName}' was REJECTED — that agent will not see that {agentName}'s job was dropped.");

                string owner = _mcpServer.Broker.DefaultInboxRecipient;
                bool spawnerIsLive = _mcpServer.Broker.GetTerminal(spawnerName) != null;
                if (!spawnerIsLive && !string.IsNullOrEmpty(owner) && !string.Equals(owner, spawnerName, StringComparison.OrdinalIgnoreCase))
                {
                    _debugLogService?.Warning("MainForm", $"Spawner '{spawnerName}' is not a live terminal; copying the spawn_failed message for {agentName} to '{owner}'.");
                    var toOwner = _mcpServer.Broker.CreateInboxNotification(
                        userId: owner,
                        taskId: null,
                        taskTitle: null,
                        checklistItemIndex: null,
                        checklistItemName: null,
                        type: "spawn_failed",
                        summary: $"(spawner '{spawnerName}' is not a live terminal) {summary}",
                        createdBy: "MultiTerminal");
                    if (!toOwner.Success)
                        _debugLogService?.Warning("MainForm", $"spawn_failed inbox write for '{owner}' was REJECTED as well — {agentName}'s dropped job is recorded only in this log.");
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("MainForm", $"Could not notify {spawnerName} that {agentName}'s job was not delivered: {ex.Message}");
            }
        }

        /// <summary>
        /// Spawn a headless AgentProcess with piped stdin/stdout.
        /// </summary>
        /// <summary>
        /// Spawn the headless agent that writes missing checklist glosses (task a455e295).
        /// <para>Deliberately NOT routed through <see cref="OnSpawnAgentRequested"/>: that path
        /// registers the agent with the broker so other terminals can message it, and overrides the
        /// working directory to the spawner's active-task worktree. This writer talks to nobody, has
        /// no task of its own, and only ever calls MCP tools, so it wants neither. It is a
        /// short-lived tool user, not a teammate.</para>
        /// <para>Its cwd is the app directory rather than any worktree — the agent edits no files,
        /// so pointing it at a worktree would only give it the chance to be somewhere that gets
        /// pruned mid-run.</para>
        /// </summary>
        private async Task<(bool success, string error)> SpawnGlossWriterAsync(string taskId, string prompt)
        {
            try
            {
                string mcpConfigPath = LaunchCommandBuilder.GetMcpConfigPath();
                if (string.IsNullOrEmpty(mcpConfigPath))
                {
                    // Without MCP the agent cannot call set_checklist_gloss, so it could only burn
                    // tokens and report success. Refuse rather than spawn something useless.
                    return (false, "No MCP config path resolved; the writer would have no way to save a gloss.");
                }

                // The writer spends the tokens of the task's project, so it runs under that project's
                // Claude profile, read from the database (ticket c8ee0eec). A profile this machine
                // cannot honour fails the spawn; the writer never runs on another account instead.
                // No folder is passed: its cwd is the app directory, which belongs to no project.
                const string glossModel = "haiku";
                if (!TryGetHeadlessPermissionMode(_mcpServer?.Broker?.GetTask(taskId)?.ProjectId, null, glossModel, $"gloss writer for task {taskId}", out string glossPermissionMode, out string glossModeRefusal))
                    return (false, glossModeRefusal);
                var glossProfile = DecideLaunchClaudeProfile(
                    _mcpServer?.Broker?.GetTask(taskId)?.ProjectId, null, $"gloss writer for task {taskId}", unattended: true);
                if (!glossProfile.CanLaunch)
                    return (false, glossProfile.Refusal);

                // Nobody holds this agent (unlike OnSpawnAgentRequested, which hands it back to its
                // caller), so it has to dispose ITSELF when the process ends. `pending` exists only
                // so a spawn that throws still cleans up: on success, ownership moves to the
                // ProcessExited handler and pending is nulled to prevent a double dispose of a
                // still-running process.
                AgentProcess pending = null;
                try
                {
                    var agent = new AgentProcess();
                    pending = agent;

                    // Ticket f4992532: the writer runs with --input-format stream-json, so after its
                    // turn it waits on stdin forever. Stop it when the turn ends (the stream's
                    // `result` message), or at the time limit if it hangs. The gate makes the stop
                    // happen once, whichever fires first.
                    var stopGate = new GlossWriterStopGate();

                    void StopWriter(string reason)
                    {
                        if (!stopGate.TryClaimStop()) return;
                        _debugLogService?.Info("GlossBackfill", $"Stopping gloss writer for {taskId}: {reason}.");
                        // Task.Run: the turn-end message arrives on the stdout reader thread, and
                        // StopAsync awaits that same reader task, so it must not run inline there.
                        _ = Task.Run(async () =>
                        {
                            try { await agent.StopAsync(); }
                            catch (Exception ex)
                            {
                                _debugLogService?.Warning("GlossBackfill", $"Stopping gloss writer for {taskId} failed: {ex.Message}");
                            }
                        });
                    }

                    agent.MessageReceived += (_, msg) =>
                    {
                        if (GlossWriterStopGate.IsTurnEnd(msg)) StopWriter("turn ended");
                    };

                    agent.ProcessExited += (_, exitCode) =>
                    {
                        stopGate.TryClaimStop();   // exited on its own or by a stop: the backstop must not touch a disposed agent
                        _debugLogService?.Info("GlossBackfill", $"Gloss writer for {taskId} exited ({exitCode}).");
                        try { agent.Dispose(); } catch { /* teardown is best-effort */ }
                    };

                    // --no-session-persistence: the writer is never resumed, and a saved transcript
                    // was offered as a resumable "(unknown agent)" session at project launch whenever
                    // the app directory lies inside a project (GH #67).
                    await agent.SpawnAsync(
                        prompt: prompt,
                        workingDir: AppDomain.CurrentDomain.BaseDirectory,
                        mcpConfigPath: mcpConfigPath,
                        permissionMode: glossPermissionMode,
                        extraArgs: new[] { "--model", glossModel, "--no-session-persistence" },
                        claudeProfile: glossProfile.Profile);

                    pending = null;   // the exit handler owns it from here

                    // Backstop. No CancellationTokenSource (see CLAUDE.md): after a normal exit the
                    // delay just runs out and finds the gate already claimed.
                    _ = Task.Delay(GlossWriterStopGate.BackstopMs).ContinueWith(
                        _ =>
                        {
                            if (!stopGate.StopClaimed)
                                _debugLogService?.Warning("GlossBackfill", $"Gloss writer for {taskId} still running after {GlossWriterStopGate.BackstopMs / 60000} minutes; treating it as hung.");
                            StopWriter("time limit reached");
                        },
                        TaskScheduler.Default);
                }
                finally
                {
                    pending?.Dispose();
                }

                _debugLogService?.Info("GlossBackfill", $"Gloss writer spawned for task {taskId}.");
                return (true, null);
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("GlossBackfill", $"Gloss writer spawn failed for {taskId}: {ex.Message}");
                return (false, ex.Message);
            }
        }

        private async Task<(bool success, AgentProcess agent, string error)> OnSpawnAgentRequested(
            string agentName,
            string workingDir,
            string initialPrompt,
            string mcpConfigPath,
            string spawnerName,
            string taskDescription,
            string subagentType)
        {
            try
            {
                _debugLogService.Info("MainForm", $"AgentProcess spawn requested: {agentName} by {spawnerName}");

                bool folderNamed = !string.IsNullOrWhiteSpace(workingDir);
                if (!folderNamed)
                {
                    workingDir = Path.Combine(
                        Directory.GetParent(Directory.GetCurrentDirectory())?.FullName ?? "",
                        "Deploy");
                }

                // Phase 1 worktree isolation: route the headless AgentProcess
                // spawn through the same resolver every other spawn site uses.
                // When this identity owns an active task with a materialized
                // worktree, override cwd AND inject MULTITERMINAL_TASK_WORKTREE
                // so MCP tools that read the env var see the right path.
                // Not when the spawner named a folder in another repo (ticket 28d71d14): the
                // task found by name may be an older same-name agent's.
                string taskWorktreePath = ResolveTaskWorktreePath(agentName);
                if (taskWorktreePath != null)
                {
                    var decision = SpawnDirRule.Decide(workingDir, folderNamed, taskWorktreePath,
                        _mcpServer?.Broker?.ResolveTaskRepoRoot(agentName), Directory.Exists);
                    if (decision.TaskInAnotherRepo)
                    {
                        _debugLogService.Info("MainForm",
                            $"AgentProcess spawn: '{agentName}' has active-task worktree '{taskWorktreePath}' outside the repo of '{workingDir}'; starting in '{workingDir}' (ticket 28d71d14)");
                        taskWorktreePath = null;
                    }
                }
                Dictionary<string, string> spawnEnv = null;
                if (taskWorktreePath != null)
                {
                    workingDir = taskWorktreePath;
                    spawnEnv = new Dictionary<string, string>
                    {
                        [WorktreeConfig.TaskWorktreeEnvVar] = taskWorktreePath,
                    };
                }

                // Claude profile (ticket c8ee0eec), for the folder the agent will actually run in (a task
                // worktree belongs to the project at its repo). Same rules as a spawned pane: the
                // project's profile from the database, else the spawner's, else Default; a profile this
                // machine cannot honour fails the spawn before any process exists.
                string headlessSpawnerProfile = FindSpawnerClaudeProfileName(null, spawnerName, out string headlessSpawnerRefusal);
                if (headlessSpawnerRefusal != null)
                    return (false, null, headlessSpawnerRefusal);

                var agentProfile = DecideLaunchClaudeProfile(
                    null, workingDir, $"headless agent '{agentName}' in '{workingDir}'",
                    headlessSpawnerProfile, unattended: true);
                if (!agentProfile.CanLaunch)
                    return (false, null, agentProfile.Refusal);

                var agentModel = DecideLaunchClaudeModel(ClaudeModelRole.Helper, null, workingDir, null, $"headless agent '{agentName}'");
                if (!TryGetHeadlessPermissionMode(null, workingDir, agentModel.Model, $"headless agent '{agentName}'", out string agentPermissionMode, out string agentModeRefusal))
                    return (false, null, agentModeRefusal);
                var agent = new AgentProcess();
                await agent.SpawnAsync(
                    prompt: initialPrompt,
                    workingDir: workingDir,
                    mcpConfigPath: mcpConfigPath,
                    permissionMode: agentPermissionMode,
                    environmentVars: spawnEnv,
                    claudeProfile: agentProfile.Profile,
                    model: agentModel.Model,
                    subagentModel: agentModel.SubagentModel);

                // Register with MessageBroker so other terminals can message this agent.
                //
                // The refusal must NOT be swallowed (task c9285d2a, pipeline Run 1). Gate (4) made a
                // previously-impossible outcome reachable here: when the requested agent name is held
                // by a connected terminal, RegisterTerminal now returns Success=false with a null
                // TerminalId. The old `regResult?.TerminalId ?? agentDocId` turned that refusal into a
                // plausible-looking id the broker had never heard of — the panel appeared, the agent
                // was mapped in _agentProcessMap, and every message addressed to it went nowhere, with
                // nothing logged. That is the same silent-wrong-recipient class this ticket exists to
                // remove, reintroduced one call site over.
                string agentDocId = $"agent-{Guid.NewGuid().ToString("N").Substring(0, 8)}";
                var regResult = _mcpServer?.Broker?.RegisterTerminal(agentName, agentDocId);
                if (regResult == null || !regResult.Success)
                {
                    string reason = regResult?.Error ?? "the message broker is unavailable";
                    _debugLogService?.Error("MainForm", $"Refusing to spawn agent '{agentName}': registration failed — {reason}. Stopping the spawned process rather than mapping it to an id the broker does not know.");

                    // Best-effort teardown: the process is already running, and leaving it orphaned
                    // would be a worse outcome than the registration failure we are reporting.
                    try { await agent.StopAsync(); } catch { /* teardown is best-effort */ }
                    try { agent.Dispose(); } catch { /* teardown is best-effort */ }

                    // The enclosing catch turns this into (false, null, error) for the caller, so the
                    // refusal reaches the requester instead of becoming an unroutable agent panel.
                    throw new InvalidOperationException($"Could not register agent '{agentName}' with the message broker: {reason}");
                }

                string agentTerminalId = regResult.TerminalId;

                // Map the terminal ID to this AgentProcess for message delivery
                lock (_agentProcessMap)
                {
                    _agentProcessMap[agentTerminalId] = agent;
                }

                // Create a dedicated panel for this agent on the UI thread, never on the calling
                // REST thread (GitHub #38: InvokeRequired is false there when this form has no handle).
                RunOnUiThread(
                    () => CreateAgentPanel(agent, agentName, agentTerminalId, spawnerName, taskDescription, subagentType),
                    wait: true);

                // Clean up on exit
                agent.ProcessExited += (s, exitCode) =>
                {
                    lock (_agentProcessMap)
                    {
                        _agentProcessMap.Remove(agentTerminalId);
                    }

                    // Embedded agents are cleaned up via the Stopped handler in CreateAgentPanel.

                    _debugLogService.Info("MainForm", $"AgentProcess {agentName} exited with code {exitCode}");
                };

                _debugLogService.Info("MainForm", $"AgentProcess {agentName} spawned successfully (PID: {agent.ProcessId})");
                return (true, agent, null);
            }
            catch (Exception ex)
            {
                _debugLogService.Error("MainForm", $"AgentProcess spawn failed: {ex.Message}");
                return (false, null, $"AgentProcess spawn failed: {ex.Message}");
            }
        }

        private Task<bool> OnMcpMessageDelivery(string messageId, string recipientId, string sender, string message)
            => DeliverChatMessageAsync(messageId, recipientId, sender, message, allowHold: true);

        /// <param name="allowHold">False when replaying a message held for an agent /clear (ticket f7b472c9).</param>
        private async Task<bool> DeliverChatMessageAsync(string messageId, string recipientId, string sender, string message, bool allowHold)
        {
            _debugLogService?.Trace("MainForm", $"OnMcpMessageDelivery ENTRY: messageId={messageId}, from={sender}, to={recipientId}");
            _debugLogService.Trace("MainForm", $"OnMcpMessageDelivery: messageId={messageId}, from={sender}, to={recipientId}, msg={message.Substring(0, Math.Min(50, message.Length))}...");

            // Check for duplicate - if we've delivered this message recently, skip it
            lock (_deduplicationLock)
            {
                // Clean up old entries first
                var cutoff = DateTime.Now.AddMinutes(-DeduplicationCacheMinutes);
                var expiredKeys = _deliveredMessageCache.Where(kvp => kvp.Value < cutoff).Select(kvp => kvp.Key).ToList();
                foreach (var key in expiredKeys)
                {
                    _deliveredMessageCache.Remove(key);
                }

                // Check if this message was already delivered
                if (_deliveredMessageCache.ContainsKey(messageId))
                {
                    _debugLogService.Info("MainForm", $"DUPLICATE DETECTED! Message {messageId} was already delivered at {_deliveredMessageCache[messageId]:HH:mm:ss.fff}. Skipping.");
                    return true; // Return true to mark as "delivered" (skip retry)
                }
            }

            var recipientTerminal = _mcpServer.Broker.GetTerminal(recipientId);
            string recipientName = recipientTerminal?.Name ?? recipientId;

            // Held while the recipient's agent /clear is on the way (ticket f7b472c9); replayed through this whole
            // path, with its fallbacks, when the hold ends. Not added to the duplicate cache until really delivered.
            if (allowHold && TryHoldForClear(recipientName, sender, () => DeliverChatMessageAsync(messageId, recipientId, sender, message, allowHold: false)))
                return true;

            // ORACLE: Always-on — Oracle's channel delivery is handled by the normal path below.
            // No special spawn logic needed since Oracle starts with MultiTerminal.

            // NATIVE (ticket 0ff1b520, item 4): write straight into the recipient's Claude Code
            // session over its own messaging pipe, ahead of the channel.
            //
            // INERT UNTIL ITS INPUTS EXIST. It returns false immediately unless the SessionStart hook
            // has posted that terminal's ingress credentials, so on any build where the hook half is
            // not deployed this costs one dictionary miss and every message takes the channel exactly
            // as before. That is deliberate: this rides an UNPUBLISHED protocol on the delivery path,
            // so it has to degrade to the existing transport rather than replace it. The channel stays
            // as the fallback until the native path has survived several CLI upgrades — it is not
            // retired here (that is item 7, and only once every consumer is gone).
            //
            // Failure is always "fall through", never "throw": the injector swallows everything,
            // including unexpected exception types, because an unpublished protocol must not be able
            // to take down message delivery for the whole app.
            if (_sessionInjector != null)
            {
                try
                {
                    if (await _sessionInjector.TryInjectAsync(recipientName, sender, message))
                    {
                        _debugLogService.Info("MainForm", $"Native delivery SUCCESS for message {messageId} to {recipientName}");
                        lock (_deduplicationLock)
                        {
                            _deliveredMessageCache[messageId] = DateTime.Now;
                        }
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    // Belt and braces — TryInjectAsync already contains its own failures.
                    _debugLogService.Warning("MainForm", $"Native delivery threw for message {messageId}: {ex.Message}. Falling back to channel.");
                }
            }

            // FALLBACK: Channel delivery — POST to recipient's Claude Code Channel HTTP port.
            // This pushes a <channel> event directly into the Claude Code session (instant, no polling).
            if (recipientTerminal?.ChannelPort != null)
            {
                try
                {
                    bool channelDelivery = await DeliverViaChannel(recipientTerminal.ChannelPort.Value, sender, message, "normal", messageId, recipientName);
                    if (channelDelivery)
                    {
                        _debugLogService.Info("MainForm", $"Channel delivery SUCCESS for message {messageId} to {recipientName} (port {recipientTerminal.ChannelPort})");
                        lock (_deduplicationLock)
                        {
                            _deliveredMessageCache[messageId] = DateTime.Now;
                        }
                        return true;
                    }
                    _debugLogService.Warning("MainForm", $"Channel delivery FAILED for message {messageId}, falling back to inbox file");
                }
                catch (Exception ex)
                {
                    _debugLogService.Warning("MainForm", $"Channel delivery EXCEPTION for message {messageId}: {ex.Message}, falling back to inbox file");
                }

                // GH#7 (ticket 405273fd): a CHANNEL-ENABLED recipient whose channel POST just
                // failed must NOT have this message laundered into "delivered" by the inbox-file
                // fallback below. Returning true here made the broker MarkDelivered, so Tier 3
                // never retried — the message sat in an inbox file nothing surfaces until the
                // (possibly idle-forever) recipient's next hook run. Instead: write the file as a
                // durable belt, but return FALSE so the queue row stays pending and the retry
                // timer re-attempts the channel — recipients typically re-register with a fresh
                // port within seconds of a restart. No-port recipients keep the buffered-true
                // path below: the inbox file IS their delivery mechanism.
                //
                // Scope of the belt's idempotency (pipeline Run 1): WriteMessage dedups by
                // messageId against the CURRENT file contents, so retries can't double-append
                // WHILE THE FILE IS UNCONSUMED. The recipient's hook reads-and-DELETES it
                // (InboxFileWriter.cs:9-13), so a retry after consumption re-creates the entry.
                // Accepted tradeoff — a duplicate is strictly better than the silent loss this
                // ticket exists to fix — but it is a bound, not an impossibility: worst case the
                // recipient sees the message once per retry, and the `id` field added below is
                // what lets a future channel server dedup properly.
                bool belted = InboxFileWriter.WriteMessage(recipientName, messageId, sender, message);
                _debugLogService.Warning("MainForm", $"Message {messageId} to {recipientName}: channel failed, inbox belt {(belted ? "written" : "WRITE FAILED")} — reporting NOT delivered so Tier 3 retries the channel.");
                return false;
            }

            // FALLBACK: File-based delivery (legacy) — write to inbox file. Used when the
            // recipient has no channel port (not launched with --channels).
            // BEST-EFFORT, not confirmed delivery: the [cm] nudge that used to wake an idle
            // non-channel terminal was removed (the Claude Code Channel is the supported live
            // path now), so nothing surfaces this file until that terminal next runs an
            // inbox-reading hook (PostToolUse/Stop/UserPromptSubmit) — which may be never for a
            // truly idle agent. We still persist + dedup it (so it isn't lost outright or
            // double-appended), but log it as BUFFERED rather than SUCCESS so a message that is
            // never surfaced stays visible in the logs instead of masquerading as delivered.
            bool fileDelivery = InboxFileWriter.WriteMessage(recipientName, messageId, sender, message);
            if (fileDelivery)
            {
                // Ticket 587152ca: say WHY it was not delivered natively. A Claude pane with no stored ingress was
                // invisible in the log (Vela-2, 2026-11-30, all day); its MCP server now re-posts the credentials when
                // MT reports none, and register_terminal in that session does it at once.
                bool hasNative = _sessionInjector != null && _mcpServer?.Broker?.MessagingCredentials.Has(recipientName) == true;
                string why = hasNative
                    ? "native delivery failed"
                    : "MT holds no native credentials for it (its MCP server re-posts them on its next tool call; register_terminal in that session does it at once)";
                _debugLogService.Warning("MainForm", $"Message {messageId} to {recipientName} BUFFERED to inbox file: {why}. Best-effort, NOT confirmed surfaced; an idle terminal may not read it until its next hook fires.");
                lock (_deduplicationLock)
                {
                    _deliveredMessageCache[messageId] = DateTime.Now;
                }
                return true;
            }

            // Fallback: queue for terminal injection if file delivery fails
            _debugLogService.Warning("MainForm", $"Inbox file delivery FAILED for message {messageId}, falling back to terminal injection");
            var completionSource = new TaskCompletionSource<bool>();

            // Queue message with completion callback
            lock (_injectionLock)
            {
                _messageQueue.Enqueue((messageId, recipientId, sender, message, completionSource));
                _debugLogService?.Trace("MainForm", $"Message {messageId} queued. Queue size: {_messageQueue.Count}, InProgress: {_injectionInProgress}");
                _debugLogService.Trace("MainForm", $"Message {messageId} queued with completion tracking. Queue size: {_messageQueue.Count}, InProgress: {_injectionInProgress}");
                if (!_injectionInProgress)
                {
                    _injectionInProgress = true;
                    _debugLogService?.Trace("MainForm", $"Starting ProcessNextMessage");
                    _debugLogService.Trace("MainForm", "Starting ProcessNextMessage");
                    ProcessNextMessage();
                }
                else
                {
                    _debugLogService?.Trace("MainForm", $"Injection already in progress, message will wait in queue");
                    _debugLogService.Trace("MainForm", "Injection already in progress, message will wait in queue");
                }
            }

            // Wait for injection to complete (with 10 second timeout to prevent hang)
            var timeoutTask = Task.Delay(10000);
            var completedTask = await Task.WhenAny(completionSource.Task, timeoutTask);

            if (completedTask == timeoutTask)
            {
                _debugLogService.Warning("MainForm", "Message delivery timed out after 10 seconds");
                return false;
            }

            return await completionSource.Task;
        }

        /// <summary>
        /// Shared HttpClient for MainForm's loopback POSTs: MT's own REST API (the janitor push) and,
        /// until stage 2 of ticket 0ff1b520 removes it, channel delivery. Reused across calls to avoid
        /// socket exhaustion (TIME_WAIT buildup from per-request HttpClient instances).
        /// </summary>
        private static readonly System.Net.Http.HttpClient _loopbackHttpClient = new System.Net.Http.HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        /// <summary>
        /// Subscriber for MessageBroker.TaskActiveChanged (AC2). Looks up the
        /// agent's registered terminal, encodes the event as a JSON message,
        /// and posts it to the agent's Claude Code Channel via DeliverViaChannel.
        /// The agent-side auto-cd hook parses the JSON envelope and acts on it.
        ///
        /// <para>Fire-and-forget intentionally: the broker fires the event
        /// synchronously from SetTaskActive and we don't want to block the
        /// caller on an HTTP round-trip. Failures are logged but never
        /// surfaced — a missed event just means the agent won't auto-cd
        /// (manual cd remains an option).</para>
        /// </summary>
        private void OnBrokerTaskActiveChanged(object sender, MCPServer.Services.TaskActiveChangedEventArgs e)
        {
            if (e == null || string.IsNullOrEmpty(e.AgentName)) return;

            try
            {
                // Gate on ANY route, not on ChannelPort: native ingress comes first (0ff1b520 item 9).
                var terminal = _mcpServer?.Broker?.GetTerminal(e.AgentName);
                if (terminal == null || !HasSessionRoute(terminal.Name, terminal.ChannelPort))
                {
                    _debugLogService.Trace("MainForm",
                        $"TaskActiveChanged for '{e.AgentName}' but agent has no native ingress or channel port — skipping push (agent will pick up the new task on next spawn).");
                    return;
                }

                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "task_active_changed",
                    agentName = e.AgentName,
                    oldTaskId = e.OldTaskId,
                    oldWorktree = e.OldWorktreePath,
                    newTaskId = e.NewTaskId,
                    newWorktree = e.NewWorktreePath,
                });

                int? port = terminal.ChannelPort;
                string termName = terminal.Name;
                _ = Task.Run(async () =>
                {
                    bool ok = await DeliverToSessionAsync(termName, port, "MultiTerminal", payload).ConfigureAwait(false);
                    if (!ok)
                    {
                        _debugLogService.Warning("MainForm",
                            $"task_active_changed push failed for '{e.AgentName}' (native and channel port {port?.ToString() ?? "none"}).");
                    }
                });
            }
            catch (Exception ex)
            {
                _debugLogService.Warning("MainForm",
                    $"OnBrokerTaskActiveChanged threw for '{e?.AgentName}': {ex.Message}");
            }
        }

        /// <summary>
        /// Subscriber for MessageBroker.WorktreePruning (task db4b18c6).
        /// Broadcasts a <c>{type:"worktree_pruning",...}</c> envelope to every
        /// connected terminal's Claude Code Channel so any agent with cwd
        /// inside the worktree can <c>cd</c> to the repo root before the
        /// broker invokes <c>git worktree remove</c>.
        ///
        /// <para>Cycle-2 fixes:</para>
        /// <list type="bullet">
        ///   <item><b>Audience (debugger HIGH):</b> uses
        ///   <see cref="MessageBroker.GetAllConnectedTerminals"/> instead of
        ///   <see cref="MessageBroker.GetTerminals"/>. The latter filters out
        ///   <c>"Agent *"</c> subagents — exactly the shells most likely to
        ///   hold cwd inside the worktree.</item>
        ///   <item><b>Observability (adversary HIGH):</b> the handler now
        ///   synchronously awaits delivery completion (or a 1.5s timeout)
        ///   before returning, replacing the broker's removed bare
        ///   Thread.Sleep(500). The broker calls subscribers synchronously
        ///   from <c>FireWorktreePruning</c>, so blocking here is the natural
        ///   synchronization point — agents are notified before prune fires.</item>
        /// </list>
        ///
        /// <para>The block is still best-effort: a delivered HTTP POST does
        /// not prove the agent reacted before prune. Pass 3 catches that
        /// residual gap.</para>
        /// </summary>
        private void OnBrokerWorktreePruning(object sender, MCPServer.Services.WorktreePruningEventArgs e)
        {
            if (e == null || string.IsNullOrEmpty(e.WorktreePath)) return;

            try
            {
                // Task d32c80eb: target only the task's own agents (assignee +
                // helpers + all temporary "Agent *" subagents) instead of every
                // connected terminal, so unrelated peer terminals don't render
                // the control envelope as visible channel noise. The agents that
                // can actually be stranded cwd-inside the worktree are still
                // covered; only named bystanders are trimmed.
                var terminals = _mcpServer?.Broker?.GetWorktreeEvictionAudience(e.TaskId, e.AgentName);
                if (terminals == null || terminals.Count == 0) return;

                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "worktree_pruning",
                    taskId = e.TaskId,
                    worktreePath = e.WorktreePath,
                    repoRoot = e.RepoRoot,
                    agentName = e.AgentName,
                });

                // Cycle-4 adversary MED fix: track per-delivery success, not
                // just completion. A 500/refused channel server completes the
                // task with ok==false; without this, Task.WhenAll wins and
                // AllDelivered stays true even though no agent acknowledged.
                int failureCount = 0;
                var deliveries = new List<Task>();
                foreach (var t in terminals)
                {
                    // Skip only a terminal with NO route at all — the pre-item-9 rule was "no channel
                    // port", which after item 7 would skip everyone. Must stay a skip, not a failure:
                    // a failure sets AllDelivered=false and defers every prune whose audience holds a
                    // route-less row (e.g. an "Agent *" subagent), which is most of them.
                    if (t == null || !HasSessionRoute(t.Name, t.ChannelPort)) continue;
                    int? port = t.ChannelPort;
                    string termName = t.Name;
                    deliveries.Add(Task.Run(async () =>
                    {
                        // Never held for an agent /clear (ticket f7b472c9): this broadcast's result decides whether
                        // the prune waits, so a held message must not count as delivered.
                        bool ok = await DeliverToSessionAsync(termName, port, "MultiTerminal", payload, allowHold: false).ConfigureAwait(false);
                        if (!ok)
                        {
                            System.Threading.Interlocked.Increment(ref failureCount);
                            _debugLogService.Warning("MainForm",
                                $"worktree_pruning push failed for '{termName}' (native and channel port {port?.ToString() ?? "none"}).");
                        }
                    }));
                }

                if (deliveries.Count == 0) return;

                // Block subscriber until deliveries land OR 1.5s elapses,
                // whichever first. Broker fires the event synchronously, so
                // returning here means the agents have been notified before
                // the broker proceeds to PruneForTaskAsync. The 1.5s cap
                // bounds the broker stall on a sick channel server.
                //
                // Cycle-3 adversary HIGH fix: track which task won the race.
                // If Task.Delay wins, at least one delivery didn't complete in
                // time — signal that to the broker via args.AllDelivered=false
                // so it can DEFER prune to the janitor instead of plowing
                // ahead with a likely-doomed rmdir.
                //
                // Cycle-4 adversary MED fix: defer also if any delivery
                // returned false (failure was fast but real — no acknowledgement).
                var allDeliveries = Task.WhenAll(deliveries);
                var timeout = Task.Delay(1500);
                var winner = Task.WhenAny(allDeliveries, timeout).GetAwaiter().GetResult();
                bool timedOut = winner == timeout;
                bool anyFailed = System.Threading.Interlocked.CompareExchange(ref failureCount, 0, 0) > 0;
                if (timedOut || anyFailed)
                {
                    e.AllDelivered = false;
                    _debugLogService.Warning("MainForm",
                        $"worktree_pruning broadcast for '{e.WorktreePath}' incomplete (timedOut={timedOut}, failedDeliveries={failureCount}) — signaling defer to broker.");
                }
            }
            catch (Exception ex)
            {
                _debugLogService.Warning("MainForm",
                    $"OnBrokerWorktreePruning threw for worktree '{e?.WorktreePath}': {ex.Message}");
            }
        }

        /// <summary>
        /// Delivers an MT-originated message (a system event envelope or an Oracle prompt) to one
        /// session: native injection first, the channel only as fallback (ticket 0ff1b520, item 9).
        /// </summary>
        /// <remarks>
        /// <para>This is the non-chat twin of the native-then-channel block in the chat delivery
        /// path. Before item 9 these senders called <see cref="DeliverViaChannel"/> directly, and
        /// each one returned early when the terminal had no channel port — so retiring the channel
        /// (item 7) would have silently ended task_active_changed, worktree_pruning and the Oracle
        /// prompts while every chat message kept arriving.</para>
        /// <para>The caller therefore must NOT gate on <c>ChannelPort</c>: a terminal with native
        /// ingress and no channel is exactly the post-item-7 shape. <paramref name="channelPort"/>
        /// is null when there is no channel to fall back to.</para>
        /// </remarks>
        /// <param name="allowHold">
        /// False for a message that must not wait for an agent /clear (worktree_pruning: the broker defers the prune
        /// on a failed delivery, so a held one would be counted as delivered), and when replaying a held one.
        /// </param>
        private async Task<bool> DeliverToSessionAsync(string recipientName, int? channelPort, string sender, string message, bool allowHold = true)
        {
            if (allowHold && TryHoldForClear(recipientName, sender, () => DeliverToSessionAsync(recipientName, channelPort, sender, message, allowHold: false)))
                return true;

            if (_sessionInjector != null && !string.IsNullOrEmpty(recipientName))
            {
                try
                {
                    if (await _sessionInjector.TryInjectAsync(recipientName, sender, message).ConfigureAwait(false))
                        return true;
                }
                catch (Exception ex)
                {
                    // Belt and braces — TryInjectAsync already contains its own failures.
                    _debugLogService.Warning("MainForm", $"Native delivery threw for '{recipientName}': {ex.Message}. Falling back to channel.");
                }
            }

            if (channelPort == null) return false;
            return await DeliverViaChannel(channelPort.Value, sender, message, "normal", recipientName: recipientName).ConfigureAwait(false);
        }

        // Deliveries MT holds for a pane whose agent /clear is on the way (ticket f7b472c9), by agent name, in arrival
        // order, each a replay of its own full delivery path; and which names have a flush loop. Guarded by _clearHoldLock.
        private readonly Dictionary<string, Queue<(string Sender, Func<Task<bool>> Deliver)>> _heldForClear = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _heldFlushing = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _clearHoldLock = new object();

        /// <summary>
        /// Queues <paramref name="deliver"/> when <paramref name="recipientName"/>'s pane has an agent <c>/clear</c> on
        /// the way (<see cref="ClearMessageHold"/>, ticket f7b472c9), and returns true; false means deliver now. A
        /// message delivered in that window was submitted together with the queued <c>/clear</c> (2026-11-29, Owen)
        /// and nothing was cleared. Once something is queued for a name, later messages join the queue, so the order
        /// is kept. The caller reports the message delivered; <see cref="FlushHeldForClearAsync"/> replays it through
        /// its normal path, fallbacks included, when the hold ends, and logs one that still fails.
        /// </summary>
        private bool TryHoldForClear(string recipientName, string sender, Func<Task<bool>> deliver)
        {
            var hold = FindClearHold(recipientName);
            if (hold == null) return false;

            bool startFlusher;
            lock (_clearHoldLock)
            {
                bool queued = _heldForClear.TryGetValue(recipientName, out var pending) && pending.Count > 0;
                if (!queued && !hold.IsHolding(DateTime.UtcNow)) return false;

                if (pending == null)
                {
                    pending = new Queue<(string Sender, Func<Task<bool>> Deliver)>();
                    _heldForClear[recipientName] = pending;
                }

                pending.Enqueue((sender, deliver));
                startFlusher = _heldFlushing.Add(recipientName);
                _debugLogService?.Info("MainForm", $"message from '{sender}' to '{recipientName}' held: its /clear is on the way ({pending.Count} held)");
            }

            if (startFlusher)
                _ = Task.Run(() => FlushHeldForClearAsync(recipientName));
            return true;
        }

        /// <summary>The clear hold of the pane registered under <paramref name="agentName"/>, or null.</summary>
        private ClearMessageHold FindClearHold(string agentName)
        {
            if (string.IsNullOrWhiteSpace(agentName)) return null;
            TerminalDocument doc;
            lock (_terminalDocMapLock)
            {
                _agentNameToTerminalDoc.TryGetValue(agentName, out doc);
            }

            return doc?.Terminal?.MessageHold;
        }

        /// <summary>Waits for <paramref name="agentName"/>'s clear hold to end, then replays its held deliveries in order.</summary>
        private async Task FlushHeldForClearAsync(string agentName)
        {
            try
            {
                while (true)
                {
                    var hold = FindClearHold(agentName);
                    if (hold != null && hold.IsHolding(DateTime.UtcNow))
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        continue;
                    }

                    (string Sender, Func<Task<bool>> Deliver) next;
                    lock (_clearHoldLock)
                    {
                        if (!_heldForClear.TryGetValue(agentName, out var pending) || pending.Count == 0)
                        {
                            _heldForClear.Remove(agentName);
                            _heldFlushing.Remove(agentName);
                            return;
                        }

                        next = pending.Peek();
                    }

                    bool ok = false;
                    try
                    {
                        ok = await next.Deliver().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Warning("MainForm", $"held message from '{next.Sender}' to '{agentName}' threw on delivery: {ex.Message}");
                    }

                    // Dequeued only now, so a message arriving during this delivery queues behind it, not ahead.
                    lock (_clearHoldLock)
                    {
                        if (_heldForClear.TryGetValue(agentName, out var pending) && pending.Count > 0)
                            pending.Dequeue();
                    }

                    if (ok)
                        _debugLogService?.Info("MainForm", $"held message from '{next.Sender}' delivered to '{agentName}' after its /clear");
                    else
                        _debugLogService?.Warning("MainForm", $"held message from '{next.Sender}' to '{agentName}' could not be delivered after its /clear by any route; dropped (it is still in MT's chat record)");
                }
            }
            catch (Exception ex)
            {
                lock (_clearHoldLock)
                {
                    _heldForClear.Remove(agentName);
                    _heldFlushing.Remove(agentName);
                }

                _debugLogService?.Error("MainForm", $"flushing held messages for '{agentName}' failed: {ex.Message}");
            }
        }

        /// <summary>
        /// True when <see cref="DeliverToSessionAsync"/> has something to try for this terminal:
        /// recorded native ingress or a channel port. Says nothing about whether delivery will succeed.
        /// </summary>
        private bool HasSessionRoute(string terminalName, int? channelPort)
        {
            if (channelPort != null) return true;
            if (_sessionInjector == null || string.IsNullOrEmpty(terminalName)) return false;
            return _mcpServer?.Broker?.MessagingCredentials.Has(terminalName) == true;
        }

        /// <summary>
        /// Delivers a message to a terminal's Claude Code Channel via HTTP POST.
        /// The channel server pushes it as a native <channel> event into the Claude Code session.
        /// </summary>
        private async Task<bool> DeliverViaChannel(int channelPort, string sender, string message, string priority, string messageId = null, string recipientName = null)
        {
            try
            {
                // id + to are enforced by the channel server, NOT merely forward-compatible extras:
                // id dedups Tier-3 re-deliveries after an inbox-file belt write, and `to` lets the
                // recipient refuse a POST aimed at a different agent (stale/reused port — the GH#7
                // per-recipient loss signature). multiterminal-channel.mjs isAddressedToMe() answers
                // a mismatch with 409 `wrong_recipient`, deliberately non-2xx so MT does not mark it
                // delivered; 18 assertions cover it (ticket 6b093a22).
                //
                // ⚠️ KEEP THIS TRUE. It previously claimed enforcement was still "a follow-up", and
                // reviewers reasoned from it: two independent models each filed a HIGH about recycled
                // ports on the strength of that one stale line. Full account on task d1151661.
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    from = sender,
                    message = message,
                    priority = priority ?? "normal",
                    timestamp = DateTime.UtcNow.ToString("o"),
                    id = messageId,
                    to = recipientName
                });

                using var content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                using var response = await _loopbackHttpClient.PostAsync($"http://127.0.0.1:{channelPort}/message", content);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _debugLogService.Warning("MainForm", $"DeliverViaChannel failed (port {channelPort}): {ex.Message}");
                return false;
            }
        }

        private void ProcessNextMessage()
        {
            _debugLogService.Trace("MainForm", "ProcessNextMessage called");

            (string messageId, string recipientId, string sender, string message, TaskCompletionSource<bool> completion) item;

            lock (_injectionLock)
            {
                if (_messageQueue.Count == 0)
                {
                    _injectionInProgress = false;
                    _debugLogService.Trace("MainForm", "Queue empty, setting InProgress=false");
                    return;
                }
                item = _messageQueue.Dequeue();
                _debugLogService.Trace("MainForm", $"Dequeued message {item.messageId} from {item.sender}. Remaining in queue: {_messageQueue.Count}");
            }

            BeginInvoke(async () =>
            {
                _debugLogService.Trace("MainForm", $"BeginInvoke executing for message {item.messageId} from {item.sender}");

                bool injectionSuccess = false;

                try
                {
                    // Thread-safe terminal lookup with lock
                    TerminalDocument doc = null;
                    lock (_terminalDocMapLock)
                    {
                        _terminalDocMap.TryGetValue(item.recipientId, out doc);
                    }

                    if (doc != null)
                    {
                        _debugLogService.Trace("MainForm", $"Found terminal doc for {item.recipientId}, testing background injection...");

                        // TEST: Removed all focus calls to prevent focus stealing
                        // doc.DockHandler.Activate();
                        // await Task.Delay(200);
                        // _debugLogService.Trace("MainForm", "Activation settled, focusing terminal...");
                        // doc.FocusTerminal();
                        // await Task.Delay(50);

                        // Wait for renderer to be ready before injecting
                        _debugLogService.Trace("MainForm", "Waiting for renderer to be ready...");
                        bool isReady = await WaitForRendererReadyAsync(doc, 5000);

                        if (!isReady)
                        {
                            _debugLogService.Warning("MainForm", $"Renderer not ready for {item.recipientId} after 5 second timeout");
                            injectionSuccess = false;
                        }
                        else
                        {
                            _debugLogService.Trace("MainForm", "Renderer ready, calling InjectInputAsync...");
                            var injectStart = DateTime.Now;

                            // Wait for injection to complete (Enter key sent) before processing next
                            injectionSuccess = await doc.InjectInputAsync($"[{item.sender}]: {item.message}");

                            var injectDuration = (DateTime.Now - injectStart).TotalMilliseconds;
                            _debugLogService.Trace("MainForm", $"InjectInputAsync completed in {injectDuration:F0}ms with result: {injectionSuccess}");
                        }
                    }
                    else
                    {
                        _debugLogService.Warning("MainForm", $"Terminal doc NOT FOUND for recipientId={item.recipientId}");
                        injectionSuccess = false;
                    }
                }
                catch (Exception ex)
                {
                    _debugLogService.Error("MainForm", $"ERROR during message injection: {ex.Message}");
                    injectionSuccess = false;
                }
                finally
                {
                    // Only cache successfully delivered messages (prevention by design)
                    if (injectionSuccess)
                    {
                        lock (_deduplicationLock)
                        {
                            _deliveredMessageCache[item.messageId] = DateTime.Now;
                            _debugLogService.Trace("MainForm", $"Message {item.messageId} added to delivered cache. Cache size: {_deliveredMessageCache.Count}");
                        }
                    }

                    // Complete the TaskCompletionSource to unblock the awaiting sender
                    item.completion?.TrySetResult(injectionSuccess);
                    _debugLogService.Trace("MainForm", $"Completion signaled with result: {injectionSuccess}");
                }

                // Process next message in queue
                _debugLogService.Trace("MainForm", "Calling ProcessNextMessage for next item...");
                ProcessNextMessage();
            });
        }

        private void InitializeDashboardHeader()
        {
            _dashboardHeader = new DashboardHeader.DashboardHeaderControl();

            // Wire action events to existing MainForm methods.
            // The project actions are the start screen's own buttons, run against a Home tab
            // (task 4cac608c; they replaced "+ New", which only opened that tab).
            _dashboardHeader.BrowseAllRequested += () => GetOrCreateHomeTab()?.ShowStartScreenBrowseAll();
            _dashboardHeader.NewProjectRequested += () => RunOnHomeTab(OnStartScreenNewProject);
            _dashboardHeader.JustClaudeRequested += () => RunOnHomeTab(OnStartScreenJustClaude);
            _dashboardHeader.OpenPowerShellRequested += () => RunOnHomeTab(OnStartScreenOpenPowerShell);
            // Launch Project launches the chosen project exactly as clicking its card on the start
            // screen does (Owner, 4cac608c live test: it used to only switch the Project pane).
            _dashboardHeader.LaunchProjectRequested += projectId => RunOnHomeTab(
                (sender, _) => OnStartScreenProjectLaunched(sender, new StartScreenLaunchEventArgs(projectId)));
            _dashboardHeader.ProjectListProvider = GetHeaderProjectList;
            _dashboardHeader.ToggleThemeRequested += () => ToggleTheme();
            _dashboardHeader.SettingsRequested += () => ShowSettingsDialog();
            _dashboardHeader.AboutRequested += () => ShowAboutDialog();
            _dashboardHeader.ShowChatHistoryRequested += () => ShowChatHistoryDialog();
            _dashboardHeader.ExitRequested += () => Close();

            // Route through OpenHelpDocs() (same path the legacy help button uses) so a
            // missing docs/html/index.html surfaces a MessageBox instead of silently
            // no-op'ing, and the open logic lives in one place.
            _dashboardHeader.DocsRequested += () => OpenHelpDocs();
            _dashboardHeader.SpeakingShowRequested += ShowSpeakingPane; // ticket ed6ad40e
            _dashboardHeader.SpeakingStopRequested += () => _speech?.Stop(_speakingDocId);

            _dashboardHeader.TogglePanelRequested += (panel) =>
            {
                switch (panel)
                {
                    case "tasks": ToggleTasksPanel(); break;
                    case "chat": ToggleChatPanel(); break;
                    case "activity": ToggleActivityPanel(); break;
                    case "office": ToggleOfficePanel(); break;
                    case "profiles": ToggleProfilePanel(); break;
                    case "inbox": ToggleInboxPanel(); break;
                    case "attention": ToggleAttentionPanel(); break;
                    case "debug": ToggleDebugPanel(); break;
                    case "preview": ToggleFilePreviewPanel(); break;
                }

                // One call covers every icon (task f2e32f6c). Deliberately not per-case: a
                // per-case call is one place per icon to forget, and forgetting is what this fixes.
                SyncPanelIndicators();
            };

            _dashboardHeader.GridLayoutRequested += (layout) =>
            {
                switch (layout)
                {
                    case "2x2": ApplyGridLayout(GridLayoutManager.GridPreset.Grid2x2); break;
                    case "2x3": ApplyGridLayout(GridLayoutManager.GridPreset.Grid2x3); break;
                    case "3x2": ApplyGridLayout(GridLayoutManager.GridPreset.Grid3x2); break;
                    case "h2": ApplyGridLayout(GridLayoutManager.GridPreset.Horizontal2); break;
                    case "v2": ApplyGridLayout(GridLayoutManager.GridPreset.Vertical2); break;
                    case "h3": ApplyGridLayout(GridLayoutManager.GridPreset.Horizontal3); break;
                    case "v3": ApplyGridLayout(GridLayoutManager.GridPreset.Vertical3); break;
                    case "reset": _gridManager.ResetToTabs(); break;
                }
            };

            _dashboardHeader.DashboardReady += () =>
            {
                DashboardContentReady?.Invoke(this, EventArgs.Empty);
            };

            Controls.Add(_dashboardHeader);
        }

        /// <summary>
        /// The tab a header project action runs in: the active tab if it is showing its start screen,
        /// else any open tab that is, else a new one. Reusing a Home tab means cancelling a dialog
        /// never leaves a growing row of empty Home tabs behind (task 4cac608c).
        /// </summary>
        private TerminalDocument GetOrCreateHomeTab() => GetOrCreateHomeTab(out _);

        private TerminalDocument GetOrCreateHomeTab(out bool created)
        {
            created = false;
            if (ActiveTerminalPane() is TerminalDocument active && active.IsStartScreenVisible)
                return active;

            var home = _gridManager.GetAllTerminalDocuments()
                .FirstOrDefault(d => d.IsStartScreenVisible && !d.IsHidden);
            if (home != null)
            {
                GridLayoutManager.Surface(home);
                return home;
            }

            var (_, docId) = AddNewTerminal();
            created = true;
            return _gridManager.GetAllTerminalDocuments().FirstOrDefault(d => d.DocId == docId);
        }

        /// <summary>
        /// Runs a start-screen button's handler as if it had been clicked in a Home tab. A tab created
        /// just for this is closed again when the action was cancelled, so a cancelled dialog leaves
        /// no empty pane behind (see <see cref="Services.HomeTabCleanup"/>).
        /// </summary>
        private void RunOnHomeTab(EventHandler startScreenHandler)
        {
            var doc = GetOrCreateHomeTab(out bool created);
            if (doc == null) return;

            // Every handler routed here shows a modal dialog and returns once it is answered, so the
            // pane's state afterwards says whether anything was launched in it.
            startScreenHandler(doc, EventArgs.Empty);

            if (Services.HomeTabCleanup.ShouldClose(
                    createdForAction: created,
                    isDisposed: doc.IsDisposed,
                    startScreenVisible: doc.IsStartScreenVisible,
                    terminalStarted: doc.IsTerminalStarted,
                    // Docked panes only (GH #74): the tab is closed only if the MAIN window keeps a
                    // terminal; terminals in floating windows do not stop it emptying.
                    terminalPaneCount: _gridManager.GetDockedTerminalDocuments().Count))
            {
                doc.Close();
            }
        }

        /// <summary>The header's Launch Project list: every registered project, and the current one.</summary>
        private (IReadOnlyList<DashboardHeader.HeaderProjectItem> Projects, string CurrentProjectId) GetHeaderProjectList()
        {
            var projects = _sharedProjectDatabase?.GetAllRichProjects() ?? new List<Models.Project>();
            var items = projects.Select(p => new DashboardHeader.HeaderProjectItem(
                p.Id, p.Name, p.SourcePath ?? p.Path, p.Icon, p.IconColor, p.IsPinned, p.LastOpenedAt,
                Models.Project.NormalizeStatus(p.Status))).ToList();
            return (items, _currentProject?.Id);
        }

        private void RefreshDashboardProjectInfo()
        {
            if (_dashboardHeader == null) return;

            var projectName = _currentProject?.Name ?? "MultiTerminal";
            var branch = "—";

            try
            {
                // Get git branch from the working directory
                var workingDir = _currentProject?.SourcePath ?? _currentProject?.Path
                    ?? AppDomain.CurrentDomain.BaseDirectory;

                if (System.IO.Directory.Exists(workingDir))
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "git",
                        Arguments = "branch --show-current",
                        WorkingDirectory = workingDir,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc != null)
                    {
                        branch = proc.StandardOutput.ReadToEnd().Trim();
                        proc.WaitForExit(2000);
                        if (string.IsNullOrEmpty(branch)) branch = "—";
                    }
                }
            }
            catch { /* git not available — leave as "—" */ }

            _dashboardHeader.UpdateProjectInfo(projectName, branch);
        }

        // Legacy toolbar — kept for reference during transition
        private void InitializeToolbar()
        {
            _toolStrip = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                Renderer = new DarkToolStripRenderer(),
                BackColor = Color.FromArgb(45, 45, 48),
                ForeColor = Color.White
            };

            // New Terminal button
            var newTerminalBtn = new ToolStripButton
            {
                Text = "New Terminal",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White
            };
            newTerminalBtn.Click += (s, e) => AddNewTerminal();

            // Chat panel toggle button
            _chatPanelButton = new ToolStripButton
            {
                Text = "Chat",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Multi-Claude Chat Panel"
            };
            _chatPanelButton.Click += (s, e) => ToggleChatPanel();

            // Chat history button
            _chatHistoryButton = new ToolStripButton
            {
                Text = "History",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "View Chat Message History"
            };
            _chatHistoryButton.Click += (s, e) => ShowChatHistoryDialog();

            // Help button (opens the local HTML documentation site in the default browser)
            _helpButton = new ToolStripButton
            {
                Text = "\u2753", // Question mark symbol
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Help & Documentation"
            };
            _helpButton.Click += (s, e) => OpenHelpDocs();

            // Activity panel toggle button (Mission Control)
            _activityPanelButton = new ToolStripButton
            {
                Text = "Activity",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Activity Monitor (Mission Control)"
            };
            _activityPanelButton.Click += (s, e) => ToggleActivityPanel();

            // Tasks panel toggle button (Kanban board)
            _tasksPanelButton = new ToolStripButton
            {
                Text = "Tasks",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Tasks Panel (Kanban Board)"
            };
            _tasksPanelButton.Click += (s, e) => ToggleTasksPanel();

            // Profile panel toggle button
            _profilePanelButton = new ToolStripButton
            {
                Text = "Profiles",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Team Profiles Panel"
            };
            _profilePanelButton.Click += (s, e) => ToggleProfilePanel();

            // Inbox panel toggle button
            _inboxPanelButton = new ToolStripButton
            {
                Text = "Inbox",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Inbox Panel (Notifications)"
            };
            _inboxPanelButton.Click += (s, e) => ToggleInboxPanel();

            // NOTE: the Attention panel is deliberately NOT given a button here. _toolStrip is the
            // LEGACY toolbar (see the field decl) and is never shown; adding one here is what made
            // the panel unreachable in the first place. Its entry point is the dashboard header:
            // dashboard.html#btn-attention -> "toggle_attention" -> TogglePanelRequested("attention").

            // Office panel toggle button (Pixel Art Visualization)
            _officePanelButton = new ToolStripButton
            {
                Text = "Office",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Office View (Animated Agent Visualization)"
            };
            _officePanelButton.Click += (s, e) => ToggleOfficePanel();

            // Agent panel toggle button
            _agentPanelButton = new ToolStripButton
            {
                Text = "Agent",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Agent Conversation Panel"
            };
            _agentPanelButton.Click += (s, e) => ToggleAgentPanel();

            // Debug panel toggle button
            _debugPanelButton = new ToolStripButton
            {
                Text = "Debug",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle Debug Log Panel"
            };
            _debugPanelButton.Click += (s, e) => ToggleDebugPanel();

            // HUD toggle button
            _hudButton = new ToolStripButton
            {
                Text = "HUD",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Show/Hide Task HUD on Active Terminal"
            };
            _hudButton.Click += (s, e) => ToggleHud();

            // Recent Folders dropdown
            _recentFoldersDropdown = new ToolStripDropDownButton
            {
                Text = "Recent",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White
            };
            _recentFoldersDropdown.DropDownOpening += OnRecentFoldersDropDownOpening;

            // Grid Layout dropdown
            _gridDropdown = new ToolStripDropDownButton
            {
                Text = "Grid Layout",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White
            };

            AddDropdownItem("2x2 Grid", () => ApplyGridLayout(GridLayoutManager.GridPreset.Grid2x2));
            AddDropdownItem("2x3 Grid", () => ApplyGridLayout(GridLayoutManager.GridPreset.Grid2x3));
            AddDropdownItem("3x2 Grid", () => ApplyGridLayout(GridLayoutManager.GridPreset.Grid3x2));
            _gridDropdown.DropDownItems.Add(new ToolStripSeparator());
            AddDropdownItem("2 Horizontal", () => ApplyGridLayout(GridLayoutManager.GridPreset.Horizontal2));
            AddDropdownItem("2 Vertical", () => ApplyGridLayout(GridLayoutManager.GridPreset.Vertical2));
            AddDropdownItem("3 Horizontal", () => ApplyGridLayout(GridLayoutManager.GridPreset.Horizontal3));
            AddDropdownItem("3 Vertical", () => ApplyGridLayout(GridLayoutManager.GridPreset.Vertical3));
            _gridDropdown.DropDownItems.Add(new ToolStripSeparator());
            AddDropdownItem("Reset to Tabs", () => _gridManager.ResetToTabs());

            // File preview panel toggle button
            _filePreviewPanelButton = new ToolStripButton
            {
                Text = "Preview",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Toggle File Preview Panel"
            };
            _filePreviewPanelButton.Click += (s, e) => ToggleFilePreviewPanel();

            // Theme toggle button (icon-based)
            _themeButton = new ToolStripButton
            {
                Text = "\u2600", // Sun symbol - click to switch to light
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White
            };
            _themeButton.Click += (s, e) => ToggleTheme();

            // Settings button (gear icon)
            _settingsButton = new ToolStripButton
            {
                Text = "\u2699", // Gear symbol
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "Settings"
            };
            _settingsButton.Click += (s, e) => ShowSettingsDialog();

            // About button (info icon)
            _aboutButton = new ToolStripButton
            {
                Text = "\u2139", // Info symbol
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                ForeColor = Color.White,
                ToolTipText = "About MultiTerminal"
            };
            _aboutButton.Click += (s, e) => ShowAboutDialog();

            // Add items to toolbar
            _toolStrip.Items.Add(newTerminalBtn);
            _toolStrip.Items.Add(_chatPanelButton);
            _toolStrip.Items.Add(_chatHistoryButton);
            _toolStrip.Items.Add(_helpButton);
            _toolStrip.Items.Add(_activityPanelButton);
            _toolStrip.Items.Add(_tasksPanelButton);
            _toolStrip.Items.Add(_profilePanelButton);
            _toolStrip.Items.Add(_inboxPanelButton);
            _toolStrip.Items.Add(_officePanelButton);
            _toolStrip.Items.Add(_debugPanelButton);
            _toolStrip.Items.Add(_filePreviewPanelButton);
            _toolStrip.Items.Add(_recentFoldersDropdown);
            _toolStrip.Items.Add(new ToolStripSeparator());
            _toolStrip.Items.Add(_gridDropdown);
            _toolStrip.Items.Add(new ToolStripSeparator());
            _toolStrip.Items.Add(_themeButton);
            _toolStrip.Items.Add(_settingsButton);
            _toolStrip.Items.Add(_aboutButton);

            Controls.Add(_toolStrip);
        }

        private void AddDropdownItem(string text, Action onClick)
        {
            var item = new ToolStripMenuItem(text)
            {
                ForeColor = Color.White
            };
            item.Click += (s, e) => onClick();
            _gridDropdown.DropDownItems.Add(item);
        }

        private void ShowOwnerProfileDialogIfNeeded()
        {
            if (_ownerProfileService.IsConfigured()) return;

            ShowOwnerProfileDialog();
        }

        /// <summary>
        /// Shows the owner profile dialog. Called on first run or from Settings.
        /// </summary>
        private void ShowOwnerProfileDialog()
        {
            var dialog = new Dialogs.OwnerProfileDialog();
            new WindowInteropHelper(dialog) { Owner = DialogOwner().Handle };

            // Pre-populate if profile exists (editing)
            var existing = _ownerProfileService.GetProfile();
            if (existing != null)
            {
                dialog.LoadExisting(existing.FullName, existing.Email);
            }

            if (dialog.ShowDialog() == true)
            {
                var profile = existing ?? new Models.OwnerProfile();
                profile.FullName = dialog.FullName;
                profile.Email = dialog.Email;

                _ownerProfileService.SaveProfile(profile);
            }
        }

        private void ShowSettingsDialog()
        {
            string homeViewBefore = _settings.GetStartScreenHomeView();
            var dialog = new SettingsWpfDialog(_settings, _currentTheme.IsDark, _ownerProfileService, _sourceControlAccountService, _speech, _speechModel);
            new WindowInteropHelper(dialog) { Owner = DialogOwner().Handle };
            if (dialog.ShowDialog() == true)
            {
                ApplySettingsFromDialog(dialog);
                if (!string.Equals(homeViewBefore, _settings.GetStartScreenHomeView(), StringComparison.Ordinal))
                    ApplyStartScreenHomeViewChange();
            }
        }

        private void ShowAboutDialog()
        {
            using (var dialog = new Dialogs.AboutDialog(_currentTheme))
            {
                dialog.ShowDialog(DialogOwner());
            }
        }

        private void ShowChatHistoryDialog()
        {
            using (var dialog = new Dialogs.ChatHistoryDialog(_chatTaskDatabase, _currentTheme))
            {
                dialog.ShowDialog(DialogOwner());
            }
        }

        /// <summary>
        /// Opens the bundled HTML documentation site (docs/html/index.html) in the user's default browser.
        /// </summary>
        private void OpenHelpDocs()
        {
            var docsPath = System.IO.Path.Combine(Application.StartupPath, "docs", "html", "index.html");
            if (System.IO.File.Exists(docsPath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = docsPath,
                    UseShellExecute = true
                });
            }
            else
            {
                MessageBox.Show(
                    DialogOwner(),
                    "Documentation was not found at:\n" + docsPath,
                    "Help & Documentation",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }

        private void ApplySettingsFromDialog(SettingsWpfDialog dialog)
        {
            // Apply toolbar font (legacy toolstrip)
            if (_toolStrip != null)
                _toolStrip.Font = new Font(_toolStrip.Font.FontFamily, dialog.ToolbarFontSize);

            // Apply terminal font to all open terminals (including Oracle)
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                doc.SetFontSize(dialog.TerminalFontSize);
            }
            _oracleService?.SetFontSize(dialog.TerminalFontSize);

            // Apply chat panel font
            _chatPanel?.SetFontSize(dialog.ChatPanelFontSize);

            // Apply tasks panel font
            _tasksPanel?.SetFontSize(dialog.TasksPanelFontSize);

            // Apply activity panel font
            _activityPanel?.SetFontSize(dialog.ActivityPanelFontSize);
        }

        // The Home view preference changed in Settings (ticket e20e2ce0 item 8): visible start screens
        // switch now. Only on a real change, so an unrelated Settings OK never moves anyone off their view.
        private void ApplyStartScreenHomeViewChange()
        {
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                if (!doc.IsStartScreenVisible) continue;
                doc.RefreshStartScreenProjects();
                doc.ShowStartScreenHome();
            }
        }

        private void LoadSettings()
        {
            _settings = SettingsService.Default;

            // Load theme preference
            string themeSetting = _settings.Get("Theme");
            if (themeSetting == "Light")
            {
                _currentTheme = TerminalTheme.Light;
            }

            // Restore window bounds
            var savedState = _settings.GetWindowState();
            var bounds = _settings.GetWindowBounds();

            // If window will be maximized, don't set manual bounds - causes multi-monitor shift bug
            if (savedState == FormWindowState.Maximized)
            {
                // Just use default size/position - maximization will handle it
                Size = new Size(1200, 800);
                StartPosition = FormStartPosition.CenterScreen;
            }
            else if (bounds.HasValue && IsVisibleOnAnyScreen(bounds.Value))
            {
                StartPosition = FormStartPosition.Manual;
                Left = bounds.Value.Left;
                Top = bounds.Value.Top;
                Width = bounds.Value.Width;
                Height = bounds.Value.Height;
            }
            else
            {
                Size = new Size(1200, 800);
                StartPosition = FormStartPosition.CenterScreen;
            }

            // Restore window state after form is shown
            this.Shown += (s, e) =>
            {
                _debugLogService?.Trace("MainForm", "Shown event #1: Setting WindowState...");
                _debugLogService?.Trace("MainForm", $"Shown event #1: Saved state is {savedState}");
                WindowState = savedState;
                _debugLogService?.Trace("MainForm", "Shown event #1: WindowState set successfully");
                // MCP server now initialized earlier in constructor (before RestoreSession)
            };

            // Apply toolbar font size (legacy toolstrip)
            float toolbarFontSize = _settings.GetToolbarFontSize();
            if (_toolStrip != null)
                _toolStrip.Font = new Font(_toolStrip.Font.FontFamily, toolbarFontSize);

            // Restore panel font sizes
            float chatFontSize = _settings.GetChatFontSize();
            _chatPanel?.SetFontSize(chatFontSize);

            float tasksFontSize = _settings.GetTasksFontSize();
            _tasksPanel?.SetFontSize(tasksFontSize);

            float activityFontSize = _settings.GetActivityFontSize();
            _activityPanel?.SetFontSize(activityFontSize);

            // Restore zoom levels for standalone WebView2 panels
            // SetZoomFactor stores a pending value applied when WebView2 initializes, so calling early is safe
            _tasksPanel?.SetZoomFactor(_settings.GetTasksPanelZoom());
            _chatPanel?.SetZoomFactor(_settings.GetChatPanelZoom());
            _officePanel?.SetZoomFactor(_settings.GetOfficePanelZoom());

            // The Attention Rail is constructed in InitializeDockPanel, which runs BEFORE this
            // method — so its preferences cannot be loaded at wiring time and are pushed here,
            // once _settings exists (task 42052f0c, pipeline run 1).
            ApplyAttentionPanelSettings();

            // Panel visibility is restored in RestorePanelStates() called from RestoreSession
        }

        private bool IsVisibleOnAnyScreen(Rectangle rect)
        {
            return Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect));
        }

        private static bool IsTemporaryAgent(string name)
        {
            return name.StartsWith("Agent ", StringComparison.OrdinalIgnoreCase);
        }

        private void ApplyTheme(bool isInitialLoad = false)
        {
            if (_currentTheme.IsDark)
            {
                BackColor = Color.FromArgb(30, 30, 30);

                // Only set DockPanel theme on initial load (before any documents are open)
                if (isInitialLoad)
                {
                    SetDockPanelTheme(new WeifenLuo.WinFormsUI.Docking.VS2015DarkTheme());
                }
            }
            else
            {
                BackColor = Color.FromArgb(240, 240, 240);

                // Only set DockPanel theme on initial load (before any documents are open)
                if (isInitialLoad)
                {
                    SetDockPanelTheme(new WeifenLuo.WinFormsUI.Docking.VS2015LightTheme());
                }
            }

            // Update dashboard header theme
            _dashboardHeader?.ApplyTheme(_currentTheme.IsDark);

            // Legacy toolstrip theming (kept for fallback)
            if (_toolStrip != null)
            {
                Color textColor = _currentTheme.IsDark ? Color.White : Color.FromArgb(30, 30, 30);
                _toolStrip.BackColor = _currentTheme.IsDark ? Color.FromArgb(45, 45, 48) : Color.FromArgb(230, 236, 242);
                _toolStrip.Renderer = _currentTheme.IsDark ? (ToolStripRenderer)new DarkToolStripRenderer() : new LightToolStripRenderer();
                foreach (ToolStripItem item in _toolStrip.Items)
                    item.ForeColor = textColor;
            }

            // Update all terminal themes
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                doc.SetTheme(_currentTheme);
            }

            // Update activity panel theme
            _activityPanel?.ApplyTheme(_currentTheme.IsDark);

            // Update tasks panel theme
            _tasksPanel?.ApplyTheme(_currentTheme.IsDark);

            // Update profile panel theme
            _profilePanel?.SetTheme(_currentTheme.IsDark);

            // Update inbox panel theme
            _inboxPanel?.ApplyTheme(_currentTheme.IsDark);
            _attentionPanel?.ApplyTheme(_currentTheme.IsDark);

            // Update office panel theme
            _officePanel?.ApplyTheme(_currentTheme.IsDark);

            // Chat and File Preview were MISSING here (task 3a29b367). Both appear in
            // ApplyThemesToPanels, which only the XML layout-restore path calls — so they themed
            // correctly on restore and on open, and never when the user actually toggled the theme.
            // The owner saw every panel go light except Chat. PanelThemingParityTests now asserts
            // the two lists agree, so a panel can no longer be in one and not the other.
            _chatPanel?.ApplyTheme(_currentTheme.IsDark);
            _filePreviewPanel?.ApplyTheme(_currentTheme.IsDark);

            // Update embedded agent control themes
            foreach (var info in _embeddedAgentMap.Values.ToList())
            {
                try { info.Control?.ApplyTheme(_currentTheme.IsDark); }
                catch (Exception ex) { _debugLogService?.Error("MainForm", $"Embedded agent theme error: {ex.Message}"); }
            }

            // Update all open lifecycle board windows
            TaskLifecycleBoardForm.ApplyThemeToAll(_currentTheme.IsDark);

            // Update all open Code Review popups
            Dialogs.CodeReviewPopupManager.ApplyThemeToAll(_currentTheme.IsDark);
        }

        private void ToggleTheme()
        {
            _currentTheme = _currentTheme.IsDark ? TerminalTheme.Light : TerminalTheme.Dark;
            _settings.Set("Theme", _currentTheme.IsDark ? "Dark" : "Light");
            ApplyTheme();
        }

        // Name pool for auto-registration (A-Z names)
        private static readonly string[] _terminalNamePool = new[]
        {
            "Alice", "Bob", "Charlie", "Diana", "Eve", "Frank", "Grace", "Henry",
            "Iris", "James", "Kate", "Leo", "Maya", "Noah", "Olive", "Paul",
            "Quinn", "Ruby", "Sam", "Tara", "Uma", "Vera", "Wade", "Xena", "Yuri", "Zara"
        };

        // Thin wrapper around the canonical resolver on MessageBroker. Kept
        // for ergonomics at MainForm spawn sites that already had this name —
        // the broker version is the single source of truth and is also reachable
        // from non-UI spawn paths (REST controllers, headless AgentProcess flow,
        // future callers). See <see cref="MessageBroker.ResolveTaskWorktreePath"/>.
        private string ResolveTaskWorktreePath(string terminalName)
        {
            return _mcpServer?.Broker?.ResolveTaskWorktreePath(terminalName);
        }

        // AC7 launch-root helper. When an agent owns an active task with a
        // materialized worktree, the spawn dir becomes the project's repo root
        // (so Claude Code's permission scope + harness cwd-pin cover the entire
        // repo and any sibling worktrees are reachable). The in-shell cd inside
        // ConPtyTerminal then narrows to taskWorktreePath. Returns:
        //   - (fallbackDir, null) when the agent has no active task / no worktree
        //   - (repoRoot, worktreePath) when both resolve cleanly
        //   - (worktreePath, worktreePath) when worktree exists but repoRoot
        //     can't be resolved — preserves pre-AC7 behavior on that edge.
        //
        // explicitTargetDir (task f1f74a8f): launch sites where the USER explicitly
        // named a destination (New Project dialog, project card, Just Claude folder
        // picker) pass it; the override then only applies when that target lives
        // inside the active task's repo. Otherwise the user's choice wins and the
        // active-task worktree cd is suppressed — Diana's active MT task must not
        // hijack a launch aimed at a different project. AddNewTerminal passes the folder
        // its caller named (spawn_helper's working folder; ticket 28d71d14), and null when
        // the caller named none. Sites with only a default destination ("Launch as...")
        // pass null and keep the unconditional AC7 behavior.
        // The decision itself is Services.SpawnDirRule (pure, tested).
        private string ResolveSpawnDir(string terminalName, string fallbackDir, out string taskWorktreePath, string explicitTargetDir = null)
        {
            string worktree = ResolveTaskWorktreePath(terminalName);
            string repoRoot = worktree == null ? null : _mcpServer?.Broker?.ResolveTaskRepoRoot(terminalName);
            var decision = Services.SpawnDirRule.Decide(
                explicitTargetDir ?? fallbackDir, explicitTargetDir != null, worktree, repoRoot, System.IO.Directory.Exists);
            if (decision.TaskInAnotherRepo)
            {
                _debugLogService?.Info("ResolveSpawnDir",
                    $"'{terminalName}' has active-task worktree '{worktree}' but explicit target '{explicitTargetDir}' is outside its repo — honoring explicit target (tasks f1f74a8f, 28d71d14)");
                taskWorktreePath = null;
                return fallbackDir;
            }
            taskWorktreePath = decision.TaskWorktreePath;
            return decision.TaskWorktreePath == null ? fallbackDir : decision.Dir;
        }

        /// <summary>
        /// Creates and starts a docked terminal. Returns the identity it ACTUALLY registered and the
        /// document it created (task 77d1182f): with <paramref name="atomicIdentityUniqueness"/> a
        /// held name comes back suffixed (<c>Name-2</c>), and a refused one comes back as a pool
        /// placeholder — callers that bind later work to "the terminal I just made" (the spawn path's
        /// registration wait and initial-prompt delivery) must key on this, not on the name they asked
        /// for. Existing callers ignore the value.
        /// <para>Task 7d20e94c: <paramref name="resumeSessionId"/> is passed to StartTerminal, which
        /// reserves it as the pane's PendingResumeSessionId from the first instant (the command itself
        /// must carry the matching <c>--resume</c>); <paramref name="pinWorkingDirectory"/> keeps
        /// <paramref name="workingDirectory"/> exactly, with no active-task repo-root or worktree move.
        /// <paramref name="launchKind"/> (pipeline Run 1) is the <see cref="Services.PaneLaunchKind"/> for the
        /// launch record when the caller knows it; null derives it from the command.</para>
        /// <para>Task 2be35d18: <paramref name="yieldFocusToTyping"/> is for panes MT opens on an agent's
        /// behalf (spawn_helper, helpers resumed with their PM). Focus then stays in the pane the Owner is
        /// typing in (<see cref="Services.PaneFocusGuard.ShouldKeepFocus"/>).</para>
        /// </summary>
        public (string Name, string DocId) AddNewTerminal(string workingDirectory = null, float? fontSize = null, bool forceTabMode = false, string identityName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, bool atomicIdentityUniqueness = false, bool failClosedIdentity = false, Models.ClaudeProfile decidedClaudeProfile = null, string inheritedClaudeProfileName = null, Action<string> onClaudeProfileRefused = null, string resumeSessionId = null, bool pinWorkingDirectory = false, string launchKind = null, bool yieldFocusToTyping = false, string subagentModel = null, string helperWorktreePath = null)
        {
            _debugLogService?.Trace("AddNewTerminal", "===== START =====");

            // When called with no launch parameters, show the start screen instead of starting a shell.
            // Any meaningful parameter (directory, identity, command, project) triggers immediate start.
            bool hasLaunchParams = !string.IsNullOrEmpty(workingDirectory)
                || !string.IsNullOrEmpty(identityName)
                || !string.IsNullOrEmpty(autoRunCommand)
                || !string.IsNullOrEmpty(projectId);

            // Claude profile (ticket c8ee0eec), decided BEFORE a pane exists or a name is registered, so
            // a refused launch creates nothing: the named project's profile, else the profile of the
            // project that owns the folder, else the inherited one (a helper's spawner), else Default.
            // onClaudeProfileRefused is how a caller with no human at the desk (spawn_helper) takes the
            // refusal instead of a message box. A caller that has already decided passes
            // decidedClaudeProfile instead (none does since the Project pane's launch was retired, e20e2ce0).
            string claudeProfileLabel = !string.IsNullOrEmpty(identityName) ? $"terminal '{identityName}'" : "the terminal";
            string requestedDir = workingDirectory ?? _settings?.GetLastDirectory();
            Models.ClaudeProfile claudeProfile = decidedClaudeProfile;
            if (hasLaunchParams && claudeProfile == null)
            {
                var early = DecideLaunchClaudeProfile(projectId, requestedDir, claudeProfileLabel, inheritedClaudeProfileName, unattended: onClaudeProfileRefused != null);
                if (!early.CanLaunch)
                {
                    ReportClaudeProfileRefused(early.Refusal, onClaudeProfileRefused);
                    return (null, null);
                }

                claudeProfile = early.Profile;
            }

            _debugLogService?.Trace("AddNewTerminal", $"workingDirectory: '{workingDirectory ?? "null"}'");
            _debugLogService?.Trace("AddNewTerminal", $"fontSize: {fontSize?.ToString() ?? "null"}");
            _debugLogService?.Trace("AddNewTerminal", $"forceTabMode: {forceTabMode}");
            _debugLogService?.Trace("AddNewTerminal", $"identityName: '{identityName ?? "null"}'");
            _debugLogService?.Trace("AddNewTerminal", $"autoRunCommand: '{autoRunCommand ?? "null"}'");
            _debugLogService?.Trace("AddNewTerminal", $"projectId: '{projectId ?? "null"}'");
            _debugLogService?.Trace("AddNewTerminal", $"isTeamLead: '{isTeamLead}'");
            // Task 2be35d18: a pane opened for an agent does not take focus from the pane the Owner is typing in.
            TerminalDocument keepFocusIn = yieldFocusToTyping ? OwnerTypingPane(null) : null;

            _debugLogService?.Trace("AddNewTerminal", "Creating TerminalDocument...");
            // The dock panel owns the pane once it is shown. CA2000 used to be satisfied only by the
            // unconditional _lastActiveTerminal assignment, which a pane kept out of focus skips.
#pragma warning disable CA2000
            var doc = new TerminalDocument();
#pragma warning restore CA2000
            _debugLogService?.Trace("AddNewTerminal", "TerminalDocument created");

            doc.Terminal.SetDebugLogService(_debugLogService);
            doc.SetDebugLogService(_debugLogService); // Enable status bar logging
            doc.SetTheme(_currentTheme);
            doc.SetMessageBroker(_mcpServer?.Broker); // Enable status bar updates
            doc.TerminalExited += OnTerminalExited;
            WirePaneLaunchRecording(doc);
            doc.Terminal.FontSizeChanged += OnTerminalFontSizeChanged;
            doc.AgentSplitRatioChanged += OnAgentSplitRatioChanged;
            doc.HudSplitRatioChanged += OnHudSplitRatioChanged;
            doc.StatusBarHeightChanged += OnStatusBarHeightChanged;
            doc.HudTabZoomChanged += OnHudTabZoomChanged;
            doc.Terminal.TerminalClicked += OnTerminalClicked;
            doc.SaveAsPromptRequested += OnSaveAsPromptRequested;
            doc.DirectoryChanged += OnTerminalDirectoryChanged;
            doc.ProjectFileChanged += OnProjectFileChanged;
            doc.ClaudeCodeDetected += OnClaudeCodeDetected;
            doc.TaskDropped += OnTaskDroppedOnTerminal;

            // Wire up "Launch as..." context menu support
            doc.GetAvailableIdentities = () => GetAvailableIdentities().ToArray();
            doc.LaunchAsIdentityRequested += OnLaunchAsIdentityRequested;

            // Wire start screen events
            WireStartScreenEvents(doc);

            string terminalName = null;

            // Terminal placement by MaxGridPanes; never floats (task 7f91349f, see TerminalPlacement).
            int maxGrids = _settings?.GetMaxGridPanes() ?? 4;
            // The split source is the DOCKED active document: placement is about the docked area and
            // never puts a terminal into a floating window (GH #74 keeps it so).
            var activeDoc = _dockPanel.ActiveDocument as TerminalDocument;

            _debugLogService?.Trace("AddNewTerminal", $"Showing terminal in DockPanel (maxGrids: {maxGrids}, forceTab: {forceTabMode})...");
            if (forceTabMode)
            {
                doc.Show(_dockPanel, DockState.Document);
            }
            else
            {
                // Distinct panes holding a terminal, each with its visible-terminal count
                var panes = _gridManager.GetDockedTerminalDocuments()
                    .Select(d => d.Pane)
                    .Where(p => p != null)
                    .Distinct()
                    .Select(p => new TerminalPlacement.PaneInfo<DockPane>(
                        p,
                        p.DockState == DockState.Document,
                        p.Contents.OfType<TerminalDocument>().Count(t => !t.IsHidden)))
                    .ToList();

                var placement = TerminalPlacement.Decide(panes, activeDoc?.Pane, maxGrids);
                switch (placement.Kind)
                {
                    case TerminalPlacement.Kind.SplitFrom:
                        doc.Show(placement.Target, DockAlignment.Right, 0.5);
                        break;
                    case TerminalPlacement.Kind.TabInto:
                        doc.Show(placement.Target, null);
                        break;
                    case TerminalPlacement.Kind.FirstDocument:
                        doc.Show(_dockPanel, DockState.Document);
                        break;
                    default:
                        throw new InvalidOperationException($"Unhandled terminal placement '{placement.Kind}'.");
                }
            }

            // Show activated the new pane; hand focus straight back, before anything slow runs.
            if (keepFocusIn != null)
            {
                keepFocusIn.Activate();
                keepFocusIn.FocusTerminal();
                _debugLogService?.Info("FocusGuard", $"Opened '{identityName}' without taking focus: you are typing in '{keepFocusIn.TabText}'.");
            }
            _debugLogService?.Trace("AddNewTerminal", "Terminal shown in DockPanel");

            // Set when a fail-closed (project-derived) identity is refused: the pane shows its start
            // screen instead of launching under some other name (6a8d029f).
            string identityRefusal = null;

            // Set when the identity's active-task worktree moved the launch into a folder whose project
            // has a profile this machine cannot honour (see the re-check below).
            string claudeProfileRefusal = null;

            // Register with MCP server AFTER adding to DockPanel so the
            // TerminalRegistered event handler can find this doc by DocId
            _debugLogService?.Trace("AddNewTerminal", "Registering terminal with MCP server...");
            // A project-derived identity enters even with no broker, so TryRegisterProjectIdentity can
            // refuse it (Run 3); every other launch keeps the old broker-only behaviour.
            bool projectDerivedIdentity = failClosedIdentity && !isTeamLead && !string.IsNullOrEmpty(identityName);
            if (_mcpServer?.Broker != null || projectDerivedIdentity)
            {
                if (!string.IsNullOrEmpty(identityName))
                {
                    _debugLogService?.Trace("AddNewTerminal", $"Identity name provided: '{identityName}'");

                    // Apply team lead naming convention: "Team Lead {Name} - {3-digit random}"
                    if (isTeamLead)
                    {
                        // CA5394: display-label disambiguator, not a security identifier — insecure RNG is fine.
#pragma warning disable CA5394
                        string suffix = Random.Shared.Next(100, 999).ToString();
#pragma warning restore CA5394
                        identityName = $"Team Lead {identityName} - {suffix}";
                        _debugLogService?.Trace("AddNewTerminal", $"Team lead naming applied: '{identityName}'");
                    }

                    if (projectDerivedIdentity)
                    {
                        // A project-derived identity (6a8d029f): atomic, and no placeholder/pool fallback.
                        if (!TryRegisterProjectIdentity(doc.DocId, identityName, doc.LaunchNonce, out terminalName, out identityRefusal))
                            terminalName = null;
                    }
                    else
                    {
                        terminalName = PreRegisterTerminalWithName(doc.DocId, identityName, isTeamLead, atomicIdentityUniqueness, doc.LaunchNonce);
                    }
                    _debugLogService?.Trace("AddNewTerminal", $"Identity registration returned: '{terminalName ?? "(refused)"}'");
                }
                else if (hasLaunchParams)
                {
                    _debugLogService?.Trace("AddNewTerminal", "No identity name, using 'Unassigned'");
                    terminalName = "Unassigned";
                    _mcpServer.Broker.RegisterTerminal(terminalName, doc.DocId, nonce: doc.LaunchNonce);
                }
                // else: start screen tab — no MCP registration yet; happens when user launches a project
            }
            _debugLogService?.Trace("AddNewTerminal", $"Terminal registered as: '{terminalName ?? "null"}'");

            if (hasLaunchParams && identityRefusal == null)
            {
                // Start the terminal with specified or default directory and optional auto-run command
                string dir = workingDirectory ?? _settings?.GetLastDirectory();

                // AC7 launch-root strategy (task c6ed236c): when this terminal is bound to
                // an identity that owns an active task with a materialized worktree, spawn
                // at the project repo root so Claude Code's permission scope + harness
                // cwd-pin cover the entire repo (worktrees live inside as descendants).
                // ConPtyTerminal's in-shell cd then narrows to taskWorktreePath before
                // claude starts. Falls through to `dir` when no worktree is in play.
                //
                // pinWorkingDirectory (task 7d20e94c): a resumed helper must start in its session's own
                // folder, often a worktree, because Claude finds a session only from the directory it
                // ran in. ResolveSpawnDir would move it to the repo root ("No conversation found"), and
                // its task-worktree cd could move it again, so neither applies.
                //
                // A folder the CALLER named (a spawn's working folder) is an explicit target (ticket
                // 28d71d14): the name's active task may belong to an older agent of the same name in
                // another repo, and must not move this launch there. A launch with no folder still
                // follows the task.
                //
                // A spawned helper given its own worktree (task dbb3165a) starts INSIDE it instead: the spawner
                // chose that tree, and it wins over whatever task the name happens to own. A helper's worktree
                // is removed by its PM after the helper is closed, not by a task-done prune.
                string taskWorktreePath = null;
                if (!string.IsNullOrEmpty(helperWorktreePath))
                {
                    dir = helperWorktreePath;
                    taskWorktreePath = helperWorktreePath;
                }
                else if (!pinWorkingDirectory)
                    dir = ResolveSpawnDir(terminalName, dir, out taskWorktreePath, explicitTargetDir: workingDirectory);

                _debugLogService?.Trace("AddNewTerminal", $"Starting terminal...");
                _debugLogService?.Trace("AddNewTerminal", $"dir: '{dir}'");
                _debugLogService?.Trace("AddNewTerminal", $"terminalName: '{terminalName}'");
                _debugLogService?.Trace("AddNewTerminal", $"autoRunCommand: '{autoRunCommand ?? "null"}'");
                _debugLogService?.Trace("AddNewTerminal", $"taskWorktreePath: '{taskWorktreePath ?? "null"}'");
                _debugLogService?.Trace("AddNewTerminal", $"Calling doc.StartTerminal('{dir}', '{terminalName}', '{autoRunCommand ?? "null"}', '{spawnerName ?? "null"}', '{projectId ?? "null"}', isTeamLead={isTeamLead}, gatewayProfile='{gatewayProfile ?? "null"}', taskWorktreePath='{taskWorktreePath ?? "null"}')...");

                // ResolveSpawnDir may have moved a launch that names no project into the identity's
                // active-task repo. The profile follows the folder Claude will actually sit in, so it
                // is decided again for that folder. (A launch that names a project keeps that project's
                // profile.) A refusal here comes after the pane and the registration exist, so both are
                // undone: the pane goes back to its start screen, or is closed when nobody is at the desk.
                string launchFolder = string.IsNullOrEmpty(taskWorktreePath) ? dir : taskWorktreePath;
                if (decidedClaudeProfile == null && string.IsNullOrEmpty(projectId) && !SameLaunchFolder(launchFolder, requestedDir))
                {
                    var moved = DecideLaunchClaudeProfile(null, launchFolder, claudeProfileLabel, inheritedClaudeProfileName, unattended: onClaudeProfileRefused != null);
                    claudeProfile = moved.Profile;
                    claudeProfileRefusal = moved.Refusal;
                }

                if (claudeProfileRefusal == null)
                {
                    doc.StartTerminal(dir, terminalName, autoRunCommand, spawnerName, projectId, isTeamLead, gatewayProfile, taskWorktreePath, claudeProfile: claudeProfile, resumeSessionId: resumeSessionId, launchKind: launchKind, subagentModel: subagentModel);
                    _debugLogService?.Trace("AddNewTerminal", "doc.StartTerminal returned");
                }
                else
                {
                    ReleaseGhostRegistration(doc.DocId, "AddNewTerminal");
                    terminalName = null;
                    doc.ShowStartScreen();
                }
            }
            else
            {
                // No launch params: show start screen so user can pick a project
                _debugLogService?.Trace("AddNewTerminal", "No launch params — showing start screen");
                doc.ShowStartScreen();
            }

            // Apply specified or default font size and saved split ratios
            float terminalFontSize = fontSize ?? _settings?.GetTerminalFontSize() ?? 10f;
            doc.SetFontSize(terminalFontSize);
            if (_settings != null)
            {
                doc.ApplyAgentSplitRatio(_settings.GetAgentPanelSplitRatio());
                doc.ApplyHudSplitRatio(_settings.GetHudSplitRatio());
                ApplySavedHudTabZooms(doc);
                doc.ApplyStatusBarHeight(_settings.GetStatusBarHeight());
            }

            // Focus the new terminal and track it as last active
            if (keepFocusIn == null)
            {
                _debugLogService?.Trace("AddNewTerminal", "Focusing terminal...");
                doc.Activate();
                if (!doc.IsStartScreenVisible)
                    doc.FocusTerminal();
                _lastActiveTerminal = doc;
            }
            _debugLogService?.Trace("AddNewTerminal", "Completed");
            if (identityRefusal != null)
                ShowProjectIdentityRefused(identityName, identityRefusal);
            if (claudeProfileRefusal != null)
            {
                ReportClaudeProfileRefused(claudeProfileRefusal, onClaudeProfileRefused);
                if (onClaudeProfileRefused != null)
                {
                    // Nobody is at the desk to use the start screen, and the caller is told nothing was made.
                    doc.Close();
                    return (null, null);
                }
            }

            return (terminalName, doc.DocId);
        }

        /// <summary>
        /// Wires the start screen events on a newly created TerminalDocument and injects the project database.
        /// Call this at every TerminalDocument creation site.
        /// </summary>
        private void WireStartScreenEvents(TerminalDocument doc)
        {
            doc.SetProjectDatabase(_sharedProjectDatabase, _projectService);
            doc.ProjectLaunched += OnStartScreenProjectLaunched;
            doc.StartScreenOpenPowerShellRequested += OnStartScreenOpenPowerShell;
            doc.StartScreenJustClaudeRequested += OnStartScreenJustClaude;
            doc.StartScreenLaunchMonitorRequested += OnStartScreenLaunchMonitor;
            doc.StartScreenNewProjectRequested += OnStartScreenNewProject;
            doc.StartScreenProjectDeleteRequested += OnStartScreenProjectDeleteRequested;
            doc.ProjectSettingsRequested += (s, projectId) => OpenProjectSettings(projectId);
        }

        /// <summary>
        /// Handles a project delete from a start-screen Home card or Browse All row. Confirms (native
        /// TaskDialog), routes through the canonical broker delete (unregisters the project — firing
        /// ProjectRemoved so the code-graph watcher drops it — evicts its cg rows, records activity),
        /// then refreshes the start screen. The dialog's checkbox (unchecked by default) also deletes
        /// the on-disk .claude/project.json; otherwise it is kept. Tasks are never deleted.
        /// </summary>
        private void OnStartScreenProjectDeleteRequested(object sender, string projectId)
        {
            ConfirmAndDeleteProject(this, projectId);
        }

        /// <summary>
        /// The one project-delete confirmation (Home cards, Browse All rows and the project settings form's
        /// Danger zone; ticket e20e2ce0). Returns true when the project was deleted.
        /// </summary>
        private bool ConfirmAndDeleteProject(System.Windows.Forms.IWin32Window owner, string projectId)
        {
            if (string.IsNullOrEmpty(projectId)) return false;

            var broker = _mcpServer?.Broker;
            if (broker == null) return false;

            string name = broker.GetProjectsList()?.FirstOrDefault(p => p.Id == projectId)?.Name ?? projectId;

            // TaskDialog, not MessageBox: its verification checkbox replaces the retired Project
            // Manager dialog's separate "Remove" / "Delete Config" buttons.
            var deleteButton = new TaskDialogButton("Delete");
            var cancelButton = TaskDialogButton.Cancel;
            var page = new TaskDialogPage
            {
                Caption = "Delete Project",
                Heading = $"Delete project '{name}' from MultiTerminal?",
                Text = "The project is unregistered and its code-graph data removed.",
                Icon = TaskDialogIcon.Warning,
                DefaultButton = cancelButton,
                Verification = new TaskDialogVerificationCheckBox("Also delete the project's .claude/project.json config"),
            };

            // GitHub #102 (Owner decision): ask about the tasks; keeping them is the default.
            int taskCount = broker.GetTasks(projectId)?.Count ?? 0;
            var keepTasks = new TaskDialogRadioButton($"Keep its {taskCount} task{(taskCount == 1 ? "" : "s")} (they come back if you restore the project)") { Checked = true };
            var deleteTasks = new TaskDialogRadioButton($"Also delete its {taskCount} task{(taskCount == 1 ? "" : "s")}");
            if (taskCount > 0)
            {
                page.RadioButtons.Add(keepTasks);
                page.RadioButtons.Add(deleteTasks);
            }
            page.Buttons.Add(deleteButton);
            page.Buttons.Add(cancelButton);
            var ownerHandle = owner?.Handle ?? Handle;
            if (TaskDialog.ShowDialog(ownerHandle, page) != deleteButton) return false;
            bool deleteLocalConfig = page.Verification.Checked;

            var result = broker.DeleteProject(projectId, "ui", deleteLocalConfig: deleteLocalConfig, deleteTasks: taskCount > 0 && deleteTasks.Checked);
            if (!result.Success)
            {
                MessageBox.Show(
                    owner ?? DialogOwner(),
                    result.Error ?? "Failed to delete project.",
                    "Delete Project",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }

            ProjectSettings.ProjectSettingsForm.CloseForDeletedProject(projectId);
            if (_currentProject?.Id == projectId)
            {
                _currentProject = null;
                RefreshDashboardProjectInfo();
            }
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
                doc.RefreshStartScreenProjects();
            return true;
        }

        private ProjectSettings.ProjectSettingsContext _projectSettingsContext;

        /// <summary>
        /// Opens the project settings form (ticket e20e2ce0) for <paramref name="projectId"/>: the gear on a
        /// terminal's status bar, on a Home card and on a Browse All row all come here.
        /// </summary>
        internal void OpenProjectSettings(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId) || _sharedProjectDatabase == null || _projectService == null)
                return;

            if (_projectSettingsContext == null)
            {
                var host = new ProjectSettings.ProjectSettingsHost(
                    _mcpServer?.Broker, _projectService, _sharedProjectDatabase, () => _gatewayService, _debugLogService);
                _projectSettingsContext = new ProjectSettings.ProjectSettingsContext
                {
                    ProjectDb = _sharedProjectDatabase,
                    Service = new ProjectSettingsService(_sharedProjectDatabase, _projectService, host),
                    Gateway = () => _gatewayService,
                    SyncMcpConfig = SyncProjectMcpConfig,
                    DeleteProject = ConfirmAndDeleteProject,
                    RelocateProject = RelocateProject,
                    ProjectSaved = RefreshAfterProjectSettingsSaved,
                    Log = _debugLogService,
                };
            }

            ProjectSettings.ProjectSettingsForm.Open(this, projectId, _projectSettingsContext, _currentTheme.IsDark);
        }

        /// <summary>
        /// Move Project (ticket 6f879683), from the settings form's Paths section. <paramref name="moveFolder"/>
        /// true: the Owner picks where the folder goes and MT moves it. False ("Folder was moved…"): the Owner
        /// picks where it already is. Checks first and shows every reason it cannot go ahead, confirms, runs the
        /// move behind a progress window, then shows what was done. Returns true when the folder changed.
        /// </summary>
        private bool RelocateProject(System.Windows.Forms.IWin32Window owner, string projectId, bool moveFolder)
        {
            var project = _sharedProjectDatabase?.GetRichProject(projectId);
            if (project == null || string.IsNullOrWhiteSpace(project.Path))
                return false;

            string currentName = Path.GetFileName(project.Path.TrimEnd('\\', '/'));
            string newRoot;
            using (var picker = new FolderBrowserDialog
            {
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                Description = moveFolder
                    ? $"Choose where to move '{project.Name}'. It will be moved into a folder named '{currentName}' there."
                    : $"Choose the folder '{project.Name}' is in now.",
            })
            {
                if (picker.ShowDialog(owner) != DialogResult.OK || string.IsNullOrWhiteSpace(picker.SelectedPath))
                    return false;
                newRoot = moveFolder ? Path.Combine(picker.SelectedPath, currentName) : picker.SelectedPath;
            }

            var service = new ProjectRelocationService(BuildRelocationHost());
            var problems = service.Check(project, newRoot, moveFolder);
            if (problems.Count > 0)
            {
                MessageBox.Show(owner, string.Join(Environment.NewLine + Environment.NewLine, problems),
                    moveFolder ? "Cannot move the project" : "Cannot use that folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            string from = RelocationPaths.Normalize(project.Path);
            string to = RelocationPaths.Normalize(newRoot);
            string question = moveFolder
                ? $"Move '{project.Name}'{Environment.NewLine}from  {from}{Environment.NewLine}to    {to}?{Environment.NewLine}{Environment.NewLine}"
                  + (ProjectRelocationService.SameVolume(from, to)
                      ? "Both are on the same drive, so this is a quick rename."
                      : $"This copies the folder to the other drive and checks the copy. The original is kept, renamed to '{Path.GetFileName(from)}{ProjectRelocationService.KeptSuffix}', for you to delete later.")
                : $"Point '{project.Name}' at{Environment.NewLine}{to}{Environment.NewLine}instead of{Environment.NewLine}{from}?";
            if (MessageBox.Show(owner, question, moveFolder ? "Move project" : "Folder was moved", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return false;

            var result = Dialogs.MoveProjectProgressForm.Run(owner, moveFolder ? "Moving project" : "Updating project folder",
                (progress, cancel) => moveFolder ? service.Move(project, newRoot, progress, cancel) : service.Repoint(project, newRoot, progress));
            if (result == null)
                return false;

            _debugLogService?.Info("MoveProject", $"{project.Name} ({project.Id}) {from} -> {to}: "
                + (result.Succeeded ? "moved" : "not moved") + ". " + string.Join(" ", result.Done.Concat(result.Refusals).Concat(result.Warnings)));

            var summary = new System.Text.StringBuilder();
            if (result.Succeeded)
            {
                summary.AppendLine($"'{project.Name}' is now in {to}.").AppendLine();
                foreach (var line in result.Done) summary.AppendLine("• " + line);
            }
            else
            {
                foreach (var line in result.Refusals) summary.AppendLine(line);
            }

            if (result.Warnings.Count > 0)
            {
                summary.AppendLine().AppendLine("Needs a look:");
                foreach (var line in result.Warnings) summary.AppendLine("• " + line);
            }

            MessageBox.Show(owner, summary.ToString().TrimEnd(), result.Succeeded ? "Project moved" : "Project not moved",
                MessageBoxButtons.OK, result.Succeeded && result.Warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return result.Succeeded;
        }

        /// <summary>The running app's side of a Move Project: open panes, Claude roots, watchers and refresh.</summary>
        private RelocationHost BuildRelocationHost()
        {
            // Read live on the UI thread each time, so the check the move runs after the confirmation sees a
            // terminal opened while the dialog was up (pipeline Run 1). The worker Invokes; the UI thread is
            // pumping the progress dialog.
            IReadOnlyList<RelocationPane> ReadPanes() => _gridManager.GetAllTerminalDocuments()
                .Select(d => new RelocationPane(d.Text, d.LaunchProjectId, SafeWorkingDirectory(d)))
                .ToList();

            return new RelocationHost
            {
                GetPanes = () => InvokeRequired ? (IReadOnlyList<RelocationPane>)Invoke(new Func<IReadOnlyList<RelocationPane>>(ReadPanes)) : ReadPanes(),
                ClaudeConfigRoots = ClaudeProfileResolver.GetAllRoots(),
                PauseWatchers = () => _codeGraphWatcher?.Stop(),
                ResumeWatchers = () => _codeGraphWatcher?.Start(),
                ProjectChanged = id => Invoke(new Action(() =>
                {
                    _mcpServer?.Broker?.RefreshProjectAfterRelocation(id);
                    _projectService?.RaiseProjectRelocated(id);
                    RefreshAfterProjectSettingsSaved(id);
                })),
            };

            static string SafeWorkingDirectory(TerminalDocument doc)
            {
                try { return doc.GetWorkingDirectory(); }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException) { return null; }
            }
        }

        /// <summary>
        /// The settings form's "Sync MCP config": syncs the gateway profile and removes a stale
        /// {sourcePath}/.mcp.json (what the retired Project pane called "Write .mcp.json"). Null on success.
        /// </summary>
        private string SyncProjectMcpConfig(string projectId, string sourcePath)
        {
            if (_mcpConfigService == null) return "MCP config service not available";
            try
            {
                _mcpConfigService.EnsureMcpConfigsForProject(projectId, sourcePath);
                return null;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"SyncProjectMcpConfig failed for {projectId}: {ex.Message}");
                return ex.Message;
            }
        }

        /// <summary>
        /// After a project settings save (ticket e20e2ce0): everything on screen that shows the project
        /// re-reads it. The header and the Home/Browse All lists; each terminal's status bar (name and
        /// description come from the project rows); MainForm's own copy. Launch-time settings (profile,
        /// terminal, quiet start, MCP) are read at the next launch, so nothing running is restarted.
        /// </summary>
        private void RefreshAfterProjectSettingsSaved(string projectId)
        {
            if (_currentProject?.Id == projectId)
            {
                _currentProject = _sharedProjectDatabase?.GetRichProject(projectId) ?? _currentProject;
                RefreshDashboardProjectInfo();
            }
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                doc.RefreshStartScreenProjects();
                doc.UpdateStatusBar();
            }
            // The Repository URL or the watch mode may have changed (task e4924065).
            RefreshGitHubBands(projectId);
        }

        /// <summary>
        /// Handles a project selection from the start screen.
        /// Loads the project, builds the Claude Code launch command, updates last_opened_at,
        /// then calls StartTerminal() on the source document.
        /// </summary>
        private void OnStartScreenProjectLaunched(object sender, StartScreenLaunchEventArgs e)
        {
            _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] ===== ENTER ===== projectId='{e?.ProjectId}'");
            if (sender is not TerminalDocument doc)
            {
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] sender is not TerminalDocument: {sender?.GetType().Name ?? "null"}");
                return;
            }
            _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] sender doc: DocId='{doc.DocId}' InstanceId={doc.InstanceId} HashCode={doc.GetHashCode()} CustomTitle='{doc.CustomTitle}' TabText='{doc.TabText}' Text='{doc.Text}'");

            try
            {
                var project = _sharedProjectDatabase?.GetRichProject(e.ProjectId);
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] _sharedProjectDatabase.GetRichProject('{e.ProjectId}') returned: {(project == null ? "NULL" : $"id='{project.Id}' name='{project.Name}' sourcePath='{project.SourcePath}' path='{project.Path}'")}");
                if (project == null)
                {
                    _debugLogService?.Warning("StartScreen", $"Project not found: {e.ProjectId}");
                    return;
                }

                // Sanity check: requested ID must equal returned ID
                if (!string.Equals(project.Id, e.ProjectId, StringComparison.Ordinal))
                {
                    _debugLogService?.Warning("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] *** ID MISMATCH *** requested='{e.ProjectId}' returned='{project.Id}' name='{project.Name}'");
                }

                // GitHub #95: the project may already be open in another pane. Asked first, before the
                // profile, the session choice or anything registered, so Switch and Cancel change nothing.
                // After Switch the launching pane is left as it is (still on its start screen): sending it
                // Home again would refocus its window over the pane just brought forward.
                var alreadyOpen = ConfirmLaunchWhenProjectAlreadyOpen(doc, project);
                if (alreadyOpen == AlreadyOpenAnswer.Cancelled)
                {
                    doc.ShowStartScreen();
                    return;
                }
                if (alreadyOpen == AlreadyOpenAnswer.Switched)
                    return;

                // Claude profile (ticket c8ee0eec): the chosen card's project profile, read from the
                // database, never one the pane ran under before. Decided before anything is stamped,
                // built or registered, so a refused launch changes nothing.
                if (!TryGetLaunchClaudeProfile(project.Id, null, $"project '{project.Name}'", out var claudeProfile))
                {
                    doc.ShowStartScreen();
                    return;
                }

                // Update last opened timestamp — best-effort and off the UI thread. The stamp
                // is cosmetic recency metadata; a busy multiterminal.db (e.g. a code-graph
                // reindex holding the write lock for seconds) must not abort the launch (93ad8184).
                StampLastOpenedBestEffort(project);

                // Resolve terminal kind. Explicit override from the start-screen split-button
                // dropdown wins; otherwise fall back to the project's stored default (normalized).
                var kind = !string.IsNullOrEmpty(e.TerminalKindOverride)
                    ? TerminalKindHelper.ParseOrDefault(e.TerminalKindOverride)
                    : TerminalKindHelper.ParseOrDefault(project.DefaultTerminal);
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] Resolved kind='{kind}' (override='{e.TerminalKindOverride ?? "(none)"}' projectDefault='{project.DefaultTerminal ?? "(none)"}')");

                // Identity: team lead if set; else the Codex default agent; else the project name,
                // made unique by the broker (task 6a8d029f — see TryResolveProjectLaunchIdentity).
                // Resolved before BuildCommand since task ec2ed636, so the launch prompt can prefill
                // "New session" with the name this launch would use. It only reads (the census), so
                // the move changes nothing else; a census failure now just stops before the Codex
                // config write instead of after it.
                bool isTeamLead = !string.IsNullOrEmpty(project.TeamLead);
                if (!TryResolveProjectLaunchIdentity(kind, project, out var launchIdentity, out string censusError))
                {
                    doc.ShowStartScreen();
                    ShowReservedCensusFailed(censusError);
                    return;
                }

                // New session, continue the last one, or resume a picked one (task ec2ed636). Claude only;
                // Shift skips the prompt. Cancel returns the pane to its start screen with nothing launched
                // or registered. Restored panes need no exception: they come back on the start screen
                // and launch only when the user clicks a project, which is an ordinary launch.
                if (!TryChooseLaunchSession(doc, kind, project, launchIdentity.Name, out var resumeSession, out string chosenName, out var helpersToResume))
                {
                    doc.ShowStartScreen();
                    return;
                }
                // The cwd came out of a transcript, so it is untrusted: re-validate it against the project
                // root here, on the string alone, before any filesystem call or launch (pipeline Run 1).
                // The catalog validated it too; this is the check that actually stands in front of the launch.
                string resumeCwd = null;
                if (resumeSession != null)
                {
                    resumeCwd = SessionCatalog.ValidateResumeCwd(GetLaunchableProjectRoot(project), resumeSession.Entry.Cwd, resumeSession.Entry.WorktreeBase);
                    if (resumeCwd == null)
                    {
                        _debugLogService?.Warning("LaunchSession", $"Project '{project.Name}': resume of {resumeSession.Entry.SessionId} refused, cwd is not the project root or one of its worktrees");
                        doc.ShowStartScreen();
                        MessageBox.Show(
                            $"This session ran in a folder that is not this project's folder or one of its worktrees:\n{resumeSession.Entry.Cwd}\n\nOnly local folders inside the project can be resumed from. Nothing was launched.",
                            "Resume Session", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (!Directory.Exists(resumeCwd))
                    {
                        // Listed sessions had an existing cwd when the catalog was read; a worktree can be
                        // removed while the prompt is open. Claude could not find the session from anywhere else.
                        doc.ShowStartScreen();
                        MessageBox.Show(
                            $"The folder this session ran in no longer exists:\n{resumeCwd}\n\nClaude can only resume a session from the folder it ran in. Nothing was launched.",
                            "Resume Session", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }

                // Build launch command for the chosen kind. BuildCommand dispatches to
                // BuildClaudeCommand/BuildCodexCommand; the Codex path also refreshes
                // ~/.codex/config.toml + writes the launcher scaffolding as a side-effect.
                // A resume starts in the session's own last cwd (the flags depend on it) with
                // --resume <id>; the command builder validates the id as a GUID.
                // The model is the configured one for a resume too (Owner decision 2026-11-03): a resumed session
                // would otherwise keep the model stored in its transcript.
                var projectModel = DecideLaunchClaudeModel(ClaudeModelRole.ProjectPane, project.Id, null, null, $"project '{project.Name}'");
                var launchCmd = resumeSession == null
                    ? Services.LaunchCommandBuilder.BuildCommand(kind, project, model: projectModel.Model)
                    : Services.LaunchCommandBuilder.BuildCommand(kind, project, resumeCwd, resumeSession.Entry.SessionId, projectModel.Model);
                // Bootstrap gate — see HandleBootstrapErrorIfAny for rationale.
                if (HandleBootstrapErrorIfAny(launchCmd, onBeforeDialog: () => doc.ShowStartScreen()))
                    return;

                string launchDir = launchCmd.WorkingDirectory;
                string autoRunCommand = launchCmd.AutoRunCommand;
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] LaunchCommandBuilder: workingDir='{launchDir}' autoRun='{autoRunCommand}' for project name='{project.Name}' id='{project.Id}' kind='{kind}'");

                // Last check before a resume is registered and started (pipeline Run 1): the live set is
                // rebuilt and the transcript re-stated NOW, because the dialog's (and the bootstrap gate's)
                // modal loops let other panes launch, report a session, or write in the meantime.
                if (resumeSession != null)
                {
                    DateTime? transcriptWriteUtc = TryGetTranscriptWriteUtc(resumeSession.Entry.TranscriptPath);

                    string recheck = LaunchSessionChoiceModel.RecheckResume(resumeSession, CollectLiveSessionStates(doc), transcriptWriteUtc);
                    if (recheck != null)
                    {
                        _debugLogService?.Warning("LaunchSession", $"Project '{project.Name}': resume of {resumeSession.Entry.SessionId} aborted at the pre-launch recheck: {recheck}");
                        doc.ShowStartScreen();
                        MessageBox.Show(
                            $"{recheck}\n\nResuming a session that is still open makes two Claude processes write one transcript, which corrupts it. Nothing was launched; launch the project again to choose.",
                            "Resume Session", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }

                // Register terminal before starting (start screen tabs are unregistered).
                // Restored panes come back on the start screen, so they launch through here too.
                // Every arm uses doc.LaunchNonce as it stands: nothing rotates it between here and
                // StartTerminal.
                string terminalName = launchIdentity.Name;
                if (chosenName != null)
                {
                    // A resume, or a new session the user renamed in the prompt (task ec2ed636). When the
                    // chosen name is the project-derived identity it keeps 6a8d029f's fail-closed path
                    // (pipeline Run 1); with no broker any chosen name is refused, never started unregistered.
                    switch (LaunchSessionChoiceModel.RouteChosenName(launchIdentity.IsProjectDerived, launchIdentity.Name, chosenName, _mcpServer?.Broker != null))
                    {
                        case ChosenNameRegistration.ProjectIdentityFailClosed:
                            isTeamLead = false; // a project-derived identity never has a team lead
                            if (!TryRegisterProjectIdentity(doc.DocId, chosenName, doc.LaunchNonce, out terminalName, out string chosenRefusal))
                            {
                                doc.ShowStartScreen();
                                ShowProjectIdentityRefused(chosenName, chosenRefusal);
                                return;
                            }
                            break;
                        case ChosenNameRegistration.RefuseNoBroker:
                            _debugLogService?.Warning("LaunchSession", $"Chosen name '{chosenName}' not registered; launch refused: no broker");
                            doc.ShowStartScreen();
                            ShowProjectIdentityRefused(chosenName, Services.ProjectLaunchIdentity.BrokerUnavailableMessage);
                            return;
                        default:
                            // A held name comes back suffixed.
                            terminalName = RegisterChosenLaunchName(doc, project, chosenName, out isTeamLead);
                            break;
                    }
                }
                // A project-derived launch enters even with no broker so it is refused, not started
                // under an unregistered name (Run 3). It never has a team lead, so the picker below,
                // which needs the broker, is not reached for it.
                else if (_mcpServer?.Broker != null || launchIdentity.IsProjectDerived)
                {
                    // Check if this identity is already active in another terminal
                    if (isTeamLead)
                    {
                        // RAW view for the same reason as PreRegisterTerminal: a held-but-hidden
                        // name must still count as in use, or we skip the IdentityPicker and let the
                        // launch be refused instead (task d1151661).
                        var activeTerminals = _mcpServer.Broker.GetAllConnectedTerminals();
                        bool nameInUse = activeTerminals.Any(t =>
                            t.Name.Equals(terminalName, StringComparison.OrdinalIgnoreCase) &&
                            t.IsConnected &&
                            !string.IsNullOrEmpty(t.DocId) &&
                            !t.DocId.Equals(doc.DocId, StringComparison.OrdinalIgnoreCase));

                        if (nameInUse)
                        {
                            var identities = GetAvailableIdentities(launchDir);
                            using var picker = new Dialogs.IdentityPickerDialog(terminalName, identities, _currentTheme);
                            if (picker.ShowDialog(DialogOwner()) == DialogResult.OK)
                            {
                                terminalName = picker.SelectedIdentity;
                                isTeamLead = false; // Alternative identity, not the designated team lead
                            }
                            else
                            {
                                return; // User cancelled
                            }
                        }
                    }

                    // Codex non-team-lead launches route through RegisterTerminalUnique
                    // so the probe-then-register race (adversary HIGH from Run 3) is
                    // closed: the broker locks around probe + register, and if a
                    // concurrent launch took the name since our resolve, we get a
                    // fresh suffix atomically. Team-lead path keeps the existing
                    // IdentityPickerDialog flow (dialog is authoritative).
                    // Run 5: both arms used to DISCARD the RegisterResult. Since gate (4) made
                    // registration fallible for real names, a refusal left no broker row bound to this
                    // doc while execution carried straight on into StartTerminal with MULTITERMINAL_NAME
                    // set to the refused name — a correctly-titled tab that no message can reach, with
                    // nothing logged. PreRegisterTerminalWithName is the one site that already handled
                    // this properly (check Success, else fall back to an unnamed pre-registration), so
                    // route through it rather than re-implementing the check three times.
                    // 6a8d029f: a project-derived identity is the exception — it fails closed instead
                    // of falling back (TryRegisterProjectIdentity).
                    if (launchIdentity.IsProjectDerived)
                    {
                        if (!TryRegisterProjectIdentity(doc.DocId, terminalName, doc.LaunchNonce, out terminalName, out string refusal))
                        {
                            doc.ShowStartScreen();
                            ShowProjectIdentityRefused(launchIdentity.Name, refusal);
                            return;
                        }
                    }
                    else
                    {
                        // Unlike the other two project launch sites, atomicity here is not just the
                        // rule's RegisterUnique: Codex also stays atomic after an IdentityPicker swap to
                        // an alternative name, as it was before 6a8d029f.
                        bool atomicUniqueness = launchIdentity.RegisterUnique || kind == TerminalKind.Codex;
                        terminalName = PreRegisterTerminalWithName(
                            doc.DocId,
                            terminalName,
                            isTeamLead,
                            atomicUniqueness: atomicUniqueness,
                            launchNonce: doc.LaunchNonce);
                    }
                }

                // Sync MCP configs: gateway-aware path if available, else standard path.
                // Skip when launchDir is the user-profile fallback so a broken project path can't
                // mutate ~/.mcp.json.
                // A resume's cwd can be a worktree or a subfolder of one (task ec2ed636): sync the
                // project's own root instead, so no .mcp.json is written into that folder.
                string gatewayProfile = null;
                string mcpConfigDir = resumeSession == null ? launchDir : GetLaunchableProjectRoot(project);
                if (mcpConfigDir != null && Services.LaunchCommandBuilder.IsDistinctProjectRoot(project, mcpConfigDir))
                {
                    try
                    {
                        if (_mcpConfigService != null)
                        {
                            _mcpConfigService.EnsureMcpConfigsForProjectWithGateway(project.Id, mcpConfigDir, project.Name);
                            gatewayProfile = ResolveGatewayProfile(project);
                        }
                    }
                    catch (Exception ex) { _debugLogService?.Error("StartScreen", $"MCP config sync failed: {ex.Message}"); }
                }

                // AC7 launch-root strategy (task c6ed236c): spawn at repo root, in-shell
                // cd narrows to the worktree. Falls through to launchDir on no worktree.
                // The project card names an explicit destination, so the override only
                // applies when the agent's active task lives in THIS project (f1f74a8f).
                string spawnDir = ResolveSpawnDir(terminalName, launchDir, out string taskWorktreePath, explicitTargetDir: launchDir);
                // A resume keeps the session's own cwd (task ec2ed636). explicitTargetDir alone does not
                // guarantee that: when the cwd is inside the active task's repo, ResolveSpawnDir returns
                // the REPO ROOT, and Claude finds a session only from the directory it ran in, so a
                // worktree session would fail with "No conversation found". The task worktree env var
                // (taskWorktreePath) is still set, as for any launch.
                if (resumeSession == null)
                    launchDir = spawnDir;

                _debugLogService?.Trace("StartScreen", $"Launching project '{project.Name}' in {launchDir}{(resumeSession == null ? string.Empty : $" resuming session {resumeSession.Entry.SessionId}")}");
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] Calling doc.StartTerminal: doc.DocId='{doc.DocId}' launchDir='{launchDir}' terminalName='{terminalName}' projectId='{project.Id}' projectName='{project.Name}' isTeamLead={isTeamLead} taskWorktreePath='{taskWorktreePath ?? "null"}'");
                // Extra Claude flags (ticket 5380b6fb), decided here and not where the command is built: only now is
                // terminalName the name the broker registered (a held name comes back suffixed, Vella-2), and the
                // agent row is picked by that name (pipeline Run 1, debugger).
                if (kind == TerminalKind.ClaudeCode)
                    autoRunCommand = WithLaunchExtraArgs(autoRunCommand, project.Id, null, terminalName, $"project '{project.Name}'", attended: true);
                doc.StartTerminal(launchDir, terminalName, autoRunCommand, projectId: project.Id, isTeamLead: isTeamLead, gatewayProfile: gatewayProfile, taskWorktreePath: taskWorktreePath, claudeProfile: claudeProfile,
                    resumeSessionId: resumeSession?.Entry.SessionId, launchKind: Services.PaneLaunchKind.From(kind),
                    subagentModel: kind == TerminalKind.ClaudeCode ? projectModel.SubagentModel : null);
                _debugLogService?.Trace("MainForm", $"#PROJ# [MainForm.OnStartScreenProjectLaunched] After StartTerminal: doc.CustomTitle='{doc.CustomTitle}' doc.TabText='{doc.TabText}' doc.Text='{doc.Text}'");

                GridLayoutManager.Surface(doc);
                doc.FocusTerminal();
                _lastActiveTerminal = doc;

                // Task 7d20e94c item 6: a RESUMED PM brings back the helpers it left open (the ticked ones
                // from the dialog, or all of them in Continue mode). A new session never does. Posted, so
                // this launch handler finishes first and the PM's own launch row exists to link to.
                if (resumeSession != null && helpersToResume.Count > 0)
                    QueueHelperResume(doc, project, resumeSession.Entry.SessionId, terminalName, helpersToResume);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"OnStartScreenProjectLaunched error: {ex.Message}");
                ReleaseGhostRegistration(doc.DocId, "StartScreen");
                doc.ShowStartScreen(); // Restore start screen so the tab isn't blank
                MessageBox.Show($"Failed to launch project: {ex.Message}", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>The answer to <see cref="ConfirmLaunchWhenProjectAlreadyOpen"/>.</summary>
        private enum AlreadyOpenAnswer
        {
            /// <summary>Not open elsewhere, or the Owner chose Open another: go on launching.</summary>
            Launch,

            /// <summary>The existing pane was brought forward. Leave the launching pane exactly as it is:
            /// sending it back to its start screen would refocus its window over the one just raised.</summary>
            Switched,

            /// <summary>Cancel: launch nothing.</summary>
            Cancelled,
        }

        /// <summary>
        /// GitHub #95: when <paramref name="project"/> is already open in another of the Owner's PM panes,
        /// asks whether to switch to it or open another. Not asked with Shift held (Shift means "launch, no
        /// questions", as for the session choice) or for a pane the startup restore already chose for.
        /// </summary>
        private AlreadyOpenAnswer ConfirmLaunchWhenProjectAlreadyOpen(TerminalDocument doc, Models.Project project)
        {
            if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift || _presetLaunchChoices.ContainsKey(doc.DocId))
                return AlreadyOpenAnswer.Launch;

            var open = FindPanesWithProjectOpen(project.Id, doc.DocId, out var panes);
            if (open.Count == 0)
                return AlreadyOpenAnswer.Launch;

            var target = panes.First(d => d.DocId == open[0].DocId);
            bool floating = target.DockState == DockState.Float;

            var switchTo = new TaskDialogCommandLinkButton("Switch to it", $"Bring \"{open[0].Title}\" to the front.");
            var another = new TaskDialogCommandLinkButton("Open another", "Launch a second pane on this project anyway.");
            var cancel = TaskDialogButton.Cancel;
            var page = new TaskDialogPage
            {
                Caption = "Project already open",
                Heading = $"{project.Name} is already open",
                Text = ProjectAlreadyOpen.Describe(open, floating),
                Icon = TaskDialogIcon.Information,
                AllowCancel = true,
                DefaultButton = switchTo,
            };
            page.Buttons.Add(switchTo);
            page.Buttons.Add(another);
            page.Buttons.Add(cancel);

            var choice = TaskDialog.ShowDialog(this, page);
            _debugLogService?.Info("MainForm", $"Project '{project.Name}' already open in '{open[0].Title}' ({open.Count} pane(s)): {(choice == switchTo ? "switch" : choice == another ? "open another" : "cancel")}");

            if (choice == another)
                return AlreadyOpenAnswer.Launch;
            if (choice != switchTo)
                return AlreadyOpenAnswer.Cancelled;

            // The question was modal: the pane may have closed or gone back to Home meanwhile. Switch to
            // whichever pane still has the project open; if none does, there is nothing to switch to.
            var stillOpen = FindPanesWithProjectOpen(project.Id, doc.DocId, out var panesNow);
            if (stillOpen.Count == 0)
                return AlreadyOpenAnswer.Cancelled;
            BringPaneToFront(panesNow.First(d => d.DocId == stillOpen[0].DocId));
            return AlreadyOpenAnswer.Switched;
        }

        /// <summary>
        /// <c>POST /api/projects/{id}/open</c> (MT Conductor, ClarionLive#83). On the UI thread: when a PM
        /// pane has the project open, bring the first one to the front (the same pane the "already open"
        /// question's Switch picks); otherwise post a launch on a Home tab, exactly as the header's Launch
        /// Project does, and answer at once. The launch is posted rather than run inside this call because
        /// it can show modal questions (the session choice, a profile refusal), and a REST caller must not
        /// be held open until the Owner answers them.
        /// </summary>
        private async Task<ProjectOpenOutcome> OnProjectOpenRequested(string projectId)
        {
            // Posted with a time limit (review of PR #103): a stalled UI thread answers "busy" instead of
            // holding the HTTP request, and work abandoned at the limit never runs late.
            if (IsDisposed || !IsHandleCreated)
                return new ProjectOpenOutcome(ProjectOpenResult.Failed, projectId, Error: "MultiTerminal's window is not ready yet.");
            var (ran, result) = await Services.UiThreadCall.RunAsync<ProjectOpenOutcome>(
                work => BeginInvoke(work), () => OpenProjectOnUiThread(projectId), Services.UiThreadCall.DefaultTimeout).ConfigureAwait(false);
            return ran ? result : new ProjectOpenOutcome(ProjectOpenResult.Failed, projectId, Error: "MultiTerminal is busy; try again.");
        }

        /// <summary>
        /// Asks the Owner, on the UI thread, whether MT may make this fork (task 5268da3a). True only when they
        /// pressed "Make the fork"; null when MT could not ask.
        /// </summary>
        private async Task<bool?> ConfirmForkAsync(Services.GitHubForkQuestion question, System.Threading.CancellationToken cancel)
        {
            if (IsDisposed || !IsHandleCreated)
                return null;

            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dialogs.ForkConfirmDialog window = null;
            var (ran, _) = await Services.UiThreadCall.RunAsync(
                work => BeginInvoke(work),
                () =>
                {
                    var shown = new Dialogs.ForkConfirmDialog(question);
                    window = shown;
                    shown.FormClosed += (_, _) =>
                    {
                        answer.TrySetResult(shown.Approved);
                        shown.Dispose();
                    };
                    // Not modal and not owned: MT stays usable, and a minimized MT does not hide the question.
                    var area = Screen.FromControl(this).WorkingArea;
                    shown.Location = new Point(area.Left + (area.Width / 3), area.Top + (area.Height / 3));
                    shown.Show();
                    Terminal.NativeMethods.FlashTaskbarUntilForeground(shown.Handle);
                    return true;
                },
                Services.UiThreadCall.DefaultTimeout).ConfigureAwait(false);

            // Not shown in time: a stalled UI thread may still show it, so a close is queued behind that.
            void CloseWindow()
            {
                answer.TrySetResult(false); // a no from here on, even if the UI thread never gets to the close
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (window != null && !window.IsDisposed) window.Close();
                    }));
                }
                catch (InvalidOperationException)
                {
                    // MT is closing; the window goes with it.
                }
            }

            if (!ran)
            {
                CloseWindow();
                return null;
            }

            using var stop = cancel.Register(CloseWindow);
            return await answer.Task.ConfigureAwait(false);
        }

        // Launches started by POST /api/projects/{id}/open that have not finished yet (review of PR #103).
        private readonly Services.ProjectOpenGate _restOpenLaunches = new Services.ProjectOpenGate();

        /// <summary>The UI-thread half of <see cref="OnProjectOpenRequested"/>.</summary>
        private ProjectOpenOutcome OpenProjectOnUiThread(string projectId)
        {
            var project = _sharedProjectDatabase?.GetRichProject(projectId);
            if (project == null || !string.Equals(project.Id, projectId, StringComparison.Ordinal))
                return new ProjectOpenOutcome(ProjectOpenResult.NotFound, projectId);

            var open = FindPanesWithProjectOpen(project.Id, launchingDocId: null, out var panes);
            if (open.Count > 0)
            {
                var target = panes.First(d => d.DocId == open[0].DocId);
                bool floating = target.DockState == DockState.Float;
                BringPaneToFront(target);
                _debugLogService?.Info("MainForm", $"open project '{project.Name}' over REST: focused '{open[0].Title}' ({open.Count} pane(s))");
                return new ProjectOpenOutcome(ProjectOpenResult.Focused, project.Id, project.Name,
                    PaneTitle: open[0].Title, Floating: floating, OtherPanes: open.Count - 1);
            }

            string id = project.Id;
            // One launch per project at a time (review of PR #103): the launch can wait in modal questions, whose
            // message loop serves the next request; a second request joins the first instead of posting another
            // launch onto the same Home tab.
            if (!_restOpenLaunches.TryBegin(id))
            {
                _debugLogService?.Info("MainForm", $"open project '{project.Name}' over REST: a launch is already under way; not starting another");
                return new ProjectOpenOutcome(ProjectOpenResult.Launching, project.Id, project.Name);
            }

            _debugLogService?.Info("MainForm", $"open project '{project.Name}' over REST: not open, launching on a Home tab");
            try
            {
                BeginInvoke(new Action(() =>
                {
                    bool paneLaunched = false;
                    try
                    {
                        if (WindowState == FormWindowState.Minimized)
                            WindowState = FormWindowState.Normal;
                        Activate();
                        FlashIfNotForeground();
                        RunOnHomeTab((sender, _) =>
                        {
                            OnStartScreenProjectLaunched(sender, new StartScreenLaunchEventArgs(id));
                            paneLaunched = sender is TerminalDocument started && !started.IsDisposed && started.IsTerminalStarted;
                            // Give the launched pane the green border (review of PR #104): Activate() above queued the
                            // activation focus restore, which focuses the bordered pane, and the border may still be on
                            // the pane that had it before.
                            if (sender is TerminalDocument launched && !launched.IsDisposed && launched.IsTerminalStarted)
                            {
                                foreach (var termDoc in _dockPanel.Contents.OfType<TerminalDocument>())
                                    termDoc.SetFocusBorder(termDoc == launched);
                                _lastActiveTerminal = launched;
                            }
                        });
                    }
                    finally
                    {
                        ReleaseRestOpenWhenOpen(id, paneLaunched);
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                _restOpenLaunches.End(id);
                throw;
            }

            return new ProjectOpenOutcome(ProjectOpenResult.Launching, project.Id, project.Name);
        }

        /// <summary>
        /// Keeps the REST open's gate for <paramref name="projectId"/> until the launched pane counts as open (its
        /// terminal runs), so a request queued behind the launch focuses it instead of launching a second pane
        /// (live test N, 2026-11-27: TestB and TestB-2). Checked every half second; released at once when nothing
        /// was launched, and after <see cref="Services.ProjectOpenGate.MaxHoldAfterLaunch"/> at the latest.
        /// </summary>
        private void ReleaseRestOpenWhenOpen(string projectId, bool paneLaunched)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // A failed pane lookup counts as "not open", so the time limit still releases the gate: an exception
            // here would otherwise leave it held for the rest of the run (and a throwing timer ticking forever).
            bool Ready()
            {
                if (IsDisposed) return true;
                bool open;
#pragma warning disable CA1031 // any failure of the lookup must still let the gate go
                try { open = FindPanesWithProjectOpen(projectId, launchingDocId: null, out _).Count > 0; }
                catch (Exception ex)
                {
                    open = false;
                    _debugLogService?.Warning("MainForm", $"open project over REST: open-pane check failed ({ex.Message}); the gate is released at the time limit");
                }
#pragma warning restore CA1031
                return Services.ProjectOpenGate.MayRelease(open, paneLaunched, watch.Elapsed);
            }

            if (Ready())
            {
                _restOpenLaunches.End(projectId);
                return;
            }

            // Disposed by its own Tick once the gate is released; the latest is MaxHoldAfterLaunch from now.
#pragma warning disable CA2000
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
#pragma warning restore CA2000
            timer.Tick += (_, _) =>
            {
                if (!Ready()) return;
                timer.Stop();
                timer.Dispose();
                _restOpenLaunches.End(projectId);
            };
            timer.Start();
        }

        /// <summary>
        /// Flashes MT's taskbar button when an Activate() did not bring it to the front (live test N, 2026-11-27).
        /// Windows lets a background app take the foreground only in some cases; the REST open promised the
        /// pane comes forward "or MT flashes in the taskbar", and nothing flashed. Stops once MT is in front.
        /// </summary>
        private void FlashIfNotForeground()
        {
            if (!IsHandleCreated || IsDisposed) return;
            // Any MT window in front (the main window or a floating pane's) counts.
            if (Terminal.NativeMethods.ForegroundBelongsToThisProcess()) return;
            Terminal.NativeMethods.FlashTaskbarUntilForeground(Handle);
        }

        /// <summary>
        /// <c>GET /api/projects/open-state</c>: on the UI thread, every project open in a PM pane and how many
        /// panes, by <see cref="ProjectAlreadyOpen.FindOpenPanes"/> (the rule the open and the "already open"
        /// question use).
        /// </summary>
        private async Task<IReadOnlyList<ProjectOpenState>> OnProjectOpenStateRequested()
        {
            // Null (the route answers 503) when the window is not ready or its UI thread does not answer in time.
            if (IsDisposed || !IsHandleCreated)
                return null;
            var (ran, state) = await Services.UiThreadCall.RunAsync<IReadOnlyList<ProjectOpenState>>(
                work => BeginInvoke(work), () => ProjectAlreadyOpen.OpenState(SnapshotOpenPaneFacts(out _)), Services.UiThreadCall.DefaultTimeout).ConfigureAwait(false);
            return ran ? state : null;
        }

        /// <summary>The panes other than <paramref name="launchingDocId"/> that have the project open
        /// (<see cref="ProjectAlreadyOpen.FindOpenPanes"/>), and every live pane they were picked from.
        /// <c>DockPanel.Contents</c> includes floating, auto-hidden and hidden panes.</summary>
        private IReadOnlyList<OpenPaneFacts> FindPanesWithProjectOpen(string projectId, string launchingDocId, out List<TerminalDocument> panes)
            => ProjectAlreadyOpen.FindOpenPanes(projectId, launchingDocId, SnapshotOpenPaneFacts(out panes));

        /// <summary>Every live pane and its <see cref="OpenPaneFacts"/>: the one snapshot the open, the
        /// open-state and the "already open" question all read, so they cannot disagree.</summary>
        private List<OpenPaneFacts> SnapshotOpenPaneFacts(out List<TerminalDocument> panes)
        {
            panes = _dockPanel.Contents.OfType<TerminalDocument>().Where(d => !d.IsDisposed).ToList();
            return panes.Select(d => new OpenPaneFacts(
                d.DocId, d.LaunchProjectId, d.LaunchRole, d.Terminal?.IsRunning == true, d.IsStartScreenVisible, d.TabText,
                d.LastLaunchArgs?.Kind)).ToList();
        }

        /// <summary>
        /// Shows <paramref name="pane"/> and gives it focus. The main window is restored if minimised (a
        /// floating window is owned by it, so it is hidden while the main window is minimised); a pane in a
        /// floating window then has that window restored and brought to the front.
        /// </summary>
        private void BringPaneToFront(TerminalDocument pane)
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
            FlashIfNotForeground();

            if (pane.DockState == DockState.Float && pane.Pane?.FloatWindow is Form floatWindow && !floatWindow.IsDisposed)
            {
                if (floatWindow.WindowState == FormWindowState.Minimized)
                    floatWindow.WindowState = FormWindowState.Normal;
                floatWindow.Activate();
            }

            pane.Activate();
            pane.FocusTerminal();
            _lastActiveTerminal = pane;

            // Activate() raises no ActiveDocumentChanged when the pane already was the dock panel's active
            // document (a click into another pane's terminal does not change it), so move the border here too.
            // Contents, not Documents: a floating pane is not a document.
            foreach (var termDoc in _dockPanel.Contents.OfType<TerminalDocument>())
                termDoc.SetFocusBorder(termDoc == pane);
        }

        /// <summary>
        /// The launch-time session choice for a project launch (task ec2ed636). Returns false when the
        /// user cancelled the prompt (launch nothing). Otherwise <paramref name="resume"/> is the session
        /// to resume (null = new session) and <paramref name="chosenName"/> the name to register
        /// (null = the normal project launch identity). The decision itself is
        /// <see cref="LaunchSessionChoiceModel.Decide"/>: non-Claude kinds, Shift and launch mode New
        /// never read the catalog; Continue resumes the newest resumable session or starts new when
        /// there is none; Ask shows <see cref="Dialogs.LaunchSessionDialog"/> only when there is
        /// something to resume.
        /// </summary>
        private bool TryChooseLaunchSession(TerminalDocument doc, TerminalKind kind, Models.Project project, string newSessionName,
            out LaunchSessionCandidate resume, out string chosenName, out IReadOnlyList<OpenHelper> helpersToResume)
        {
            resume = null;
            chosenName = null;
            helpersToResume = Array.Empty<OpenHelper>();

            // Task 3e1c09b8: the startup restore already chose for this pane (one session, its name and
            // its ticked helpers); it is used once. Everything after the choice is the ordinary launch.
            if (_presetLaunchChoices.Remove(doc.DocId, out var preset))
            {
                resume = preset.Candidate;
                chosenName = preset.Name;
                helpersToResume = preset.Helpers;
                _debugLogService?.Info("LaunchSession", $"Project '{project.Name}': startup restore resumes {resume?.Entry.SessionId} as '{chosenName}' with {helpersToResume.Count} helper(s)");
                return resume != null;
            }

            bool shiftHeld = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;
            var decision = LaunchSessionChoiceModel.Decide(
                kind == TerminalKind.ClaudeCode, shiftHeld, project.LaunchMode, () => LoadLaunchSessionChoices(project, doc));
            _debugLogService?.Info("LaunchSession",
                $"Project '{project.Name}': kind={kind} mode={project.LaunchMode} shift={shiftHeld} -> {decision.Action} (resumable={decision.Model?.Candidates.Count.ToString() ?? "not read"}, unknownPane={decision.Model?.HasUnknownPane})");

            if (decision.Action == LaunchSessionAction.New)
                return true;

            if (decision.Action == LaunchSessionAction.LoadFailed)
            {
                // Not the same as "nothing to resume" (pipeline Run 1): say so, and let the user choose
                // between a new session and launching nothing, in Ask and Continue mode alike.
                var answer = MessageBox.Show(DialogOwner(),
                    $"Could not read this project's session history:\n{decision.Model.LoadError}\n\nOK starts a new session. Cancel launches nothing.",
                    "Launch project", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                _debugLogService?.Info("LaunchSession", $"Project '{project.Name}': history unreadable; user chose {(answer == DialogResult.OK ? "new session" : "cancel")}");
                return answer == DialogResult.OK;
            }

            if (decision.Action == LaunchSessionAction.Resume)
            {
                resume = decision.Candidate;
                chosenName = LaunchSessionChoiceModel.DefaultNameFor(LaunchSessionChoice.ContinueLast, resume, newSessionName);

                // Continue mode has no dialog: every helper the session left open comes back (Owner
                // decision, task 7d20e94c); anything skipped is reported once afterwards.
                helpersToResume = decision.Model?.HelpersFor(resume) ?? Array.Empty<OpenHelper>();
                return true;
            }

            using var dialog = new Dialogs.LaunchSessionDialog(project.Name, decision.Model, newSessionName, _currentTheme, DateTime.UtcNow, decision.DefaultChoice);
            if (dialog.ShowDialog(DialogOwner()) != DialogResult.OK)
            {
                _debugLogService?.Info("LaunchSession", $"Project '{project.Name}': launch prompt cancelled; nothing launched");
                return false;
            }

            if (dialog.ModeToPersist is ProjectLaunchMode mode)
            {
                // Best-effort: a busy database must not cost the user the launch they just chose.
                try
                {
                    if (_sharedProjectDatabase != null && _sharedProjectDatabase.SetLaunchMode(project.Id, mode))
                        project.LaunchMode = mode;
                    else
                        _debugLogService?.Warning("LaunchSession", $"Launch mode '{mode}' was not saved for project '{project.Id}' (no database or no row)");
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("LaunchSession", $"Saving launch mode '{mode}' for project '{project.Id}' failed: {ex.Message}");
                }
            }

            if (dialog.Choice == LaunchSessionChoice.NewSession)
            {
                chosenName = dialog.NameWasEdited ? dialog.ChosenName : null;
                return true;
            }

            resume = dialog.SelectedCandidate;
            chosenName = dialog.ChosenName;
            helpersToResume = dialog.HelpersToResume ?? Array.Empty<OpenHelper>();
            return resume != null;
        }

        /// <summary>
        /// Posts <see cref="ResumeHelpersFor"/> for a PM that was just resumed (task 7d20e94c item 6), then
        /// shows ONE summary, and only when a helper was skipped or came back under another name. Runs
        /// only while <paramref name="pmDoc"/> is still running the launch that resumed
        /// <paramref name="pmSessionId"/>: a PM whose launch failed (a refused profile returns the pane to
        /// its start screen) or was replaced in the meantime takes no helpers with it.
        /// </summary>
        private void QueueHelperResume(TerminalDocument pmDoc, Models.Project project, string pmSessionId, string pmName, IReadOnlyList<OpenHelper> helpers)
        {
            if (!IsHandleCreated || IsDisposed)
                return;

            BeginInvoke(new Action(() =>
            {
                try
                {
                    if (pmDoc.IsDisposed || !pmDoc.IsTerminalStarted
                        || !string.Equals(pmDoc.LastLaunchArgs?.ResumeSessionId, pmSessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        _debugLogService?.Warning("LaunchSession", $"Helper resume for session {pmSessionId} not run: the PM pane is no longer running that launch.");
                        CloseUnusedRestorePanes(TakeHelperPlacement(pmDoc.DocId));
                        return;
                    }

                    var report = ResumeHelpersFor(pmDoc, project, helpers);
                    _debugLogService?.Info("LaunchSession", $"Helper resume for '{pmName}': {report.Resumed.Count} resumed, {report.Skipped.Count} skipped, {report.Renamed.Count} renamed.");
                    string summary = report.BuildSummary(pmName);
                    if (summary != null)
                        MessageBox.Show(DialogOwner(), summary, "Resume helpers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("LaunchSession", $"Helper resume for session {pmSessionId} failed: {ex.Message}");
                }
            }));
        }

        /// <summary>
        /// Reads the project's resumable sessions and the live set (task ec2ed636). Sessions held by a
        /// pane or helper are excluded by the catalog itself; the model applies the null-session pane
        /// rule (see <see cref="LaunchSessionChoiceModel"/>). Agent names come from session_agent_map
        /// (one snapshot query) and summaries from session_lineage, falling back to the transcript
        /// inside the catalog. Never throws: a failure is a model with
        /// <see cref="LaunchSessionChoiceModel.LoadFailed"/> set, which the caller reports instead of
        /// treating it as "nothing to resume". Runs on the UI thread, hence the wait cursor.
        /// </summary>
        private LaunchSessionChoiceModel LoadLaunchSessionChoices(Models.Project project, TerminalDocument launchingDoc)
        {
            var panes = new List<PaneSessionState>();
            var previousCursor = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                panes = CollectLiveSessionStates(launchingDoc);

                string projectRoot = GetLaunchableProjectRoot(project);
                if (projectRoot == null)
                    return new LaunchSessionChoiceModel(null, panes);

                // GitHub #97: the sessions offered are the ones under the project's own Claude profile. A
                // profile that cannot be honoured is a load failure the user is told about, never Default's list.
                var catalog = CreateSessionCatalog(project, out string catalogRefusal);
                if (catalog == null)
                    return LaunchSessionChoiceModel.ForLoadFailure(panes, catalogRefusal); // logged once by ClaudeProfileDataRoots
                var entries = catalog.List(projectRoot, LaunchSessionChoiceModel.LiveSessionIdsOf(panes), DateTime.UtcNow);

                // Task 7d20e94c: which helpers each offered session left open, from the launch record.
                // Looked up lazily per session and cached by the model (the dialog asks on a selection
                // change; Continue mode asks once for the session it resumes).
                // The launch record also decides whether a recently written session is "may be open
                // elsewhere": not when its last process died with a previous MT run (one query per
                // offered session, at most 15).
                var recorder = _paneLaunchRecorder;
                Func<string, PriorLaunchState> priorLaunch = recorder == null ? null : recorder.GetPriorLaunchState;
                return new LaunchSessionChoiceModel(entries, panes, priorLaunch)
                {
                    HelperLookup = recorder == null ? null : sid => recorder.GetOpenHelpers(sid),
                };
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("LaunchSession", $"Reading resumable sessions for project '{project?.Id}' failed: {ex.Message}");
                return LaunchSessionChoiceModel.ForLoadFailure(panes, ex.Message);
            }
            finally
            {
                Cursor.Current = previousCursor;
            }
        }

        /// <summary>
        /// The session catalog the launch prompt and the helper resume read (task ec2ed636; shared since
        /// 7d20e94c). Agent names come from session_agent_map (one snapshot query), summaries from
        /// session_lineage.
        ///
        /// <para>GitHub #97 (ticket c4bf09ca): the transcripts are read from the project's own Claude
        /// profile, <c>ClaudeProfileDataRoots.ForProject(project.Id, null)</c> + "projects". That is the
        /// decision the launch makes for the same project (<c>TryGetLaunchClaudeProfile(project.Id, null)</c>
        /// and, for a resumed helper, <c>DecideLaunchClaudeProfile(project.Id, cwd, ...)</c>: in both the
        /// project row decides), so the session offered is one that profile can resume. When the profile
        /// cannot be honoured the result is null with <paramref name="refusal"/> saying why: never the
        /// Default profile's folder. The profile decision is read here, before any name is registered.</para>
        /// </summary>
        private SessionCatalog CreateSessionCatalog(Models.Project project, out string refusal)
        {
            // A refusal is no catalog. A decided profile whose folder is not there yet (Default on a machine
            // where Claude Code has never run) is an empty catalog: no history, a silent new session, and
            // nothing is created. The path is the data-roots code's, not built here.
            var root = ClaudeProfileDataRoots.SessionRootForProject(project?.Id, null, ClaudeProfileProjectLookup.Current(), ClaudeProfileResolver.CurrentContext());
            refusal = root.Refusal;
            if (root.Root == null)
                return null;

            var taskDb = _mcpServer?.Broker?.TaskDb;
            var agentMap = taskDb?.GetAllSessionAgentNames();
            return new SessionCatalog(
                root.Root.ProjectsDir,
                sid => agentMap != null && agentMap.TryGetValue(sid, out var agent) ? agent : null,
                sid => taskDb?.GetSessionById(sid)?.Summary)
            {
                // A moved project's older transcripts record its old folder (ticket 6f879683).
                PreviousRoots = _sharedProjectDatabase?.GetPreviousPaths(project?.Id) ?? Array.Empty<string>(),
            };
        }

        /// <summary>
        /// Reopens the helpers a resumed PM session left open (task 7d20e94c item 4), in order, each in
        /// its own session folder under its original name, spawned by <paramref name="pmDoc"/>. Runs on
        /// the UI thread after the PM's StartTerminal; never throws (a failure is a skipped helper).
        ///
        /// <para>Per helper, the PM resume's own rules: the live set is rebuilt NOW (it includes the PM
        /// and every helper reopened before this one), the catalog looks the session up by id
        /// (<see cref="SessionCatalog.TryGetEntry"/>), and <see cref="HelperResume.Check"/> applies the
        /// model's "may be open elsewhere" rule, <see cref="LaunchSessionChoiceModel.RecheckResume"/> and
        /// <see cref="SessionCatalog.ValidateResumeCwd"/>. The command is built exactly as the PM's
        /// resume builds it. The pane is created like a spawned helper: atomic name (a held name comes
        /// back suffixed), the PM as spawner, the PM's Claude profile inherited (the project's row still
        /// decides, as for any launch naming a project), unattended (a profile refusal is a skip, not a
        /// message box per helper). Then close_helper is re-armed for the PM
        /// (<c>SpawnedPaneRegistry.Record</c> with the PM's DocId and launch nonce) and the helper's
        /// launch row is linked to the PM's current launch.</para>
        /// </summary>
        private HelperResumeReport ResumeHelpersFor(TerminalDocument pmDoc, Models.Project project, IReadOnlyList<OpenHelper> helpers)
        {
            var report = new HelperResumeReport();
            // Task 3e1c09b8: at a startup restore, a helper's restored Home pane (by name) is where it goes.
            var placement = pmDoc == null ? null : TakeHelperPlacement(pmDoc.DocId);
            try
            {
                if (pmDoc == null || pmDoc.IsDisposed || project == null || helpers == null || helpers.Count == 0)
                    return report;
                // The one limit on how many helpers come back with their PM, for every resume path (dialog,
                // Continue mode, startup restore); the ones beyond it are named in the summary (task 592ade03).
                var kept = HelperResume.ApplyLimit(helpers, report);
                // Task 688ad2f6: the ones beyond the limit are left behind for good, so they do not come back
                // at a later resume (Grace, 2026-11-18: helpers the old limit of 6 dropped returned weeks on).
                if (kept.Count < helpers.Count)
                    _paneLaunchRecorder?.LeaveBehind(helpers.Where(h => !kept.Contains(h)).ToList());
                ResumeHelpersInto(pmDoc, project, kept, placement, report);
                return report;
            }
            finally
            {
                // A placement pane the helper did not move into (skipped, failed) is an unused Home pane.
                CloseUnusedRestorePanes(placement);
            }
        }

        private void ResumeHelpersInto(TerminalDocument pmDoc, Models.Project project, IReadOnlyList<OpenHelper> helpers,
            IReadOnlyDictionary<string, TerminalDocument> placement, HelperResumeReport report)
        {
            string pmName = pmDoc.OriginalAgentName ?? pmDoc.CustomTitle;
            string projectRoot = GetLaunchableProjectRoot(project);
            uint? inputTickAtStart = Services.OwnerInputClock.LastInputTick();
            SessionCatalog catalog = null;
            string catalogRefusal = null;
            try
            {
                catalog = projectRoot == null ? null : CreateSessionCatalog(project, out catalogRefusal);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("LaunchSession", $"Helper resume: cannot read the session catalog: {ex.Message}");
            }

            foreach (var helper in helpers)
            {
                string helperName = helper?.TerminalName;
                try
                {
                    if (catalog == null)
                    {
                        report.AddSkipped(helperName, catalogRefusal != null
                            ? $"the project's session history could not be read ({catalogRefusal})"
                            : "the project's session history could not be read");
                        continue;
                    }

                    var live = CollectLiveSessionStates(null);
                    var entry = catalog.TryGetEntry(projectRoot, helper?.SessionId, LaunchSessionChoiceModel.LiveSessionIdsOf(live), DateTime.UtcNow);
                    var check = HelperResume.Check(
                        helper, entry, live, projectRoot,
                        TryGetTranscriptWriteUtc,
                        Directory.Exists,
                        _paneLaunchRecorder?.GetPriorLaunchState(helper?.SessionId) ?? PriorLaunchState.NoRecord,
                        catalog.LastMissReason);
                    if (!check.CanResume)
                    {
                        _debugLogService?.Info("LaunchSession", $"Helper resume: '{helperName}' ({helper?.SessionId}) skipped{(check.IsPermanent ? " for good" : "")}: {check.SkipReason}");
                        report.AddSkipped(helperName, check.SkipReason);
                        if (check.IsPermanent && helper != null)
                            _paneLaunchRecorder?.LeaveBehind(new[] { helper });
                        continue;
                    }

                    // A helper resumed with its PM is a helper: the helper branch of the decision, not the PM's.
                    var resumeModel = DecideLaunchClaudeModel(ClaudeModelRole.Helper, project.Id, null, null, $"resumed helper '{helperName}'");
                    var launchCmd = WithLaunchExtraArgs(
                        Services.LaunchCommandBuilder.BuildCommand(TerminalKind.ClaudeCode, project, check.Cwd, entry.SessionId, resumeModel.Model),
                        TerminalKind.ClaudeCode, project.Id, null, helperName, $"resumed helper '{helperName}'", attended: false);
                    if (!string.IsNullOrEmpty(launchCmd.BootstrapError))
                    {
                        report.AddSkipped(helperName, $"its launch command could not be built ({launchCmd.BootstrapError.TrimEnd('.')})");
                        continue;
                    }

                    // Gated like the PM's own resume, whose MCP config dir is the project ROOT (a resume's
                    // cwd may be a worktree). No config sync here: that resume just synced the same root,
                    // and syncing the helper's cwd would write a .mcp.json into its worktree.
                    string gatewayProfile = Services.LaunchCommandBuilder.IsDistinctProjectRoot(project, projectRoot)
                        ? ResolveGatewayProfile(project)
                        : null;

                    string profileRefusal = null;
                    var (resolvedName, helperDocId) = AddNewTerminal(
                        workingDirectory: check.Cwd,
                        identityName: helperName,
                        autoRunCommand: launchCmd.AutoRunCommand,
                        spawnerName: pmName,
                        projectId: project.Id,
                        gatewayProfile: gatewayProfile,
                        atomicIdentityUniqueness: true,
                        inheritedClaudeProfileName: pmDoc.LaunchClaudeProfileName,
                        onClaudeProfileRefused: refusal => profileRefusal = refusal,
                        resumeSessionId: entry.SessionId,
                        pinWorkingDirectory: true,
                        launchKind: Services.PaneLaunchKind.Claude,
                        yieldFocusToTyping: true,
                        subagentModel: resumeModel.SubagentModel);

                    if (profileRefusal != null)
                    {
                        report.AddSkipped(helperName, profileRefusal.TrimEnd('.'));
                        continue;
                    }

                    if (string.IsNullOrEmpty(helperDocId))
                    {
                        report.AddSkipped(helperName, "its pane was not created (see the debug log)");
                        continue;
                    }

                    if (!HelperResume.IsHelperName(helperName, resolvedName))
                    {
                        // Same rule as the spawn path: a pool placeholder is not the helper, and is not
                        // made closable by the PM.
                        report.AddSkipped(helperName, $"its name was refused, and the pane came up as '{resolvedName ?? "(unnamed)"}'");
                        continue;
                    }

                    // The PM's registered name rides along for the Attention pane's By team grouping (task
                    // d71bb221), as SpawnController records the proven spawner's name.
                    bool closable = _mcpServer?.SpawnService?.Panes.Record(helperDocId, resolvedName, pmDoc.DocId, pmDoc.LaunchNonce, pmName) == true;
                    _paneLaunches?.LinkSpawner(helperDocId, pmDoc.DocId);
                    _debugLogService?.Info("LaunchSession", $"Helper resume: '{resolvedName}' resumed session {entry.SessionId} in '{check.Cwd}' for {pmName} (DocId {helperDocId}, closable by the PM: {closable})");

                    report.AddResumed(resolvedName);
                    if (!string.Equals(resolvedName, helperName, StringComparison.OrdinalIgnoreCase))
                        report.AddRenamed(helperName, resolvedName);

                    if (placement != null && helper?.SessionId != null && placement.TryGetValue(helper.SessionId, out var restoredPane))
                        MoveIntoRestoredPane(helperDocId, restoredPane);
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("LaunchSession", $"Helper resume: '{helperName}' failed: {ex.Message}");
                    report.AddSkipped(helperName, $"resuming it failed ({ex.Message.TrimEnd('.')})");
                }
            }

            // The PM pane was focused by its own launch; AddNewTerminal may have focused helpers in turn.
            // Task 2be35d18: only when the Owner has done nothing since the resume began. A click on another
            // pane meanwhile is their choice, and so is typing anywhere.
            if (!pmDoc.IsDisposed && report.Resumed.Count > 0
                && !Services.PaneFocusGuard.OwnerActedSinceTick(Services.OwnerInputClock.LastInputTick(), inputTickAtStart))
            {
                pmDoc.Activate();
                pmDoc.FocusTerminal();
                _lastActiveTerminal = pmDoc;
            }
        }

        // ---- Startup restore (task 3e1c09b8) ----

        /// <summary>A launch choice made before the launch: the startup restore's, consumed by <see cref="TryChooseLaunchSession"/>.</summary>
        private sealed class PresetLaunchChoice
        {
            public PresetLaunchChoice(LaunchSessionCandidate candidate, string name, IReadOnlyList<OpenHelper> helpers)
            {
                Candidate = candidate;
                Name = name;
                Helpers = helpers ?? Array.Empty<OpenHelper>();
            }

            public LaunchSessionCandidate Candidate { get; }
            public string Name { get; }
            public IReadOnlyList<OpenHelper> Helpers { get; }
        }

        // Keyed by the pane's DocId. UI thread only (set and consumed inside one synchronous launch).
        private readonly Dictionary<string, PresetLaunchChoice> _presetLaunchChoices = new Dictionary<string, PresetLaunchChoice>(StringComparer.Ordinal);

        // PM DocId -> (helper session id -> the restored Home pane that helper goes into). Taken once by
        // ResumeHelpersFor, or by QueueHelperResume when the helpers are not resumed.
        private readonly Dictionary<string, Dictionary<string, TerminalDocument>> _restoreHelperPlacement =
            new Dictionary<string, Dictionary<string, TerminalDocument>>(StringComparer.Ordinal);

        private Dictionary<string, TerminalDocument> TakeHelperPlacement(string pmDocId)
            => pmDocId != null && _restoreHelperPlacement.Remove(pmDocId, out var placement) ? placement : null;

        /// <summary>
        /// Task 3e1c09b8: after the layout restore, offers the Claude terminals the previous MT run had open
        /// when it exited or crashed (<see cref="PaneLaunchRecorder.GetPreviousRunOpenPanes"/>), all ticked.
        /// Nothing to offer (or the offer could not be read): the restored Home panes collapse to one, as
        /// when nothing is restored from the dialog (Owner decision, 2026-10-21).
        /// </summary>
        private void OfferStartupRestore()
        {
            if (IsDisposed)
                return;
            try
            {
                var panes = _paneLaunchRecorder?.GetPreviousRunOpenPanes() ?? Array.Empty<RestorablePane>();
                if (panes.Count == 0)
                {
                    CollapseToOneHomePane();
                    return;
                }

                var model = new StartupRestoreModel(panes, id => _sharedProjectDatabase?.GetRichProject(id)?.Name);
                foreach (var pane in model.NotListed)
                    _debugLogService?.Info("StartupRestore", $"Not offered: '{pane.TerminalName}' ({pane.SessionId}) has no registered project to resume in");
                if (model.IsEmpty)
                {
                    CollapseToOneHomePane();
                    return;
                }

                using (var dialog = new Dialogs.StartupRestoreDialog(model, _currentTheme))
                {
                    // Anything but Resume unticks every row (the dialog's contract), so this is Don't restore.
                    dialog.ShowDialog(DialogOwner());
                }

                RunStartupRestore(model);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartupRestore", $"Startup restore failed: {ex.Message}");
                try
                {
                    CollapseToOneHomePane();
                }
                catch (Exception collapseEx)
                {
                    _debugLogService?.Error("StartupRestore", $"Collapsing the restored panes failed: {collapseEx.Message}");
                }
            }
        }

        /// <summary>
        /// The restored panes still on their Home screen, in dock order, docked ones first: the collapse
        /// keeps the first, and it must not keep a floating window while it closes every docked pane (GH #74).
        /// </summary>
        private List<TerminalDocument> GetRestoredHomePanes() => _gridManager.GetAllTerminalDocuments()
            .Where(d => !d.IsDisposed && !d.IsTerminalStarted && d.IsStartScreenVisible)
            .OrderBy(d => d.DockState == DockState.Document ? 0 : 1)
            .ToList();

        /// <summary>Nothing came back: every restored Home pane but the first closes.</summary>
        private void CollapseToOneHomePane()
        {
            var restoredPanes = GetRestoredHomePanes();
            CloseUnusedRestorePanes(StartupRestorePlacement.PanesToClose(restoredPanes.Count, Array.Empty<int>(), anySessionRestored: false)
                .Select(i => restoredPanes[i]));
        }

        /// <summary>
        /// Resumes the ticked sessions. Each PM goes into the restored Home pane that has its name (else a
        /// new pane) through the ordinary project launch (<see cref="OnStartScreenProjectLaunched"/>, with
        /// the choice preset), so the profile decision, the cwd validation, the pre-launch recheck and the
        /// name registration are exactly a launch dialog resume's; its ticked helpers follow through
        /// <see cref="ResumeHelpersFor"/>, each into its own restored pane by name. Restored panes nobody
        /// went into are closed; when nothing came back, one Home pane stays (Owner decision).
        /// </summary>
        private void RunStartupRestore(StartupRestoreModel model)
        {
            var restoredPanes = GetRestoredHomePanes();
            var selected = model.SelectedTopLevel;

            // Names in restore order: each PM, then its ticked helpers.
            var names = new List<string>();
            foreach (var pm in selected)
            {
                names.Add(pm.Pane.TerminalName);
                names.AddRange(StartupRestoreModel.SelectedHelpers(pm).Select(h => h.Pane.TerminalName));
            }
            var match = StartupRestorePlacement.Match(restoredPanes.Select(d => d.CustomTitle).ToList(), names);

            // Feedback first (Owner live test): a launch made while the startup code-graph reindex holds the
            // database blocks the UI thread for seconds in its registration writes, so every pane that is about
            // to be restored says so before the first launch starts, and the cursor waits.
            for (int i = 0; i < names.Count; i++)
            {
                if (match[i] is int index)
                    restoredPanes[index].ShowRestoringNotice($"Restoring {SessionCatalog.ToDisplayText(names[i]) ?? "terminal"}…");
            }
            var previousCursor = Cursor.Current;
            UseWaitCursor = true;
            Cursor.Current = Cursors.WaitCursor;
            List<string> skipped;
            try
            {
                skipped = RunStartupRestoreLaunches(model, restoredPanes, match);
            }
            finally
            {
                UseWaitCursor = false;
                Cursor.Current = previousCursor;
            }

            if (skipped.Count > 0)
            {
                MessageBox.Show(DialogOwner(),
                    "These terminals were not resumed:\n\n" + string.Join("\n", skipped.Select(s => "• " + s)),
                    "Restore terminals", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private List<string> RunStartupRestoreLaunches(StartupRestoreModel model, List<TerminalDocument> restoredPanes, int?[] match)
        {
            var selected = model.SelectedTopLevel;
            var used = new List<int>();
            var skipped = new List<string>();
            bool anyRestored = false;
            int next = 0;
            foreach (var pm in selected)
            {
                int? pmPane = match[next++];
                var helpers = StartupRestoreModel.SelectedHelpers(pm);
                var helperPanes = helpers.Select(_ => match[next++]).ToList();

                var placement = new Dictionary<string, TerminalDocument>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < helpers.Count; i++)
                {
                    if (helperPanes[i] is int index && !string.IsNullOrEmpty(helpers[i].Pane.SessionId))
                        placement[helpers[i].Pane.SessionId] = restoredPanes[index];
                }

                var target = pmPane is int pmIndex ? restoredPanes[pmIndex] : null;
                if (!RestorePm(pm, helpers, target, placement, skipped))
                    continue;

                anyRestored = true;
                if (pmPane is int usedPm) used.Add(usedPm);
                used.AddRange(helperPanes.Where(p => p.HasValue).Select(p => p.Value)); // the helper resume closes or fills them
            }

            CloseUnusedRestorePanes(StartupRestorePlacement.PanesToClose(restoredPanes.Count, used, anyRestored).Select(i => restoredPanes[i]));

            // A restored pane nobody went into that was kept (MT keeps one) goes back to its Home screen,
            // instead of saying "Restoring" for a launch that did not happen. Helper panes in `used` keep
            // their message: their resume is still queued.
            var usedSet = new HashSet<int>(used);
            for (int i = 0; i < restoredPanes.Count; i++)
            {
                var pane = restoredPanes[i];
                if (!usedSet.Contains(i) && !pane.IsDisposed && !pane.IsTerminalStarted)
                    pane.ShowStartScreen();
            }

            _debugLogService?.Info("StartupRestore", $"Restore: {selected.Count} chosen, {selected.Count - skipped.Count} started, {skipped.Count} skipped");
            return skipped;
        }

        /// <summary>
        /// Resumes one PM (and queues its helpers) in <paramref name="target"/>, or in a new pane when
        /// there is none. The checks are the helper resume's (<see cref="HelperResume.Check"/>): the record
        /// says the previous run's process is gone, so there is nobody to confirm "may be open elsewhere"
        /// with and a flagged session is skipped. False when it did not start.
        /// </summary>
        private bool RestorePm(StartupRestoreEntry pm, IReadOnlyList<StartupRestoreEntry> helpers, TerminalDocument target,
            Dictionary<string, TerminalDocument> helperPlacement, List<string> skipped)
        {
            string name = pm.Pane.TerminalName;
            string display = pm.DisplayName;
            TerminalDocument doc = null;
            bool createdPane = false;
            try
            {
                var project = _sharedProjectDatabase?.GetRichProject(pm.Pane.ProjectId);
                string projectRoot = project == null ? null : GetLaunchableProjectRoot(project);
                if (projectRoot == null)
                {
                    skipped.Add($"{display}: its project folder could not be found");
                    return false;
                }

                var live = CollectLiveSessionStates(null);
                var catalog = CreateSessionCatalog(project, out string catalogRefusal);
                if (catalog == null)
                {
                    skipped.Add($"{display}: its project's session history could not be read ({catalogRefusal})"); // logged once by ClaudeProfileDataRoots
                    return false;
                }
                var entry = catalog.TryGetEntry(projectRoot, pm.Pane.SessionId, LaunchSessionChoiceModel.LiveSessionIdsOf(live), DateTime.UtcNow);
                var check = HelperResume.Check(
                    ToOpenHelper(pm.Pane), entry, live, projectRoot,
                    TryGetTranscriptWriteUtc,
                    Directory.Exists,
                    _paneLaunchRecorder?.GetPriorLaunchState(pm.Pane.SessionId) ?? PriorLaunchState.NoRecord,
                    catalog.LastMissReason);
                if (!check.CanResume)
                {
                    _debugLogService?.Info("StartupRestore", $"'{name}' ({pm.Pane.SessionId}) skipped: {check.SkipReason}");
                    skipped.Add($"{display}: {check.SkipReason}");
                    return false;
                }

                doc = target;
                if (doc == null || doc.IsDisposed)
                {
                    var (_, docId) = AddNewTerminal();
                    doc = _dockPanel.Contents.OfType<TerminalDocument>().FirstOrDefault(d => d.DocId == docId);
                    createdPane = doc != null;
                    if (doc == null)
                    {
                        skipped.Add($"{display}: its pane could not be created");
                        return false;
                    }
                    doc.ShowRestoringNotice($"Restoring {display}…");
                }

                if (helperPlacement.Count > 0)
                    _restoreHelperPlacement[doc.DocId] = helperPlacement;
                _presetLaunchChoices[doc.DocId] = new PresetLaunchChoice(check.Candidate, name, helpers.Select(h => ToOpenHelper(h.Pane)).ToList());
                try
                {
                    OnStartScreenProjectLaunched(doc, new StartScreenLaunchEventArgs(project.Id, TerminalKindHelper.ClaudeCodeValue));
                }
                finally
                {
                    // A launch refused before it reached the choice (a profile refusal) leaves it unused.
                    _presetLaunchChoices.Remove(doc.DocId);
                }

                bool started = !doc.IsDisposed && doc.IsTerminalStarted
                    && string.Equals(doc.LastLaunchArgs?.ResumeSessionId, pm.Pane.SessionId, StringComparison.OrdinalIgnoreCase);
                if (started)
                    return true;

                skipped.Add($"{display}: it did not start (see the message shown for it, or the debug log)");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartupRestore", $"'{name}' failed: {ex.Message}");
                skipped.Add($"{display}: resuming it failed ({ex.Message.TrimEnd('.')})");
            }

            // Not started: its helpers' panes and a pane made just for it are unused. A pane that stays (the
            // last one) goes back to its Home screen instead of keeping the "Restoring" message.
            if (doc != null && !doc.IsDisposed && !doc.IsTerminalStarted)
                doc.ShowStartScreen();
            CloseUnusedRestorePanes(doc == null ? null : TakeHelperPlacement(doc.DocId));
            if (createdPane)
                CloseUnusedRestorePanes(new[] { doc });
            return false;
        }

        private static OpenHelper ToOpenHelper(RestorablePane pane) => new OpenHelper
        {
            LaunchId = pane.LaunchId, // so a restore can leave a helper behind too (task 688ad2f6, Run 2)
            SessionId = pane.SessionId,
            TerminalName = pane.TerminalName,
            Cwd = pane.Cwd,
            ProjectId = pane.ProjectId,
            Kind = Services.PaneLaunchKind.Claude,
            Seq = pane.Seq,
        };

        /// <summary>
        /// Puts a resumed helper's new pane where its restored Home pane is (the same dock pane, just before
        /// it); the restored pane, still on its start screen, is closed afterwards with the other unused ones.
        /// </summary>
        private void MoveIntoRestoredPane(string newDocId, TerminalDocument restored)
        {
            try
            {
                var newDoc = _dockPanel.Contents.OfType<TerminalDocument>().FirstOrDefault(d => d.DocId == newDocId);
                var pane = restored?.Pane;
                if (newDoc == null || restored.IsDisposed || pane == null || pane.IsDisposed || newDoc.Pane == pane)
                    return;
                newDoc.Show(pane, restored);
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("StartupRestore", $"Moving a resumed helper into its restored pane failed: {ex.Message}");
            }
        }

        private void CloseUnusedRestorePanes(Dictionary<string, TerminalDocument> placement)
            => CloseUnusedRestorePanes(placement?.Values);

        /// <summary>
        /// Closes restored panes that are still unused Home panes. Never one that started something, and
        /// never the last terminal pane (MT always keeps one).
        /// </summary>
        private void CloseUnusedRestorePanes(IEnumerable<TerminalDocument> panes)
        {
            if (panes == null)
                return;
            foreach (var doc in panes.ToList())
            {
                try
                {
                    if (doc == null || doc.IsDisposed || doc.IsTerminalStarted || !doc.IsStartScreenVisible)
                        continue;
                    if (_gridManager.GetAllTerminalDocuments().Count(d => !d.IsDisposed) <= 1)
                        return;
                    doc.Close();
                    if (!doc.IsDisposed && doc.DockPanel == null)
                        doc.Dispose();
                }
                catch (Exception ex)
                {
                    _debugLogService?.Warning("StartupRestore", $"Closing an unused restored pane failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// The live set the launch prompt excludes or flags (task ec2ed636, pipeline Run 1): every open
        /// pane other than <paramref name="launchingDoc"/> (its reported session, the session it was
        /// launched to resume, and its launch time), plus every running headless helper in
        /// <see cref="_agentProcessMap"/> (its <c>AgentProcess.SessionId</c>, or, before it has reported
        /// one, an unknown pane stamped with its start time).
        ///
        /// <para>This sees only processes THIS MultiTerminal started. A ClarionAssistant tab, a plain
        /// terminal or another MT instance holding a session is invisible here; for those the
        /// protection is ADVISORY only: the catalog's recent-write flag and the transcript re-stat in
        /// the pre-launch recheck, both of which a session idle for minutes passes. Accepted.</para>
        /// </summary>
        private List<PaneSessionState> CollectLiveSessionStates(TerminalDocument launchingDoc)
        {
            var states = new List<PaneSessionState>();
            foreach (var pane in _dockPanel.Contents.OfType<TerminalDocument>())
            {
                if (ReferenceEquals(pane, launchingDoc) || pane.IsDisposed)
                    continue;
                states.Add(new PaneSessionState(pane.IsTerminalStarted, pane.CurrentClaudeSessionId, pane.ClaudeLaunchStartedUtc, pane.PendingResumeSessionId));
            }

            lock (_agentProcessMap)
            {
                foreach (var agent in _agentProcessMap.Values)
                {
                    bool running;
                    try { running = agent != null && agent.IsRunning; }
                    catch (InvalidOperationException) { running = false; } // process object already disposed
                    var state = PaneSessionState.ForHelper(running, agent?.SessionId, agent?.StartedUtc);
                    if (state != null)
                        states.Add(state);
                }
            }
            return states;
        }

        // The root a project launch starts in (LaunchCommandBuilder's own order: SourcePath, then Path),
        // or null when neither is usable, where the builder would fall back to the user profile.
        private static string GetLaunchableProjectRoot(Models.Project project) =>
            Services.LaunchCommandBuilder.IsUsableProjectPath(project?.SourcePath) ? project.SourcePath
            : Services.LaunchCommandBuilder.IsUsableProjectPath(project?.Path) ? project.Path
            : null;

        /// <summary>
        /// Registers the name the launch prompt chose (task ec2ed636) and returns the name actually
        /// registered: a held name comes back suffixed (RegisterTerminalUnique), a refused one as a
        /// placeholder. The project's team lead name is registered as team lead when no other pane
        /// holds it. Uses the pane's current launch nonce, which nothing rotates before StartTerminal.
        /// </summary>
        private string RegisterChosenLaunchName(TerminalDocument doc, Models.Project project, string chosenName, out bool isTeamLead)
        {
            isTeamLead = false;
            if (_mcpServer?.Broker == null)
                return chosenName;

            bool isProjectTeamLead = !string.IsNullOrEmpty(project.TeamLead)
                && string.Equals(chosenName, project.TeamLead, StringComparison.OrdinalIgnoreCase);
            if (isProjectTeamLead && !IsNameHeldByAnotherPane(chosenName, doc.DocId))
            {
                string registered = PreRegisterTerminalWithName(doc.DocId, chosenName, isTeamLead: true, launchNonce: doc.LaunchNonce);
                isTeamLead = string.Equals(registered, chosenName, StringComparison.OrdinalIgnoreCase);
                return registered;
            }

            return PreRegisterTerminalWithName(doc.DocId, chosenName, atomicUniqueness: true, launchNonce: doc.LaunchNonce);
        }

        // Same test as the team-lead check in OnStartScreenProjectLaunched: the RAW view, so a
        // held-but-hidden name still counts as in use (task d1151661).
        private bool IsNameHeldByAnotherPane(string name, string docId) =>
            _mcpServer?.Broker?.GetAllConnectedTerminals().Any(t =>
                t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                t.IsConnected &&
                !string.IsNullOrEmpty(t.DocId) &&
                !t.DocId.Equals(docId, StringComparison.OrdinalIgnoreCase)) == true;

        /// <summary>
        /// Stamps <c>LastOpenedAt</c> on a background thread, swallowing failures. The stamp is
        /// cosmetic (start-screen recency ordering); a locked multiterminal.db — e.g. a code-graph
        /// reindex holding the write lock for several seconds — must never surface as a launch
        /// error (task 93ad8184). Uses the single-column UpdateLastOpened, NOT SaveRichProject —
        /// a deferred full-row snapshot could revert a concurrent project edit or resurrect a
        /// deleted row (pipeline Run-1 finding).
        /// </summary>
        private void StampLastOpenedBestEffort(Models.Project project)
        {
            var db = _sharedProjectDatabase;
            if (project == null || db == null) return;
            var stampedAt = DateTime.Now;
            project.LastOpenedAt = stampedAt;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    db.UpdateLastOpened(project.Id, stampedAt);

                    // Notify open Home screens so their "Last opened" card date refreshes live
                    // (task 17bf9fae). Notify-only — the stamp above already persisted; this just
                    // raises ProjectService.ProjectOpened, which StartScreenControl subscribes to.
                    _projectService?.NotifyProjectOpened(project);
                }
                catch (Exception ex)
                {
                    _debugLogService?.Warning("MainForm", $"Best-effort LastOpenedAt stamp failed for '{project.Name}': {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Handles "Open PowerShell" from the start screen: starts a plain terminal with no project context.
        /// </summary>
        private void OnStartScreenOpenPowerShell(object sender, EventArgs e)
        {
            if (sender is not TerminalDocument doc) return;

            try
            {
                // A plain shell still gets a Claude profile (a `claude` typed there uses it): the one of
                // the project that owns the folder, else Default (ticket c8ee0eec). Decided before the
                // pane is registered, so a refusal leaves it on the start screen untouched.
                string dir = _settings?.GetLastDirectory();
                if (!TryGetLaunchClaudeProfile(null, dir, $"PowerShell in '{dir}'", out var claudeProfile))
                    return;

                string terminalName = null;
                if (_mcpServer?.Broker != null)
                {
                    terminalName = "Unassigned";
                    _mcpServer.Broker.RegisterTerminal(terminalName, doc.DocId, nonce: doc.LaunchNonce);
                }

                doc.StartTerminal(dir, terminalName, claudeProfile: claudeProfile, launchKind: Services.PaneLaunchKind.PowerShell);

                GridLayoutManager.Surface(doc);
                doc.FocusTerminal();
                _lastActiveTerminal = doc;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"OnStartScreenOpenPowerShell error: {ex.Message}");
                doc.ShowStartScreen(); // Restore start screen so the tab isn't blank
                MessageBox.Show($"Failed to open PowerShell: {ex.Message}", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Handles "Just Claude" from the start screen: launches Claude Code with MT config flags
        /// but no project context and no skills — just a plain Claude session for quick tasks.
        /// </summary>
        private void OnStartScreenJustClaude(object sender, EventArgs e)
        {
            if (sender is not TerminalDocument doc) return;

            try
            {
                // Use LaunchCommandBuilder to get MT config flags (--mcp-config, channel)
                var launch = Services.LaunchCommandBuilder.BuildClaudeCommand(null);

                // Default working directory from Settings, fallback to user profile
                string defaultFolder = _settings?.GetDefaultWorkingDirectory() ?? launch.WorkingDirectory;
                var recentFolders = _settings?.GetRecentDirectories() ?? new List<string>();

                // Show identity + folder picker
                // The picker also offers the Claude profile (item 8), when more than one exists and
                // for as long as the folder in its box belongs to no project.
                var identities = GetAvailableIdentities(defaultFolder);
                using var picker = new Dialogs.IdentityPickerDialog(
                    null, identities, _currentTheme,
                    isSelectionMode: true,
                    defaultFolder: defaultFolder,
                    recentFolders: recentFolders,
                    claudeProfileNames: GetClaudeProfileNamesForPicker(),
                    describeProfileChoice: DescribeClaudeProfileChoice,
                    profileHint: DescribeClaudeProfileHint);

                if (picker.ShowDialog(DialogOwner()) != DialogResult.OK)
                    return; // User cancelled

                // "Unassigned" (the picker's default since ae3d0193) launches under its OWN unique, non-team
                // name ("Claude", "Claude-2"…), 6a8d029f's no-lead rule with "Claude" as the base. See
                // JustClaudeLaunchIdentity. Like a project-derived launch it needs the reserved-name census
                // and FAILS CLOSED without it.
                HashSet<string> reserved = null;
                if (Services.JustClaudeLaunchIdentity.IsDefaultChoice(picker.SelectedIdentity)
                    && !TryTakeJustClaudeReservedNames(identities, out reserved, out string censusError))
                {
                    doc.ShowStartScreen();
                    ShowReservedCensusFailed(censusError);
                    return;
                }

                var identity = Services.JustClaudeLaunchIdentity.FromPickerSelection(picker.SelectedIdentity, doc.DocId, reserved);
                string workingDir = picker.SelectedFolder ?? defaultFolder;
                bool isTeamLead = identity.IsTeamLead;

                // Track the selected folder as a recent directory
                _settings?.AddRecentDirectory(workingDir);

                // "Just Claude" names no project, but a folder that belongs to a registered project
                // still runs under that project's Claude profile (ticket c8ee0eec). Decided before the
                // name is registered; a refusal leaves the pane on its start screen. The profile picked
                // in the dialog counts only for a folder no project owns; the dialog returns none for a
                // folder that is owned, and the policy refuses one that slips through.
                if (!TryGetLaunchClaudeProfile(null, workingDir, $"Claude in '{workingDir}'", out var claudeProfile,
                        requestedProfileName: picker.SelectedClaudeProfileName))
                {
                    return;
                }

                // The default registers ONLY through TryRegisterProjectIdentity (atomic, fail-closed, no
                // placeholder or pool fallback); a named agent keeps PreRegisterTerminalWithName exactly as
                // before. Run 5: that call used to discard the RegisterResult — see the note at the
                // project-launch site.
                if (!Services.JustClaudeLaunchIdentity.TryRegister(
                        identity,
                        (string requested, out string resolved, out string error) =>
                            TryRegisterProjectIdentity(doc.DocId, requested, doc.LaunchNonce, out resolved, out error),
                        named => _mcpServer?.Broker != null
                            ? PreRegisterTerminalWithName(doc.DocId, named, isTeamLead, launchNonce: doc.LaunchNonce)
                            : named,
                        out string terminalName,
                        out string refusal))
                {
                    doc.ShowStartScreen();
                    ShowProjectIdentityRefused(identity.TerminalName, refusal);
                    return;
                }

                // AC7 launch-root strategy (task c6ed236c): spawn at repo root, in-shell
                // cd narrows to the worktree. Falls through to workingDir on no worktree.
                // The picker's folder is an explicit user choice, so the override only
                // applies when the agent's active task lives in that repo (f1f74a8f).
                // Not for the default launch: it chose no team identity, so there is no task to follow.
                string taskWorktreePath = null;
                if (!identity.RegisterUnique)
                    workingDir = ResolveSpawnDir(terminalName, workingDir, out taskWorktreePath, explicitTargetDir: workingDir);

                // Always a quiet start (Owner request 2026-10-04): a plain Claude session opens at an idle
                // prompt, with no session-start menu, for the default and for a named agent alike.
                // The command was built before the folder was known, so the model (a project's own, when the folder
                // belongs to one) is added now, in the place the builder would have put it.
                var justClaudeModel = DecideLaunchClaudeModel(ClaudeModelRole.ProjectPane, null, workingDir, null, $"Claude in '{workingDir}'");
                string justClaudeCommand = WithLaunchExtraArgs(
                    Services.LaunchCommandBuilder.WithModel(launch.AutoRunCommand, justClaudeModel.Model), null, workingDir, terminalName, $"Claude in '{workingDir}'", attended: true);
                doc.StartTerminal(workingDir, terminalName, justClaudeCommand, isTeamLead: isTeamLead, taskWorktreePath: taskWorktreePath, claudeProfile: claudeProfile,
                    launchKind: Services.PaneLaunchKind.Claude, launchQuietStart: true, subagentModel: justClaudeModel.SubagentModel);

                GridLayoutManager.Surface(doc);
                doc.FocusTerminal();
                _lastActiveTerminal = doc;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"OnStartScreenJustClaude error: {ex.Message}");
                doc.ShowStartScreen();
                MessageBox.Show($"Failed to launch Claude: {ex.Message}", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Handles "Launch Monitor" from the start screen (task a54d93bd): a terminal whose job is to
        /// WATCH other terminals and report to the Owner, never to touch their work.
        ///
        /// <para>Deliberately the Just Claude launch — same identity/folder picker, no project — with two
        /// differences: the launch is tagged <see cref="Terminal.TerminalLaunchKind.Monitor"/> so the tab
        /// reads "(Monitor)" and the PM role is withheld, and <c>/monitor-agents</c> is injected once
        /// Claude Code is up, the way the New Project flow injects <c>/new-project</c>.</para>
        ///
        /// <para>No project is passed, and no target picker is shown. WHO to watch and WHAT to report is
        /// the first thing the skill settles in chat: the second half of that is a sentence, not a
        /// checkbox list, and getting it wrong is what turns twenty rounds of monitoring into noise.</para>
        /// </summary>
        private void OnStartScreenLaunchMonitor(object sender, EventArgs e)
        {
            if (sender is not TerminalDocument doc) return;

            try
            {
                var launch = Services.LaunchCommandBuilder.BuildClaudeCommand(null);

                string defaultFolder = _settings?.GetDefaultWorkingDirectory() ?? launch.WorkingDirectory;
                var recentFolders = _settings?.GetRecentDirectories() ?? new List<string>();

                // The same picker as Just Claude, Claude profile choice included.
                var identities = GetAvailableIdentities(defaultFolder);
                using var picker = new Dialogs.IdentityPickerDialog(
                    null, identities, _currentTheme,
                    isSelectionMode: true,
                    defaultFolder: defaultFolder,
                    recentFolders: recentFolders,
                    claudeProfileNames: GetClaudeProfileNamesForPicker(),
                    describeProfileChoice: DescribeClaudeProfileChoice,
                    profileHint: DescribeClaudeProfileHint);

                if (picker.ShowDialog(DialogOwner()) != DialogResult.OK)
                    return; // User cancelled

                // "Unassigned" gets its own unique, non-team name exactly as in Just Claude, and fails
                // closed without the reserved-name census.
                HashSet<string> reserved = null;
                if (Services.JustClaudeLaunchIdentity.IsDefaultChoice(picker.SelectedIdentity)
                    && !TryTakeJustClaudeReservedNames(identities, out reserved, out string censusError))
                {
                    doc.ShowStartScreen();
                    ShowReservedCensusFailed(censusError);
                    return;
                }

                var identity = Services.JustClaudeLaunchIdentity.FromPickerSelection(picker.SelectedIdentity, doc.DocId, reserved);
                string workingDir = picker.SelectedFolder ?? defaultFolder;
                bool isTeamLead = identity.IsTeamLead;

                _settings?.AddRecentDirectory(workingDir);

                // A folder owned by a registered project runs under that project's Claude profile
                // (ticket c8ee0eec); a refusal leaves the pane on its start screen.
                if (!TryGetLaunchClaudeProfile(null, workingDir, $"Monitor in '{workingDir}'", out var claudeProfile,
                        requestedProfileName: picker.SelectedClaudeProfileName))
                {
                    return;
                }

                if (!Services.JustClaudeLaunchIdentity.TryRegister(
                        identity,
                        (string requested, out string resolved, out string error) =>
                            TryRegisterProjectIdentity(doc.DocId, requested, doc.LaunchNonce, out resolved, out error),
                        named => _mcpServer?.Broker != null
                            ? PreRegisterTerminalWithName(doc.DocId, named, isTeamLead, launchNonce: doc.LaunchNonce)
                            : named,
                        out string terminalName,
                        out string refusal))
                {
                    doc.ShowStartScreen();
                    ShowProjectIdentityRefused(identity.TerminalName, refusal);
                    return;
                }

                // A monitor reads OTHER agents' work and must not adopt a task worktree of its own, so
                // the picker's folder is used as chosen: no ResolveSpawnDir, unlike Just Claude.
                // Always a quiet start, so the session-start menu never opens and /monitor-agents (below)
                // is the only thing typed, as with New Project (GitHub #91).
                var monitorModel = DecideLaunchClaudeModel(ClaudeModelRole.ProjectPane, null, workingDir, null, $"Monitor in '{workingDir}'");
                string monitorCommand = WithLaunchExtraArgs(
                    Services.LaunchCommandBuilder.WithModel(launch.AutoRunCommand, monitorModel.Model), null, workingDir, terminalName, $"Monitor in '{workingDir}'", attended: true);
                doc.StartTerminal(workingDir, terminalName, monitorCommand, isTeamLead: isTeamLead, claudeProfile: claudeProfile,
                    launchKind: Services.PaneLaunchKind.Claude, launchQuietStart: true, subagentModel: monitorModel.SubagentModel,
                    purpose: Terminal.TerminalLaunchKind.Monitor);

                // Claude Code only: inject /monitor-agents once the CLI is up, mirroring the New Project
                // flow. A one-shot handler, unsubscribed on first fire, so a later restart of the same
                // pane does not re-inject.
                //
                // This joins the UNSERIALIZED injection path (task f420feeb): InjectInputAsync writes
                // straight to ConPTY with no ordering against typed input. Accepted here for the same
                // reason as /new-project — the pane was just created by this very handler, so nobody is
                // typing into it yet. Registered in InjectionPathCensusTests, which fails until a new
                // caller is listed; that failure is how this comment came to be written.
                EventHandler monitorSkillHandler = null;
                monitorSkillHandler = async (s, ev) =>
                {
                    doc.ClaudeCodeDetected -= monitorSkillHandler;

                    await Task.Delay(3000);   // let the standard "initializing..." injection settle
                    _debugLogService?.Trace("MainForm", "Monitor flow: injecting /monitor-agents");

                    bool injected = await doc.InjectInputAsync("/monitor-agents");
                    if (!injected)
                    {
                        _debugLogService?.Error("MainForm", "/monitor-agents JS injection failed, trying direct write");
                        try { doc.Terminal.Write("/monitor-agents\r"); }
                        catch (Exception ex) { _debugLogService?.Error("MainForm", $"/monitor-agents fallback failed: {ex.Message}"); }
                    }
                };
                doc.ClaudeCodeDetected += monitorSkillHandler;

                doc.Activate();
                doc.FocusTerminal();
                _lastActiveTerminal = doc;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"OnStartScreenLaunchMonitor error: {ex.Message}");
                doc.ShowStartScreen();
                MessageBox.Show($"Failed to launch the monitor: {ex.Message}", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Handles "New Project" from the start screen.
        /// Opens the WPF NewProjectWpfDialog, saves a minimal project record,
        /// then launches a terminal in the project folder with /new-project auto-injected.
        /// </summary>
        private void OnStartScreenNewProject(object sender, EventArgs e)
        {
            if (sender is not TerminalDocument sourceDoc) return;

            var teamLeads = _sharedProjectDatabase?.GetTeamLeadProfiles()
                            ?? new List<(string, string, string)>();

            var wpfDialog = new Dialogs.NewProjectWpfDialog(_currentTheme.IsDark, teamLeads,
                initialQuietStart: _settings?.GetLastNewProjectQuietStart() ?? false,
                findExistingProject: folder => _mcpServer?.Broker?.FindExistingProjectAtPath(folder)
                                               ?? Services.ExistingProjectMatch.None,
                initialMaxHelpers: _settings?.GetMaxHelpersAtOnce() ?? Services.MaxHelpersSetting.Default);
            var helper = new System.Windows.Interop.WindowInteropHelper(wpfDialog);
            // Owned by the window holding the start screen it was opened from (GH #74: that may be a
            // floating window while the main window is minimised).
            helper.Owner = DialogOwner(sourceDoc).Handle;
            if (wpfDialog.ShowDialog() != true) return;

            // The folder already had a project and the user chose Open or Rename (task 9f95ab0c).
            if (wpfDialog.Decision != Services.NewProjectFolderDecision.CreateNew
                && wpfDialog.Decision != Services.NewProjectFolderDecision.StartNewHere)
            {
                LaunchExistingFromNewProject(sourceDoc, wpfDialog);
                return;
            }

            try
            {
                string projectFolder = wpfDialog.ProjectFolder;
                System.IO.Directory.CreateDirectory(projectFolder); // no-op if already exists


                // Converged creation path: the broker.CreateProject method is the shared
                // entry point for both this UI dialog and the create_project MCP tool. It
                // generates the 8-char ID, writes both the SQLite row (rich columns
                // included) and the portable .claude/project.json, fires ProjectsUpdated
                // to refresh dashboards, and records an activity feed entry. Falls back
                // to the legacy ProjectService.SaveProject path if the broker isn't
                // available (degenerate scenario).
                Models.Project project;
                if (_mcpServer?.Broker != null)
                {
                    var createResult = _mcpServer.Broker.CreateProject(
                        name: wpfDialog.ProjectName,
                        description: null,
                        createdBy: "new-project-dialog",
                        path: projectFolder,
                        teamLead: wpfDialog.SelectedTeamLead,
                        defaultTerminal: wpfDialog.SelectedDefaultTerminal,
                        // Never reuse (task 9f95ab0c): reuse once wrote this dialog's name, an empty
                        // description and a fresh createdAt over the folder's existing project. An
                        // occupied folder is caught by the dialog; this refusal is the backstop.
                        allowReuseExisting: false,
                        // GitHub #102 "Start a new project here": the broker sets the old project.json aside
                        // under its create lock, and puts it back if the create fails.
                        existingProject: wpfDialog.Decision == Services.NewProjectFolderDecision.StartNewHere
                            ? Services.ExistingProjectChoice.New
                            : null);
                    if (!createResult.Success || createResult.CreatedFileProject == null)
                        throw new InvalidOperationException(createResult.Error ?? "Failed to create project");
                    project = createResult.CreatedFileProject;
                }
                else
                {
                    // No broker, so no folder check: refuse rather than write an unchecked project.json over
                    // whatever the folder holds (task 9f95ab0c Run 2; was an unguarded SaveProject fallback).
                    throw new InvalidOperationException("The project service is not available; the project was not created.");
                }

                // Quiet start (GitHub #34). Written out-of-band rather than through CreateProject, so
                // the broker's create path (shared with the create_project MCP tool) is unchanged, and
                // BEFORE StartTerminal below, which reads it to decide this first launch. A reused
                // existing project gets the dialog's value too: the user just chose it for this folder.
                _sharedProjectDatabase?.SetQuietStart(project.Id, wpfDialog.SelectedQuietStart);
                project.QuietStart = wpfDialog.SelectedQuietStart;
                _settings?.SetLastNewProjectQuietStart(wpfDialog.SelectedQuietStart);

                // Max helpers at once (ticket 6294c8d9), out-of-band like Quiet start. Stored only when it
                // differs from the global value; the prefilled value leaves NULL so the project keeps
                // following the global setting if that changes later.
                int? maxHelpers = Services.MaxHelpersSetting.ForNewProject(
                    wpfDialog.SelectedMaxHelpers, _settings?.GetMaxHelpersAtOnce() ?? Services.MaxHelpersSetting.Default);
                if (maxHelpers.HasValue)
                    _sharedProjectDatabase?.SetMaxHelpers(project.Id, maxHelpers);

                // Claude profile (ticket c8ee0eec), from the row just written. A new project has none
                // unless the folder's project.json carried one, and then it must be one this machine has.
                if (!TryGetLaunchClaudeProfile(project.Id, projectFolder, $"project '{project.Name}'", out var claudeProfile2,
                        refusalTail: "\n\nThe project was created; you can launch it from its card once its profile is fixed."))
                {
                    sourceDoc.ShowStartScreen();
                    return;
                }

                // Build launch command for the project's default terminal (Claude Code or Codex)
                var terminalKind = Models.TerminalKindHelper.ParseOrDefault(project.DefaultTerminal);
                var newProjectModel = DecideLaunchClaudeModel(ClaudeModelRole.ProjectPane, project.Id, null, null, $"new project '{project.Name}'");
                var launchCmd = WithLaunchExtraArgs(
                    Services.LaunchCommandBuilder.BuildCommand(terminalKind, project, model: newProjectModel.Model),
                    terminalKind, project.Id, null, null, $"new project '{project.Name}'", attended: true);

                // Bootstrap gate — tail message tweaked because the project was created
                // but no terminal started, so the user can retry from the project card.
                if (HandleBootstrapErrorIfAny(launchCmd,
                        tailMessage: "The project was created but no terminal has been started. You can retry launching from the project card."))
                    return;

                string launchDir = launchCmd.WorkingDirectory;
                string autoRunCommand = launchCmd.AutoRunCommand;

                // Identity: same shape as sibling launch sites. See TryResolveProjectLaunchIdentity.
                // Non-team-lead launches (project name or Codex default) use the atomic
                // RegisterTerminalUnique path (6a8d029f).
                bool isTeamLead = !string.IsNullOrEmpty(project.TeamLead);
                if (!TryResolveProjectLaunchIdentity(terminalKind, project, out var launchIdentity, out string censusError))
                {
                    sourceDoc.ShowStartScreen();
                    ShowReservedCensusFailed(censusError, "\n\nThe project was created; you can launch it from its card.");
                    return;
                }

                string terminalName = launchIdentity.Name;
                // Project-derived launches enter even with no broker so they are refused (Run 3).
                if (_mcpServer?.Broker != null || launchIdentity.IsProjectDerived)
                {
                    if (launchIdentity.IsProjectDerived)
                    {
                        // Fails closed, never a placeholder (6a8d029f). The project already exists, so
                        // say so: the user can relaunch it from its card.
                        if (!TryRegisterProjectIdentity(sourceDoc.DocId, terminalName, sourceDoc.LaunchNonce, out terminalName, out string refusal))
                        {
                            sourceDoc.ShowStartScreen();
                            ShowProjectIdentityRefused(launchIdentity.Name, refusal + "\n\nThe project was created; you can launch it from its card.");
                            return;
                        }
                    }
                    else if (launchIdentity.RegisterUnique)
                    {
                        // Run 5: was discarding the RegisterResult on both arms — see the note at the
                        // project-launch site. Routed through the one site that checks Success.
                        terminalName = PreRegisterTerminalWithName(
                            sourceDoc.DocId,
                            terminalName,
                            isTeamLead,
                            atomicUniqueness: true,
                            launchNonce: sourceDoc.LaunchNonce);
                    }
                    else
                    {
                        terminalName = PreRegisterTerminalWithName(
                            sourceDoc.DocId,
                            terminalName,
                            isTeamLead,
                            launchNonce: sourceDoc.LaunchNonce);
                    }
                }

                // Claude Code only: wire one-shot ClaudeCodeDetected handler to inject /new-project.
                // Codex has no equivalent onboarding skill — the startup prompt (see CodexPromptService)
                // handles the "tell the agent its name and first actions" briefing.
                if (terminalKind == Models.TerminalKind.ClaudeCode)
                {
                    EventHandler newProjectHandler = null;
                    newProjectHandler = async (s, ev) =>
                    {
                        sourceDoc.ClaudeCodeDetected -= newProjectHandler;

                        // Give Claude Code time to settle until the prompt is ready. This launch is a quiet
                        // start (GitHub #91, see StartTerminal below), so nothing else is typed into it.
                        await Task.Delay(3000);
                        _debugLogService?.Trace("MainForm", "New project flow: injecting /new-project");

                        bool injected = await sourceDoc.InjectInputAsync("/new-project");
                        if (!injected)
                        {
                            _debugLogService?.Error("MainForm", "/new-project JS injection failed, trying direct write");
                            try { sourceDoc.Terminal.Write("/new-project\r"); }
                            catch (Exception ex) { _debugLogService?.Error("MainForm", $"/new-project fallback failed: {ex.Message}"); }
                        }
                    };
                    sourceDoc.ClaudeCodeDetected += newProjectHandler;
                }

                // Sync MCP configs: gateway-aware path if available, else standard path.
                // Skip when launchDir is the user-profile fallback (same guard as sibling sites).
                string gatewayProfile2 = null;
                if (Services.LaunchCommandBuilder.IsDistinctProjectRoot(project, launchDir))
                {
                    try
                    {
                        if (_mcpConfigService != null)
                        {
                            _mcpConfigService.EnsureMcpConfigsForProjectWithGateway(project.Id, launchDir, project.Name);
                            gatewayProfile2 = ResolveGatewayProfile(project);
                        }
                    }
                    catch (Exception ex) { _debugLogService?.Error("StartScreen", $"MCP config sync failed: {ex.Message}"); }
                }

                // AC7 launch-root strategy (task c6ed236c): spawn at repo root, in-shell
                // cd narrows to the worktree. Falls through to launchDir on no worktree.
                // A NEW project folder is never inside the lead's active-task repo, so
                // the explicit-target guard suppresses the override here — this is the
                // exact hijack from the f1f74a8f repro (Diana's MT task vs POSitiveMobile).
                launchDir = ResolveSpawnDir(terminalName, launchDir, out string taskWorktreePath2, explicitTargetDir: launchDir);

                // Start terminal in project folder
                _debugLogService?.Trace("StartScreen", $"Launching new project '{project.Name}' in {launchDir} (taskWorktreePath='{taskWorktreePath2 ?? "null"}')");
                // GitHub #91: a Claude pane opened by New Project is a quiet start for this launch, so MT does
                // not type "initializing..." and the session-start menu never opens. /new-project (above)
                // is then the only thing typed; before, it queued behind the menu and ran after whatever
                // the user picked there. The project's own Quiet start setting is untouched.
                sourceDoc.StartTerminal(launchDir, terminalName, autoRunCommand,
                    projectId: project.Id, isTeamLead: isTeamLead, gatewayProfile: gatewayProfile2, taskWorktreePath: taskWorktreePath2,
                    claudeProfile: claudeProfile2, launchKind: Services.PaneLaunchKind.From(terminalKind),
                    launchQuietStart: NewProjectLaunch.IsQuietStart(terminalKind),
                    subagentModel: terminalKind == TerminalKind.ClaudeCode ? newProjectModel.SubagentModel : null);

                GridLayoutManager.Surface(sourceDoc);
                sourceDoc.FocusTerminal();
                _lastActiveTerminal = sourceDoc;

                // Refresh other start screens so the new project card appears
                foreach (var termDoc in _gridManager.GetAllTerminalDocuments())
                {
                    if (termDoc != sourceDoc && termDoc.IsStartScreenVisible)
                        termDoc.ShowStartScreen();
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"OnStartScreenNewProject error: {ex.Message}");
                ReleaseGhostRegistration(sourceDoc.DocId, "StartScreen");
                sourceDoc.ShowStartScreen();
                MessageBox.Show($"Failed to create project: {ex.Message}",
                    "New Project Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// New Project picked a folder that already had a project, and the user chose "Open existing"
        /// or "Rename existing" (task 9f95ab0c). Registers a project.json-only folder (the card launch
        /// reads the database row) without changing it, renames it on request — database row and
        /// project.json both — and then launches it exactly as its start-screen card would.
        /// </summary>
        private void LaunchExistingFromNewProject(TerminalDocument sourceDoc, Dialogs.NewProjectWpfDialog dialog)
        {
            var existing = dialog.ExistingProject;
            var broker = _mcpServer?.Broker;
            try
            {
                if (existing == null || broker == null)
                    throw new InvalidOperationException("The existing project could not be resolved.");

                var adopt = broker.RegisterExistingProject(existing.ProjectPath, "new-project-dialog");
                if (!adopt.Success)
                    throw new InvalidOperationException(adopt.Error ?? "Failed to open the existing project");

                if (dialog.Decision == Services.NewProjectFolderDecision.RenameExisting
                    && !string.Equals(existing.ProjectName, dialog.ProjectName, StringComparison.Ordinal))
                {
                    var rename = broker.UpdateProject(adopt.ProjectId, dialog.ProjectName, null, "new-project-dialog");
                    if (!rename.Success)
                        throw new InvalidOperationException(rename.Error ?? "Failed to rename the existing project");
                }

                OnStartScreenProjectLaunched(sourceDoc, new StartScreenLaunchEventArgs(adopt.ProjectId));
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("StartScreen", $"LaunchExistingFromNewProject error: {ex.Message}");
                sourceDoc.ShowStartScreen();
                MessageBox.Show($"Failed to open the existing project: {ex.Message}",
                    "New Project Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Creates a new terminal with a specific identity name and resumes the associated Claude session.
        /// Used by the "Launch as..." context menu and Launcher panel.
        /// </summary>
        /// <param name="identityName">The identity name (e.g., "Alice", "Bob")</param>
        /// <param name="workingDirectory">Optional working directory (defaults to last directory)</param>
        public void AddNewTerminalWithIdentity(string identityName, string workingDirectory = null)
        {
            // Create terminal with specific identity name
            // Note: We don't use "claude -r <session>" to resume - instead we start fresh
            // and let the session history MCP provide context via semantic search.
            // This avoids issues with stale sessions and context limits.
            AddNewTerminal(workingDirectory, null, false, identityName, null);
        }

        /// <summary>
        /// Gets available identities for the current project.
        /// Used by context menus and launcher panel.
        /// </summary>
        public List<string> GetAvailableIdentities(string projectPath = null)
        {
            var discoveredNames = new List<string>();
            projectPath = projectPath ?? _settings?.GetLastDirectory() ?? Directory.GetCurrentDirectory();

            try
            {
                // Resolve identity from the authoritative session_agent_map store
                // (register_session -> TaskDatabase) rather than the transcript, which
                // doesn't reliably carry the terminal's own name. Snapshot the whole
                // map ONCE (one query) and resolve from the in-memory dict — avoids a
                // per-session DB point-query (N+1) on this WinForms UI path, and makes
                // the resolver non-throwing. Falls back to transcript parsing for
                // foreign/unknown sessions (task 4558fa6b).
                var agentMap = _mcpServer?.Broker?.TaskDb?.GetAllSessionAgentNames();
                var discovery = new MCPServer.Services.SessionDiscovery(
                    sid => (agentMap != null && agentMap.TryGetValue(sid, out var agent)) ? agent : null);
                var discovered = discovery.DiscoverIdentitiesInProject(projectPath);
                // Dictionary keys are identity names
                discoveredNames.AddRange(discovered.Keys);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Identity discovery failed: {ex.Message}");
            }

            // Drops the names a default Just Claude launch generates ("Claude", "Claude-02a8"…), which are
            // throwaways rather than team identities, unless a project declares that name as its team lead or a
            // roster agent; then adds the first 8 pool names for new identities.
            return Services.JustClaudeLaunchIdentity.BuildPickerIdentities(
                discoveredNames, _terminalNamePool.Take(8), IsProjectDeclaredIdentity());
        }

        /// <summary>
        /// A predicate answering "does any project declare this name as its team lead or a roster agent?",
        /// reading the project database once, on first use (most picker lists contain no generated-shape
        /// name, so most never read it). If the read fails, generated-shape names stay out of the list.
        /// </summary>
        private Func<string, bool> IsProjectDeclaredIdentity()
        {
            var db = _sharedProjectDatabase;
            if (db == null) return null;

            HashSet<string> declared = null;
            return name =>
            {
                if (declared == null)
                {
                    declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        foreach (var project in db.GetAllRichProjects())
                        {
                            if (!string.IsNullOrWhiteSpace(project.TeamLead)) declared.Add(project.TeamLead);
                            foreach (var agent in db.GetProjectAgents(project.Id))
                            {
                                if (!string.IsNullOrWhiteSpace(agent.AgentName)) declared.Add(agent.AgentName);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Error("MainForm", $"Project identity lookup failed: {ex.Message}");
                    }
                }

                return declared.Contains(name);
            };
        }

        /// <summary>
        /// Pre-registers a terminal with the MCP server before the shell starts.
        /// Returns a unique name for the terminal.
        /// </summary>
        private string PreRegisterTerminal(string docId, string launchNonce = null)
        {
            try
            {
                // RAW view, deliberately. "Is this name free?" is NOT the same question as
                // "should this row appear in the Terminals list", and since task d1151661 the two
                // answers differ: GetTerminals() hides rows whose owner process is provably dead,
                // but gate (4) holds a name whenever the row carries a LaunchNonce REGARDLESS of
                // liveness ("held by its (immortal) nonce" — see existingCarriesProof in
                // MessageBroker.DecideRegistration gate (4); named, not line-numbered, because a line
                // number is the kind of reference that goes stale silently). Every
                // MT-launched row is nonce-bearing, so asking GetTerminals() here would hand out a
                // name DecideRegistration then refuses — PreRegisterTerminal returns null, the tab
                // launches with MULTITERMINAL_NAME cleared, and an unnamed terminal is exactly the
                // shape whose SessionEnd hook early-returns, making it the NEXT ghost. The pool is
                // scanned in fixed order, so that one ghost would capture every subsequent tab.
                var existingTerminals = _mcpServer.Broker.GetAllConnectedTerminals();
                var takenNames = existingTerminals.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Pick first available name from pool
                string terminalName = null;
                foreach (var name in _terminalNamePool)
                {
                    if (!takenNames.Contains(name))
                    {
                        terminalName = name;
                        break;
                    }
                }

                // Fallback: use Agent-{docId prefix} if all names taken
                if (terminalName == null)
                {
                    terminalName = $"Agent-{docId.Substring(0, 4)}";
                }

                // Register with MCP server. Seed the launch nonce (fd3437e6) so the broker
                // placeholder holds the same proof-of-origin value MT injects into this doc's child.
                var result = _mcpServer.Broker.RegisterTerminal(terminalName, docId, nonce: launchNonce);
                if (result.Success)
                {
                    return terminalName;
                }

                // Say WHY. This path returned null silently, and the caller responds by starting the
                // terminal with a null name — which clears MULTITERMINAL_NAME in the child, and an
                // unnamed terminal is exactly the shape whose SessionEnd hook early-returns, so it
                // becomes the next ghost row. A refusal that propagates the fault it came from must
                // not be invisible (task d1151661; mirrors PreRegisterTerminalWithName's handling).
                _debugLogService?.Warning("MainForm", $"Pre-registration REFUSED for '{terminalName}' (docId {docId}): {result.Error ?? "no reason given"}. The terminal will start WITHOUT a name unless the caller handles this.");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Pre-registration failed: {ex.Message}");
            }

            return null;
        }

        /// <summary>
        /// Pre-registers a terminal with a specific identity name.
        /// Used by AddNewTerminalWithIdentity for "Launch as..." feature.
        /// </summary>
        /// <summary>
        /// Central gate for Codex bootstrap failures. Used by the three Codex launch
        /// paths (start-screen, new-project, project-panel) to show a consistent
        /// MessageBox when <see cref="Services.LaunchCommand.BootstrapError"/> is
        /// populated. Returns true when an error was handled (caller should early-return).
        /// </summary>
        private bool HandleBootstrapErrorIfAny(Services.LaunchCommand cmd, Action onBeforeDialog = null, string tailMessage = null)
        {
            if (cmd == null || string.IsNullOrEmpty(cmd.BootstrapError))
                return false;

            onBeforeDialog?.Invoke();
            string tail = tailMessage ?? "The terminal has not been started.";
            MessageBox.Show(
                $"Codex cannot launch: {cmd.BootstrapError}\n\n{tail}",
                "Codex bootstrap failed",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }

        /// <summary>
        /// The identity a project launch requests. The rule lives in one place,
        /// <see cref="Services.ProjectLaunchIdentity"/> (ticket 6a8d029f); this only gathers its inputs.
        /// A project-derived identity needs the reserved-name census, and the census is ALL-OR-NOTHING:
        /// if it cannot be taken this returns false with the reason and the caller FAILS THE LAUNCH CLOSED
        /// (no registration, no StartTerminal). Team-lead and Codex-default launches never take the census,
        /// so a database problem cannot block them.
        /// <para>Suffixes are reused after a pane closes — PM decision overnight by Alice (2026-10-02),
        /// Owner may overrule; see the class doc.</para>
        /// </summary>
        private bool TryResolveProjectLaunchIdentity(Models.TerminalKind kind, Models.Project project, out Services.ProjectLaunchIdentityRequest request, out string error)
        {
            string codexDefault = _settings?.GetCodexDefaultAgentName();
            HashSet<string> reserved = null;
            if (Services.ProjectLaunchIdentity.NeedsProjectDerivedIdentity(project?.TeamLead, kind, codexDefault))
            {
                var db = _sharedProjectDatabase;
                var census = Services.ProjectLaunchIdentity.TryTakeCensus(
                    project?.Id,
                    db == null ? null : () => db.GetAllRichProjects().Select(p => (p.Id, p.Name, p.TeamLead)),
                    db == null ? null : id => db.GetProjectAgents(id).Select(a => a.AgentName),
                    new[] { Services.OracleService.OracleName, codexDefault });
                if (!census.Succeeded)
                {
                    _debugLogService?.Warning("MainForm", $"Reserved-name census failed; project launch refused: {census.Error}");
                    request = default;
                    error = census.Error;
                    return false;
                }

                reserved = census.Names;
            }

            request = Services.ProjectLaunchIdentity.Resolve(project?.TeamLead, kind, codexDefault, project?.Name, project?.Id, reserved);
            error = null;
            return true;
        }

        /// <summary>
        /// The reserved-name census for a default ("Unassigned") Just Claude launch (ae3d0193): the same
        /// ALL-OR-NOTHING census a no-lead project launch takes (<see cref="TryResolveProjectLaunchIdentity"/>),
        /// with no project of its own, so every project's lead, roster agents and sanitized name are
        /// reserved, plus Oracle, the Codex default agent, the WHOLE name pool and every name the picker
        /// offered. False with the reason when it cannot be taken; the caller fails the launch closed.
        /// </summary>
        private bool TryTakeJustClaudeReservedNames(IEnumerable<string> offeredIdentities, out HashSet<string> reserved, out string error)
        {
            var db = _sharedProjectDatabase;
            var extras = new List<string> { Services.OracleService.OracleName, _settings?.GetCodexDefaultAgentName() };
            extras.AddRange(_terminalNamePool);
            if (offeredIdentities != null) extras.AddRange(offeredIdentities);

            var census = Services.ProjectLaunchIdentity.TryTakeCensus(
                null,
                db == null ? null : () => db.GetAllRichProjects().Select(p => (p.Id, p.Name, p.TeamLead)),
                db == null ? null : id => db.GetProjectAgents(id).Select(a => a.AgentName),
                extras);
            if (!census.Succeeded)
            {
                _debugLogService?.Warning("StartScreen", $"Reserved-name census failed; Just Claude launch refused: {census.Error}");
                reserved = null;
                error = census.Error;
                return false;
            }

            reserved = census.Names;
            error = null;
            return true;
        }

        private void ShowReservedCensusFailed(string error, string tail = null) =>
            MessageBox.Show(
                $"Could not check which terminal names are already taken by other agents and projects: {error}\n\nThe terminal has not been started. Try again in a moment.{tail}",
                "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);

        /// <summary>
        /// Releases any broker row registered for <paramref name="docId"/> by a launch that is being
        /// abandoned, so a retry does not make itself unique against its own ghost ("TestB-2" for the only
        /// TestB pane — 6a8d029f, debugger). A no-op when nothing is bound.
        /// </summary>
        private void ReleaseGhostRegistration(string docId, string logSource)
        {
            try { _mcpServer?.Broker?.UnregisterTerminal(docId); }
            catch (Exception ex) { _debugLogService?.Error(logSource, $"Ghost cleanup failed: {ex.Message}"); }
        }

        /// <summary>
        /// Registers a project-derived identity atomically, FAILING CLOSED (6a8d029f): unlike
        /// <see cref="PreRegisterTerminalWithName"/> it never falls back to a pool or placeholder name,
        /// because a project pane under someone else's name is the defect this ticket removes. Returns
        /// false with the broker's reason; the caller shows it and returns the pane to its start screen.
        /// <para>Every project-derived launch must come through here, broker or not: a missing broker is
        /// refused exactly like a registration refusal (Run 3), decided by
        /// <see cref="Services.ProjectLaunchIdentity.StartRefusal"/>.</para>
        /// </summary>
        private bool TryRegisterProjectIdentity(string docId, string identityName, string launchNonce, out string resolvedName, out string error)
        {
            resolvedName = null;
            var broker = _mcpServer?.Broker;
            error = Services.ProjectLaunchIdentity.StartRefusal(isProjectDerived: true, brokerAvailable: broker != null);
            if (error != null)
            {
                _debugLogService?.Warning("MainForm", $"Project identity '{identityName}' not registered; launch refused: {error}");
                return false;
            }

            try
            {
                var result = broker.RegisterTerminalUnique(identityName, out string resolved, docId, nonce: launchNonce);
                error = Services.ProjectLaunchIdentity.StartRefusal(isProjectDerived: true, brokerAvailable: true, result.Success, result.Error);
                if (error == null)
                {
                    resolvedName = resolved;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            _debugLogService?.Warning("MainForm", $"Project identity '{identityName}' could not be registered; launch refused (no placeholder fallback). {error}");
            ReleaseGhostRegistration(docId, "MainForm");
            return false;
        }

        /// <summary>
        /// THE Claude profile decision for a launch (ticket c8ee0eec, GitHub #21). Every launch site in
        /// this form calls it (directly, or through <see cref="TryGetLaunchClaudeProfile"/>); none reads
        /// <c>Project.ClaudeProfile</c> off an object it is holding. The rules are
        /// <see cref="ClaudeProfileLaunchPolicy"/>'s: the named project's DATABASE row, else the nearest
        /// registered project at or above <paramref name="folder"/> (a row first, a project.json only
        /// where no row owns that level), and only when no project owns the folder or any ancestor,
        /// <paramref name="inheritedProfileName"/>, else Default. A profile this machine cannot honour,
        /// or two owners of one folder that disagree, refuses the launch. Shows nothing: the caller decides how a refusal is reported. Safe off the
        /// UI thread.
        /// </summary>
        /// <param name="requestedProfileName">The profile a human picked for this launch (Just Claude,
        /// Launch as), or null. Honoured only when no project owns the folder; refused when a project
        /// does and uses another profile.</param>
        /// <param name="unattended">True for a launch nobody is watching (a spawned helper, a headless
        /// agent, the gloss writer): it is refused under a profile that has never run Claude, because
        /// the sign-in and first-run prompts would wait forever. False for a pane a human opened.</param>
        private ClaudeProfileLaunchDecision DecideLaunchClaudeProfile(string projectId, string folder, string launchLabel, string inheritedProfileName = null, string requestedProfileName = null, bool unattended = false)
        {
            var decision = ClaudeProfileLaunchPolicy.Decide(
                projectId, folder, inheritedProfileName, launchLabel, ClaudeProfileProjectLookup.Current(),
                name => ClaudeProfileResolver.Resolve(name, null),
                requestedProfileName,
                unattended ? ClaudeProfileResolver.DescribeNeverUsed : null);

            if (decision.CanLaunch)
                _debugLogService?.Info("ClaudeProfile", $"{launchLabel}: profile '{decision.Profile.Name}' (from {decision.Source}{(decision.ProjectName == null ? "" : $", project '{decision.ProjectName}'")}).");
            else
                _debugLogService?.Warning("ClaudeProfile", $"LAUNCH REFUSED. {decision.Refusal}");

            return decision;
        }

        /// <summary>
        /// THE decision of which model a Claude launch uses (ticket b0d2f090). Every launch site asks here and
        /// none reads the settings itself; the rules are <see cref="ClaudeModelLaunchPolicy"/>'s. The project
        /// row is read fresh from the database, so a change in the project settings form applies at the next
        /// launch. A project is looked up by <paramref name="projectId"/>, else discovered from
        /// <paramref name="folder"/>; no project means the global settings alone. Never throws: a lookup that
        /// fails is logged and decided without a project.
        /// </summary>
        /// <param name="role">Project pane or helper. A helper resumed with its PM is a helper.</param>
        /// <param name="requestedModel">spawn_helper's model, or null.</param>
        private ClaudeModelDecision DecideLaunchClaudeModel(ClaudeModelRole role, string projectId, string folder, string requestedModel, string launchLabel)
        {
            string projectModel = null, projectHelperModel = null, projectSubagentModel = null;
            try
            {
                if (string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(folder))
                    projectId = _projectService?.DiscoverProject(folder)?.Id;

                var row = string.IsNullOrWhiteSpace(projectId) ? null : _sharedProjectDatabase?.GetRichProject(projectId);
                projectModel = row?.ClaudeModel;
                projectHelperModel = row?.ClaudeHelperModel;
                projectSubagentModel = row?.ClaudeSubagentModel;
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("ClaudeModel", $"{launchLabel}: project model lookup failed, using the global settings: {ex.Message}");
            }

            var decision = ClaudeModelLaunchPolicy.Decide(role, requestedModel, projectModel, projectHelperModel, projectSubagentModel, _settings?.GetClaudeModelSettings());
            if (decision.Problem != null)
                _debugLogService?.Warning("ClaudeModel", $"{launchLabel}: {decision.Problem}");
            _debugLogService?.Info("ClaudeModel", $"{launchLabel}: {role} model '{decision.Model ?? "(Claude Code default)"}' (from {decision.Source}), subagent model '{decision.SubagentModel ?? "(none)"}'.");
            return decision;
        }

        /// <summary>
        /// The <c>--permission-mode</c> value for a headless Claude (ticket f5ba0186): the same decision as a pane,
        /// as a launch nobody watches. Without it an agent the Owner put in Auto or Manual could ask
        /// <c>POST api/spawn/agent</c> for one with no checks. False, with the reason, when auto mode cannot run
        /// on <paramref name="model"/>.
        /// </summary>
        private bool TryGetHeadlessPermissionMode(string projectId, string folder, string model, string launchLabel, out string permissionMode, out string refusal)
        {
            var mode = DecideLaunchPermissionMode(projectId, folder, attended: false, launchLabel).Mode;
            permissionMode = ClaudePermissionModePolicy.ToCliValue(mode);
            refusal = mode == ClaudePermissionMode.Auto ? ClaudePermissionModePolicy.WhyAutoIsUnavailable(model) : null;
            if (refusal != null)
                _debugLogService?.Warning("ClaudePermissionMode", $"{launchLabel} refused: {refusal}");
            return refusal == null;
        }

        private readonly HashSet<string> _autoUnavailableTold = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Says that Claude will start in Manual because the model cannot use auto mode (ticket f5ba0186), once
        /// per model while MT runs. Posted, so the terminal starts behind it.
        /// </summary>
        private void TellAutoUnavailableOnce(string reason)
        {
            if (_autoUnavailableTold.Add(reason))
                PostUi(() => MessageBox.Show(this,
                    reason + "\n\nClaude starts in Manual instead and asks before edits and commands.",
                    "Permission mode", MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        /// <summary>
        /// THE decision of which permission mode a Claude launch uses (ticket f5ba0186); the rules are
        /// <see cref="ClaudePermissionModePolicy"/>'s. The project is found like the model's
        /// (<see cref="DecideLaunchClaudeModel"/>) and its row is read fresh, so a change applies at the next
        /// launch. Never throws: a project that cannot be read does not become Bypass.
        /// </summary>
        private ClaudePermissionModeDecision DecideLaunchPermissionMode(string projectId, string folder, bool attended, string launchLabel)
        {
            string projectValue = null;
            bool unreadable = false;
            try
            {
                if (string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(folder))
                    projectId = _projectService?.DiscoverProject(folder)?.Id;
                projectValue = string.IsNullOrWhiteSpace(projectId) ? null : _sharedProjectDatabase?.GetRichProject(projectId)?.ClaudePermissionMode;
            }
            catch (Exception ex)
            {
                unreadable = true;
                _debugLogService?.Warning("ClaudePermissionMode", $"{launchLabel}: project lookup failed: {ex.Message}");
            }

            var decision = ClaudePermissionModePolicy.Decide(projectValue, _settings?.GetClaudePermissionMode(), attended, unreadable);
            if (decision.Note != null)
                _debugLogService?.Warning("ClaudePermissionMode", $"{launchLabel}: {decision.Note}");
            _debugLogService?.Info("ClaudePermissionMode", $"{launchLabel}: {decision.Mode} (from {decision.Source}).");
            return decision;
        }

        /// <summary>
        /// THE decision of which extra Claude Code flags a launch gets (ticket 5380b6fb): the project's
        /// <c>claude_extra_args</c>, then the <c>extra_args</c> of the project's agent row for
        /// <paramref name="agentName"/>. Rules in <see cref="ClaudeExtraArgsPolicy"/>. The rows are read fresh,
        /// so a settings change applies at the next launch. Never throws: a failed lookup is logged and gives
        /// no extra flags; a stored level whose text is invalid is skipped with a warning.
        /// </summary>
        private ClaudeExtraArgsDecision DecideLaunchExtraArgs(string projectId, string folder, string agentName, string launchLabel)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(folder))
                    projectId = _projectService?.DiscoverProject(folder)?.Id;
                if (string.IsNullOrWhiteSpace(projectId) || _sharedProjectDatabase == null)
                    return ClaudeExtraArgsDecision.None;

                var row = _sharedProjectDatabase.GetRichProject(projectId);
                var agents = _sharedProjectDatabase.GetProjectAgents(projectId);
                var decision = ClaudeExtraArgsPolicy.Decide(row?.ClaudeExtraArgs, agents, agentName);
                foreach (string problem in decision.Problems)
                    _debugLogService?.Warning("ClaudeExtraArgs", $"{launchLabel}: {problem}");
                if (decision.Tokens.Count > 0)
                    _debugLogService?.Info("ClaudeExtraArgs", $"{launchLabel}: extra Claude flags from {decision.Source}: {decision.DescribeForLog()}");
                return decision;
            }
            catch (Exception ex)
            {
                _debugLogService?.Warning("ClaudeExtraArgs", $"{launchLabel}: extra Claude flags lookup failed, launching without them: {ex.Message}");
                return ClaudeExtraArgsDecision.None;
            }
        }

        /// <summary>
        /// <paramref name="launch"/> with the decided extra Claude flags added (ticket 5380b6fb). Only a Claude
        /// launch that built a command gets them; Codex and PowerShell are returned as they are.
        /// </summary>
        private Services.LaunchCommand WithLaunchExtraArgs(Services.LaunchCommand launch, Models.TerminalKind kind, string projectId, string folder, string agentName, string launchLabel, bool attended)
        {
            if (launch == null || kind != Models.TerminalKind.ClaudeCode || string.IsNullOrEmpty(launch.AutoRunCommand) || !string.IsNullOrEmpty(launch.BootstrapError))
                return launch;
            launch.AutoRunCommand = WithLaunchExtraArgs(launch.AutoRunCommand, projectId, folder, agentName, launchLabel, attended, out string autoUnavailable);
            // Nobody is there to answer the prompts Claude would show instead, so a helper is refused with the
            // reason, through the channel its callers already check, and not left waiting (ticket f5ba0186).
            if (autoUnavailable != null && !attended)
                launch.BootstrapError = $"{autoUnavailable} Choose another helper model, or another Permission mode in Settings or the project's settings.";
            return launch;
        }

        /// <summary>
        /// A built Claude command with the decided extra flags added; the one place every launch site goes
        /// through. A command the builder cannot place the extra flags in is launched without them and
        /// logged, like a failed lookup (code review, run 1).
        /// <para>Since ticket f5ba0186 it also sets the decided permission mode, for the same reason: no launch site
        /// can forget it. <paramref name="attended"/> (a person opened this terminal at the desk) has no default on
        /// purpose. That step does throw for a command the builder did not make, rather than start with no checks.</para>
        /// </summary>
        private string WithLaunchExtraArgs(string autoRunCommand, string projectId, string folder, string agentName, string launchLabel, bool attended) =>
            WithLaunchExtraArgs(autoRunCommand, projectId, folder, agentName, launchLabel, attended, out _);

        private string WithLaunchExtraArgs(string autoRunCommand, string projectId, string folder, string agentName, string launchLabel, bool attended, out string autoUnavailable)
        {
            var mode = DecideLaunchPermissionMode(projectId, folder, attended, launchLabel).Mode;
            autoRunCommand = Services.LaunchCommandBuilder.WithPermissionMode(autoRunCommand, mode);

            autoUnavailable = mode == ClaudePermissionMode.Auto
                ? ClaudePermissionModePolicy.WhyAutoIsUnavailable(Services.LaunchCommandBuilder.ModelOf(autoRunCommand)) : null;
            if (autoUnavailable != null)
            {
                _debugLogService?.Warning("ClaudePermissionMode", $"{launchLabel}: {autoUnavailable}");
                if (attended)
                {
                    // Ask for Manual outright, so what the message says does not depend on Claude's own fallback.
                    autoRunCommand = Services.LaunchCommandBuilder.WithPermissionMode(autoRunCommand, ClaudePermissionMode.Manual);
                    TellAutoUnavailableOnce(autoUnavailable);
                }
            }

            var extra = DecideLaunchExtraArgs(projectId, folder, agentName, launchLabel);
            if (extra.Formatted.Length == 0)
                return autoRunCommand;
            try
            {
                return Services.LaunchCommandBuilder.WithExtraArgs(autoRunCommand, extra.Formatted);
            }
            catch (ArgumentException ex)
            {
                _debugLogService?.Warning("ClaudeExtraArgs", $"{launchLabel}: the extra Claude flags could not be placed in the command, launching without them: {ex.Message}");
                return autoRunCommand;
            }
        }

        /// <summary>What a "Claude profile" picker may offer for <paramref name="folder"/> (item 8): a
        /// free choice when no project owns it, else the owner's profile as fixed text.</summary>
        private static ClaudeProfileLaunchChoice DescribeClaudeProfileChoice(string folder) =>
            ClaudeProfileLaunchPolicy.DescribeChoice(folder, ClaudeProfileProjectLookup.Current());

        /// <summary>Every profile name for a picker, Default first.</summary>
        private static List<string> GetClaudeProfileNamesForPicker() =>
            ClaudeProfileResolver.GetAllProfiles().Select(p => p.Name).ToList();

        /// <summary>
        /// The note a profile picker shows under a picked profile, or null: that the profile has never
        /// run Claude, so this terminal will ask for a sign-in (item 20; an interactive launch is not
        /// blocked, since that is how a profile gets set up). A name this machine cannot honour gets
        /// no note here; the launch itself refuses it with the reason.
        /// </summary>
        private static string DescribeClaudeProfileHint(string profileName)
        {
            try
            {
                var resolution = ClaudeProfileResolver.Resolve(profileName, null);
                return resolution.CanLaunch && ClaudeProfileResolver.DescribeNeverUsed(resolution.Profile) != null
                    ? $"'{resolution.Profile.Name}' has never been used here: Claude will ask you to sign in."
                    : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// <see cref="DecideLaunchClaudeProfile"/> for a launch with a human at the desk: a refusal is
        /// shown in ONE message box, every time it happens (there is no once-per-session memory: a launch
        /// that did not happen must never look like one that did), and false is returned. The caller
        /// starts nothing.
        /// </summary>
        private bool TryGetLaunchClaudeProfile(string projectId, string folder, string launchLabel, out Models.ClaudeProfile profile, string inheritedProfileName = null, string refusalTail = null, string requestedProfileName = null)
        {
            var decision = DecideLaunchClaudeProfile(projectId, folder, launchLabel, inheritedProfileName, requestedProfileName);
            profile = decision.Profile;
            if (decision.CanLaunch)
                return true;

            ReportClaudeProfileRefused(decision.Refusal + refusalTail, null);
            return false;
        }

        /// <summary>A refusal goes to <paramref name="onRefused"/> when the caller supplied one (no human
        /// at the desk), else into a message box. Already logged by <see cref="DecideLaunchClaudeProfile"/>.</summary>
        private void ReportClaudeProfileRefused(string refusal, Action<string> onRefused)
        {
            if (onRefused != null)
            {
                onRefused(refusal);
                return;
            }

            MessageBox.Show(DialogOwner(), refusal, "Claude Profile", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>
        /// The Claude profile name the spawner of a helper is running under, or null (its pane is on
        /// Default, or it cannot be found). The pane is found by <paramref name="spawnerDocId"/> when the
        /// caller's launch nonce proved one, else by <paramref name="spawnerName"/>, which is only what
        /// the caller said its name was. A headless spawner has no pane and yields null.
        /// <para>By name, the pane is the one <see cref="ClaudeProfilePaneLookup.Match"/> picks (its
        /// confirmed name only, never a renamed tab's title), not <c>TerminalDocument.FindByIdentity</c>.
        /// When more than one running pane answers to the name, or the one that does has no recorded
        /// launch, the spawner's profile cannot be told: <paramref name="refusal"/> is set and the
        /// spawn must not start, because inheriting nothing would put the helper on Default.</para>
        /// </summary>
        private string FindSpawnerClaudeProfileName(string spawnerDocId, string spawnerName, out string refusal)
        {
            refusal = null;
            lock (_terminalDocMapLock)
            {
                if (!string.IsNullOrEmpty(spawnerDocId))
                {
                    var proven = _terminalDocMap.Values.FirstOrDefault(d => string.Equals(d.DocId, spawnerDocId, StringComparison.Ordinal));
                    if (proven != null)
                        return proven.LaunchClaudeProfileName;
                }

                var panes = _terminalDocMap.Values
                    .Distinct()
                    .Select(d => new ClaudeProfilePaneLookup.PaneCandidate(
                        d.OriginalAgentName, d.CustomTitle, d.Terminal?.IsRunning == true, d.LaunchClaudeProfile))
                    .ToList();
                var byName = ClaudeProfilePaneLookup.Match(spawnerName, panes);
                if (byName == null)
                    return null;
                if (!byName.Known)
                {
                    refusal = $"Not started: the Claude profile of the spawner '{spawnerName}' cannot be told (more than one running terminal answers to that name, or its terminal has no recorded launch), and MultiTerminal will not guess which profile the helper should inherit.";
                    return null;
                }

                return byName.ProfileName;
            }
        }

        /// <summary>
        /// The Claude profile of the RUNNING terminal registered as <paramref name="agentName"/>, or
        /// null when there is none (ticket c8ee0eec item 33; behind
        /// <see cref="ClaudeProfilePaneLookup"/>). Called from REST request threads and timers, not the
        /// UI thread: the map is read under its own lock, and a pane's profile is one immutable
        /// reference replaced whole at launch, so the answer is a consistent value that can only be
        /// stale by one launch. A terminal that is not running (a pane back on its start screen) is not
        /// a match, so a name no live terminal holds is decided by folder. A running terminal with no
        /// recorded launch answers <see cref="ClaudePaneProfile.Unknown"/> (its data is skipped).
        /// <para>Which pane the name means is <see cref="ClaudeProfilePaneLookup.Match"/>: a pane's
        /// confirmed name only, its tab title only while it has no confirmed name, and
        /// <see cref="ClaudePaneProfile.Unknown"/> when more than one running pane matches. Not
        /// <c>TerminalDocument.FindByIdentity</c>, which takes a renamed tab's title and the first hit.
        /// The map holds one entry per registration, so one pane can be in it several times; it is
        /// counted once.</para>
        /// </summary>
        private ClaudePaneProfile FindPaneClaudeProfileForAgent(string agentName)
        {
            lock (_terminalDocMapLock)
            {
                var panes = _terminalDocMap.Values
                    .Distinct()
                    .Select(d => new ClaudeProfilePaneLookup.PaneCandidate(
                        d.OriginalAgentName, d.CustomTitle, d.Terminal?.IsRunning == true, d.LaunchClaudeProfile))
                    .ToList();
                return ClaudeProfilePaneLookup.Match(agentName, panes);
            }
        }

        private static bool SameLaunchFolder(string a, string b)
        {
            string ca = ClaudeProfileResolver.Canonicalize(a);
            string cb = ClaudeProfileResolver.Canonicalize(b);
            return ca != null && cb != null && string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Starts a plain shell (no project named, no auto-run command) in <paramref name="doc"/>, under
        /// the Claude profile of the project that owns <paramref name="dir"/> (ticket c8ee0eec). The
        /// profile is decided before <paramref name="register"/> runs; a refusal is shown and leaves the
        /// pane on its start screen, unregistered. Returns whether the shell was started.
        /// </summary>
        private bool StartPlainShell(TerminalDocument doc, string dir, Func<string> register)
        {
            if (!TryGetLaunchClaudeProfile(null, dir, $"PowerShell in '{dir}'", out var claudeProfile))
            {
                doc.ShowStartScreen();
                return false;
            }

            doc.StartTerminal(dir, register(), claudeProfile: claudeProfile, launchKind: Services.PaneLaunchKind.PowerShell);
            return true;
        }

        private void ShowProjectIdentityRefused(string identityName, string error) =>
            MessageBox.Show(
                $"Could not register the terminal identity '{identityName}': {error}\n\nThe terminal has not been started. Close the pane holding that name, or try again.",
                "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);

        private string PreRegisterTerminalWithName(string docId, string identityName, bool isTeamLead = false, bool atomicUniqueness = false, string launchNonce = null)
        {
            try
            {
                // Register with the specific identity name. When the caller asked
                // for atomic uniqueness (Codex default-agent launches), route
                // through RegisterTerminalUnique so the probe + register critical
                // section is held under a broker-level lock. "Unassigned" is
                // exempt inside the broker.
                if (atomicUniqueness && !isTeamLead)
                {
                    var uniqueResult = _mcpServer.Broker.RegisterTerminalUnique(identityName, out string resolved, docId, isTeamLead, nonce: launchNonce);
                    if (uniqueResult.Success)
                        return resolved;

                    // Run 5: the refusal REASON used to be dropped here, so a gate-(4) rejection was
                    // indistinguishable from "no identity was requested" — the terminal simply came up
                    // as a placeholder and nobody could say why. Log the broker's own sentence.
                    _debugLogService?.Warning("MainForm", $"Unique pre-registration of '{identityName}' was refused by the broker; falling back to an unnamed placeholder. Broker said: {uniqueResult.Error ?? "(no reason given)"}");
                }
                else
                {
                    var result = _mcpServer.Broker.RegisterTerminal(identityName, docId, isTeamLead, nonce: launchNonce);
                    if (result.Success)
                        return identityName;

                    _debugLogService?.Warning("MainForm", $"Pre-registration of '{identityName}' was refused by the broker; falling back to an unnamed placeholder. Broker said: {result.Error ?? "(no reason given)"}");
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Pre-registration with name failed: {ex.Message}");
            }

            // Fallback to regular pre-registration if specific name fails
            return PreRegisterTerminal(docId, launchNonce);
        }

        /// <summary>
        /// Creates a terminal and returns a Task that completes when it's fully initialized.
        /// Used during session restore to ensure each terminal is ready before creating the next.
        /// </summary>
        private Task<TerminalDocument> AddNewTerminalAsync(string workingDirectory, float? fontSize)
        {
            var tcs = new TaskCompletionSource<TerminalDocument>();

            var doc = new TerminalDocument();
            doc.Terminal.SetDebugLogService(_debugLogService);
            doc.SetDebugLogService(_debugLogService); // Enable status bar logging
            doc.SetTheme(_currentTheme);
            doc.SetMessageBroker(_mcpServer?.Broker); // Enable status bar updates
            doc.TerminalExited += OnTerminalExited;
            WirePaneLaunchRecording(doc);
            doc.Terminal.FontSizeChanged += OnTerminalFontSizeChanged;
            doc.AgentSplitRatioChanged += OnAgentSplitRatioChanged;
            doc.HudSplitRatioChanged += OnHudSplitRatioChanged;
            doc.StatusBarHeightChanged += OnStatusBarHeightChanged;
            doc.HudTabZoomChanged += OnHudTabZoomChanged;
            doc.Terminal.TerminalClicked += OnTerminalClicked;
            doc.SaveAsPromptRequested += OnSaveAsPromptRequested;
            doc.DirectoryChanged += OnTerminalDirectoryChanged;
            doc.ProjectFileChanged += OnProjectFileChanged;
            doc.ClaudeCodeDetected += OnClaudeCodeDetected;
            doc.TaskDropped += OnTaskDroppedOnTerminal;

            // Wire up "Launch as..." context menu support
            doc.GetAvailableIdentities = () => GetAvailableIdentities().ToArray();
            doc.LaunchAsIdentityRequested += OnLaunchAsIdentityRequested;
            WireStartScreenEvents(doc);

            string terminalName = null;

            // Subscribe to ready event to signal completion
            void readyHandler(object s, EventArgs e)
            {
                doc.TerminalReady -= readyHandler;
                doc.TerminalStartFailed -= readyHandler;
                tcs.TrySetResult(doc);
            }
            doc.TerminalReady += readyHandler;

            // A start refused over its Claude profile never becomes ready; without this the restore
            // that awaits this task would wait forever.
            doc.TerminalStartFailed += readyHandler;

            // Show as tab (for restore, will apply grid layout after all terminals created)
            doc.Show(_dockPanel, DockState.Document);

            // Register with MCP server AFTER adding to DockPanel so the
            // TerminalRegistered event handler can find this doc by DocId. A launch refused over its
            // Claude profile registers nothing and never becomes ready, so complete the task here.
            string dir = workingDirectory ?? _settings?.GetLastDirectory();
            bool started = StartPlainShell(doc, dir, () =>
            {
                if (_mcpServer?.Broker != null)
                {
                    terminalName = "Unassigned";
                    _mcpServer.Broker.RegisterTerminal(terminalName, doc.DocId, nonce: doc.LaunchNonce);
                }

                return terminalName;
            });
            if (!started)
                tcs.TrySetResult(doc);

            // Apply font size and saved split ratios
            float terminalFontSize = fontSize ?? _settings?.GetTerminalFontSize() ?? 10f;
            doc.SetFontSize(terminalFontSize);
            if (_settings != null)
            {
                doc.ApplyAgentSplitRatio(_settings.GetAgentPanelSplitRatio());
                doc.ApplyHudSplitRatio(_settings.GetHudSplitRatio());
                ApplySavedHudTabZooms(doc);
                doc.ApplyStatusBarHeight(_settings.GetStatusBarHeight());
            }

            _lastActiveTerminal = doc;

            return tcs.Task;
        }

        /// <summary>
        /// Creates a terminal document and waits for WebView2/xterm.js to initialize.
        /// Does NOT start the shell - call StartTerminal() separately after grid layout.
        /// </summary>
        private Task<TerminalDocument> CreateTerminalDocumentAsync(float? fontSize)
        {
            var tcs = new TaskCompletionSource<TerminalDocument>();

            var doc = new TerminalDocument();
            doc.Terminal.SetDebugLogService(_debugLogService);
            doc.SetDebugLogService(_debugLogService); // Enable status bar logging
            doc.SetTheme(_currentTheme);
            doc.SetMessageBroker(_mcpServer?.Broker); // Enable status bar updates
            doc.TerminalExited += OnTerminalExited;
            WirePaneLaunchRecording(doc);
            doc.Terminal.FontSizeChanged += OnTerminalFontSizeChanged;
            doc.AgentSplitRatioChanged += OnAgentSplitRatioChanged;
            doc.HudSplitRatioChanged += OnHudSplitRatioChanged;
            doc.StatusBarHeightChanged += OnStatusBarHeightChanged;
            doc.HudTabZoomChanged += OnHudTabZoomChanged;
            doc.Terminal.TerminalClicked += OnTerminalClicked;
            doc.SaveAsPromptRequested += OnSaveAsPromptRequested;
            doc.DirectoryChanged += OnTerminalDirectoryChanged;
            doc.ProjectFileChanged += OnProjectFileChanged;
            doc.ClaudeCodeDetected += OnClaudeCodeDetected;
            doc.TaskDropped += OnTaskDroppedOnTerminal;

            // Wire up "Launch as..." context menu support
            doc.GetAvailableIdentities = () => GetAvailableIdentities().ToArray();
            doc.LaunchAsIdentityRequested += OnLaunchAsIdentityRequested;
            WireStartScreenEvents(doc);

            // Wait for renderer (WebView2/xterm.js) to be ready
            void rendererReadyHandler(object s, EventArgs e)
            {
                doc.RendererReady -= rendererReadyHandler;
                tcs.TrySetResult(doc);
            }
            doc.RendererReady += rendererReadyHandler;

            // Show as tab
            doc.Show(_dockPanel, DockState.Document);

            // Apply font size and saved split ratios
            float terminalFontSize = fontSize ?? _settings?.GetTerminalFontSize() ?? 10f;
            doc.SetFontSize(terminalFontSize);
            if (_settings != null)
            {
                doc.ApplyAgentSplitRatio(_settings.GetAgentPanelSplitRatio());
                doc.ApplyHudSplitRatio(_settings.GetHudSplitRatio());
                ApplySavedHudTabZooms(doc);
                doc.ApplyStatusBarHeight(_settings.GetStatusBarHeight());
            }

            _lastActiveTerminal = doc;

            return tcs.Task;
        }

        /// <summary>
        /// Waits for the WebView2 renderer to be ready.
        /// </summary>
        private async Task<bool> WaitForRendererReadyAsync(TerminalDocument doc, int timeoutMs = 5000)
        {
            // Check if already ready (event may have already fired)
            if (doc.IsRendererReady)
            {
                return true;
            }

            var tcs = new TaskCompletionSource<bool>();

            void rendererReadyHandler(object s, EventArgs e)
            {
                doc.RendererReady -= rendererReadyHandler;
                tcs.TrySetResult(true);
            }

            doc.RendererReady += rendererReadyHandler;

            var delayTask = Task.Delay(timeoutMs);
            var winner = await Task.WhenAny(tcs.Task, delayTask);
            if (winner == delayTask)
            {
                doc.RendererReady -= rendererReadyHandler;
                return false;
            }

            return true;
        }

        private void OnTerminalFontSizeChanged(object sender, FontSizeChangedEventArgs e)
        {
            // Save all terminal states immediately so per-terminal font sizes
            // persist even on crash (not just on clean app close)
            SaveSession();
        }

        private void OnAgentSplitRatioChanged(object sender, double ratio)
        {
            _settings?.SetAgentPanelSplitRatio(ratio);
            // Apply to all other terminals
            var source = sender as TerminalDocument;
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                if (doc != source) doc.ApplyAgentSplitRatio(ratio);
            }
        }

        private void OnHudSplitRatioChanged(object sender, double ratio)
        {
            _settings?.SetHudSplitRatio(ratio);
            // Apply to all other terminals
            var source = sender as TerminalDocument;
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                if (doc != source) doc.ApplyHudSplitRatio(ratio);
            }
        }

        private void OnStatusBarHeightChanged(object sender, int height)
        {
            _settings?.SetStatusBarHeight(height);
            // Apply to all other terminals
            var source = sender as TerminalDocument;
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                if (doc != source) doc.ApplyStatusBarHeight(height);
            }
        }

        /// <summary>
        /// HUD zoom keys currently being propagated, so a propagation echo does not re-enter — while a
        /// genuine change to a DIFFERENT tab arriving mid-loop is still honoured.
        /// </summary>
        private readonly HashSet<string> _hudZoomSyncInFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _suppressAgentPanelZoomSync;

        /// <summary>
        /// Restores every HUD tab's own saved zoom into a terminal document.
        /// </summary>
        /// <remarks>
        /// <para>Replaces a single global apply. Restore was already reaching every tab before this
        /// ticket — that half was never broken — but it carried ONE value for all of them, which is what
        /// made per-tab saving pointless without this change.</para>
        /// <para>The browser bucket is applied even when no browser tab is open. Applying a key with no
        /// matching tab changes nothing on screen, but it records the value in the container, so a
        /// browser tab opened LATER adopts the remembered zoom instead of starting at 1.0 and looking
        /// like the bug this ticket fixes.</para>
        /// <para>Keys with no saved value fall back to the pre-per-tab global inside
        /// <see cref="SettingsService.GetHudTabZoom"/>, so an existing install sees no change on upgrade.</para>
        /// </remarks>
        private void ApplySavedHudTabZooms(TerminalDocument doc)
        {
            if (doc == null || _settings == null) return;

            foreach (var key in doc.HudZoomKeys
                         .Concat(new[] { HudTabContainer.BrowserZoomKey })
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                doc.ApplyHudTabZoom(key, _settings.GetHudTabZoom(key));
            }
        }

        /// <summary>
        /// Persists one HUD tab's zoom and mirrors it to the SAME tab in every other open terminal.
        /// </summary>
        /// <remarks>
        /// <para>Re-entrancy is guarded PER KEY, not by a single flag. Propagating a zoom applies it to
        /// other documents, and an apply can come back as a change; a process-wide bool would also drop
        /// a legitimate change to a DIFFERENT tab that arrived during that loop, which is a silent lost
        /// write of exactly the kind this ticket exists to fix.</para>
        /// <para>This replaces OnTaskHudZoomChanged, which wrote the single global TaskHudZoom. Keeping
        /// that write here would defeat the whole ticket: the global key is the fallback for tabs that
        /// have never been zoomed individually, so writing it from the Tasks tab would move every other
        /// untouched tab too — Option A behaviour leaking back in through the save path.</para>
        /// </remarks>
        private void OnHudTabZoomChanged(object sender, HudTabZoomChangedEventArgs e)
        {
            if (e == null || string.IsNullOrEmpty(e.ZoomKey)) return;
            if (!_hudZoomSyncInFlight.Add(e.ZoomKey)) return;
            try
            {
                _settings?.SetHudTabZoom(e.ZoomKey, e.Zoom);

                // Apply to the same tab in all other terminals
                var source = sender as TerminalDocument;
                foreach (var doc in _gridManager.GetAllTerminalDocuments())
                {
                    if (doc != source) doc.ApplyHudTabZoom(e.ZoomKey, e.Zoom);
                }
            }
            finally
            {
                _hudZoomSyncInFlight.Remove(e.ZoomKey);
            }
        }

        private void OnEmbeddedAgentPanelZoomChanged(double zoom)
        {
            if (_suppressAgentPanelZoomSync) return;
            _suppressAgentPanelZoomSync = true;
            _settings?.SetAgentPanelZoom(zoom);
            // Apply to all other embedded agent panels
            foreach (var kvp in _embeddedAgentMap)
            {
                kvp.Value.Control.SetZoomFactor(zoom);
            }
            _suppressAgentPanelZoomSync = false;
        }

        private void OnTerminalClicked(object sender, EventArgs e)
        {
            // Close any open dropdown menus when terminal is clicked
            _gridDropdown?.HideDropDown();
            // Settings button doesn't need dropdown hiding
            _recentFoldersDropdown?.HideDropDown();

            // Track which terminal was clicked for features like Recent Folders
            // (DockPanelSuite's ActiveDocument is unreliable with WebView2)
            if (sender is TerminalControl terminal)
            {
                foreach (var doc in _gridManager.GetAllTerminalDocuments())
                {
                    if (doc.Terminal == terminal)
                    {
                        _lastActiveTerminal = doc;

                        // The borders move below, so the active-pane events must not later treat
                        // this pane as already shown when it is not (GH #74).
                        _activeTerminalShown = doc;

                        // Update focus borders — ActiveDocumentChanged doesn't fire reliably
                        // with WebView2, so we must update borders directly on click
                        SuspendLayout();
                        foreach (var termDoc in _gridManager.GetAllTerminalDocuments())
                        {
                            termDoc.SetFocusBorder(termDoc == doc);
                        }
                        ResumeLayout(true);

                        // The rail is the THIRD consumer of this event and was the one added last
                        // (task 8ca83257). Focus reaches the app by three routes — a card click, a
                        // TAB click (OnActiveDocumentChanged, wired by 42052f0c item 10), and a
                        // click into the terminal BODY, which lands here precisely because
                        // ActiveDocumentChanged does not fire for a WebView2-hosted terminal. The
                        // rail watched the first two. The green border above proved the third was
                        // detectable all along; nothing was telling the rail about it.
                        SyncAttentionPanelFocus(doc);

                        break;
                    }
                }
            }
        }

        private void OnTerminalDirectoryChanged(object sender, DirectoryChangedEventArgs e)
        {
            _debugLogService?.Trace("OnTerminalDirectoryChanged", $"Directory changed to: {e.Directory}");
            if (!string.IsNullOrEmpty(e.Directory))
            {
                _settings?.SetLastDirectory(e.Directory);

                // Auto-detect project in the new directory
                var project = _projectService?.DiscoverProject(e.Directory);
                if (project != null)
                {
                    // Check if registered
                    if (!_projectService.IsProjectRegistered(e.Directory))
                    {
                        // Offer to register the project
                        OfferProjectRegistration(e.Directory, project);
                    }
                    else
                    {
                        // Update current project
                        _currentProject = project;
                        RefreshDashboardProjectInfo();
                    }
                }
                else
                {
                    // Not a project directory - clear the current project
                    _currentProject = null;
                    RefreshCurrentProject();
                    RefreshDashboardProjectInfo();
                }

                // Index sessions for this project directory in the background
                Task.Run(async () => await _sessionIndexingService?.IndexProjectSessionsAsync(e.Directory));
            }
        }

        private void OfferProjectRegistration(string directory, Models.Project discoveredProject)
        {
            // For auto-discovered projects (with existing .claude/project.json),
            // automatically add them to the registry
            if (!_projectService.IsProjectRegistered(directory))
            {
                // Auto-register the discovered project (skipped when its id belongs to another folder)
                _projectService.AutoRegisterDiscoveredProject(directory, discoveredProject);
                // A project deleted in MT is not current, though its folder still holds project.json (GitHub #102).
                _currentProject = _projectService.IsDeletedProject(discoveredProject?.Id) ? null : discoveredProject;
            }
        }

        private void OnProjectFileChanged(object sender, EventArgs e)
        {
            // project.json was created or modified - re-read the current project
            _debugLogService?.Trace("MainForm", $"OnProjectFileChanged received from {sender}");
            RefreshCurrentProject();
        }

        private void OnRegistryChangedExternally(object sender, EventArgs e)
        {
            // Registry file changed (e.g., by Claude Code adding a new project)
            // Refresh on UI thread
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnRegistryChangedExternally(sender, e)));
                return;
            }

            _debugLogService?.Trace("MainForm", "Registry changed externally - refreshing the current project and tasks panel");
            RefreshCurrentProject();
            _tasksPanel?.RefreshProjects();
        }

        private async void OnClaudeCodeDetected(object sender, EventArgs e)
        {
            // Claude Code was detected running in a terminal
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnClaudeCodeDetected(sender, e)));
                return;
            }

            _debugLogService?.Trace("MainForm", "Claude Code detected in terminal");

            // Get the terminal document
            var doc = sender as TerminalDocument;
            string workingDir = doc?.GetWorkingDirectory();

            // Check if this directory is already registered
            if (!string.IsNullOrEmpty(workingDir))
            {
                var project = _projectService?.DiscoverProject(workingDir);
                if (project != null)
                {
                    // Already registered
                    _currentProject = project;
                }
                else
                {
                    _currentProject = null;
                }

                // Index sessions for this project when Claude starts (fire-and-forget)
                _ = Task.Run(async () => await _sessionIndexingService?.IndexProjectSessionsAsync(workingDir));
            }

            // Quiet start (GitHub #34, task e0fa9d90): nothing is typed, so the user gets an idle
            // prompt. The SessionStart hook has already registered the session without asking for
            // session-start. A deliberately injected command (e.g. the New Project flow's /new-project)
            // is a separate handler and still runs.
            if (doc != null && doc.IsQuietStart)
            {
                _debugLogService?.Trace("MainForm", "Claude Code detected: quiet start, 'initializing...' not injected");
                return;
            }

            // Auto-initialize Claude Code by injecting "initializing..." to trigger startup hooks.
            // Uses TypeInput (atomic xterm.js character typing + Enter) instead of the old
            // two-step InjectInputAsync (ConPTY write + separate JS Enter) which caused
            // double-injection when the Enter key failed and the retry wrote text again.
            if (doc != null && doc.IsRendererReady)
            {
                // Wait for Claude Code to finish showing its banner and prompt before injecting.
                // Detection fires on the version-anchored banner (ClaudeStartupDetector), but the input prompt
                // may not be ready yet. Wait 1.5s for the prompt to appear.
                await Task.Delay(1500);
                _debugLogService?.Trace("MainForm", "Post-detection delay complete, injecting 'initializing...' via TypeInput");
                _ = doc.TypeInput("initializing...", "cr", 20);
            }
            else
            {
                // Previously a silent skip: the pane then sits on its banner exactly as it does when
                // the banner is never detected, and the log could not tell the two apart (task 00cdd389).
                _debugLogService?.Warning("MainForm",
                    $"Claude Code detected but 'initializing...' NOT injected: {(doc == null ? "sender is not a TerminalDocument" : "renderer not ready")}");
            }
        }

        private async void OnTaskDroppedOnTerminal(object sender, TaskDroppedEventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => OnTaskDroppedOnTerminal(sender, e)));
                return;
            }

            var doc = sender as TerminalDocument;
            if (doc == null) return;

            // The terminal's identity, never its TabText: with no CustomTitle that is the shell's console
            // title, and the task would be claimed for an agent that does not exist (158d60ac).
            string agentName = !string.IsNullOrEmpty(doc.OriginalAgentName) ? doc.OriginalAgentName : doc.CustomTitle;
            _debugLogService?.Info("MainForm", $"Task '{e.Title}' (ID: {e.TaskId}) dropped on terminal '{agentName ?? "(no identity)"}'");

            // Auto-claim the task for this terminal's agent. A terminal with no identity yet is left to
            // claim it itself: the prompt typed below tells it to.
            var broker = _mcpServer?.Broker;
            if (broker != null && string.IsNullOrEmpty(agentName))
            {
                _debugLogService?.Warning("MainForm", $"Task {e.TaskId} dropped on a terminal with no agent identity; not auto-claiming");
            }
            else if (broker != null)
            {
                var result = broker.ClaimTask(e.TaskId, agentName);
                if (result.Success)
                {
                    _debugLogService?.Info("MainForm", $"Task {e.TaskId} auto-claimed by {agentName}");
                }
                else
                {
                    _debugLogService?.Warning("MainForm", $"Failed to claim task {e.TaskId}: {result.Error}");
                }
            }

            // Type a prompt into the terminal so the agent starts working on the task
            string prompt = $"Pick up kanban task \"{e.Title}\" (ID: {e.TaskId}). Claim it and start working on it using /kanban-task.";

            // ⚠️ THE FALLBACK HERE USED TO BE `doc.TypeInput(prompt)`, AND IT HAD NO REACHABLE SUCCESS
            // CASE (task f420feeb, census F5). The argument does not depend on enumerating the ways an
            // injection can fail, and deliberately so — the first version of this comment DID rest on
            // such a list, named one pre-write failure when there are at least two, and read as
            // exhaustive. A list nobody can prove complete is the wrong shape for this claim.
            //
            // The shape that holds regardless: the fallback could only ever HELP in the case where the
            // text never reached ConPTY, and it could only ever WORK in the case where it would have.
            // Those two sets do not intersect.
            //   - Typed characters travel renderer -> OnRendererDataReceived, which discards them
            //     unless `_terminal != null && _terminal.IsRunning` (TerminalControl.cs:600).
            //   - A live, running terminal is exactly the condition under which InjectInputAsync's own
            //     `_terminal.Write(text)` (TerminalControl.cs:379) already delivered the prompt — that
            //     write happens BEFORE Enter is attempted, so a false return after it leaves the text
            //     sitting in the composer.
            // So whenever re-typing could have been needed it was discarded, and whenever it could run
            // it was not needed and appended a second copy of the prompt to the first.
            //
            // ⚠️ WHAT MAKES THOSE SETS DISJOINT, stated because the argument silently depends on it
            // (peer review). The shape that would break it is a write that FAILS while the terminal is
            // running — that would put one case in both sets at once. It cannot happen, and not by
            // luck: `_terminal.Write(text)` at TerminalControl.cs:379 sits OUTSIDE the try that wraps
            // the rest of InjectSingleInputAsync, and TerminalDocument.InjectInputAsync does not catch
            // either. So a throwing write PROPAGATES as an exception rather than being converted into
            // `false`, and this `if (!injected)` block is never reached on that path at all.
            // A disjointness claim resting on an unstated exception-propagation property is one
            // refactor away from being wrong — wrap that write in a try that returns false, and the
            // sets intersect again with nothing here to notice.
            //
            // Retry the SUBMIT instead, which is what SendEnterAsync is for ("used to retry Enter
            // submission when text was already written"). It adds no text, so it cannot duplicate;
            // if the composer is genuinely empty it submits nothing.
            //
            // ⚠️ AND NOTE WHAT THIS CORRECTS: the comment at the OnClaudeCodeDetected site above
            // states that moving to TypeInput fixed "double-injection when the Enter key failed and
            // the retry wrote text again". True of THAT site; this one kept the defect the whole
            // time, three lines from a comment announcing its removal.
            bool injected = await doc.InjectInputAsync(prompt);
            if (!injected)
            {
                _debugLogService?.Warning("MainForm", $"Task-drop injection for '{e.TaskId}' reported failure; retrying the Enter only (the prompt may already be in the composer).");

                if (!await doc.SendEnterAsync())
                {
                    _debugLogService?.Error("MainForm", $"Task-drop prompt for '{e.TaskId}' could not be submitted to '{agentName}'. It may be sitting unsent in the composer — NOT retyped, because that is what used to submit it twice.");
                }
            }
        }

        private void OnRecentFoldersDropDownOpening(object sender, EventArgs e)
        {
            _recentFoldersDropdown.DropDownItems.Clear();
            Color textColor = _currentTheme.IsDark ? Color.White : Color.FromArgb(30, 30, 30);

            var recentDirs = _settings?.GetRecentDirectories();

            if (recentDirs == null || recentDirs.Count == 0)
            {
                var emptyItem = new ToolStripMenuItem("(No recent folders)")
                {
                    Enabled = false,
                    ForeColor = textColor
                };
                _recentFoldersDropdown.DropDownItems.Add(emptyItem);
            }
            else
            {
                foreach (string dir in recentDirs)
                {
                    var item = new ToolStripMenuItem(dir)
                    {
                        Tag = dir,
                        ForeColor = textColor
                    };
                    item.Click += OnRecentFolderItemClick;
                    _recentFoldersDropdown.DropDownItems.Add(item);
                }
            }
        }

        private void OnRecentFolderItemClick(object sender, EventArgs e)
        {
            if (sender is ToolStripMenuItem menuItem && menuItem.Tag is string directory)
            {
                // Use _lastActiveTerminal instead of _dockPanel.ActiveDocument
                // because DockPanelSuite's ActiveDocument is unreliable with WebView2
                var doc = _lastActiveTerminal ?? ActiveTerminalPane();
                if (doc != null)
                {
                    // Send cd command with Enter key (\r)
                    string cdCommand = $"cd \"{directory}\"\r";
                    doc.Terminal.Write(cdCommand);
                    doc.FocusTerminal();
                }
            }
        }

        private void CloseCurrentTerminal()
        {
            if (ActiveTerminalPane() is TerminalDocument doc)
            {
                doc.Close();
            }
        }

        private void ApplyGridLayout(GridLayoutManager.GridPreset preset)
        {
            int existingCount = _gridManager.GetDockedTerminalDocuments().Count;
            int neededCount = GetTerminalCountForPreset(preset);

            // Top up with Home tabs (task a7d3e675). Each added pane goes through AddNewTerminal, the
            // same path as "+ New", with NO launch parameter: no shell starts and no team name is taken
            // until the user picks something on the start screen. This loop used to build and start
            // terminals itself (pre-register a pool name, then StartTerminal at the last directory), so
            // a layout produced named PowerShells whose HUDs showed other projects' tasks. That private
            // copy of the wiring had already drifted once (task 0d72698a lost zoom here), so it is gone
            // rather than shared.
            //
            // forceTabMode docks with DockState.Document, exactly as the old loop did, so ApplyPreset
            // below still places every pane in its grid slot. AddNewTerminal's own MaxGridPanes
            // placement is bypassed on purpose, because ApplyPreset owns placement here.
            //
            // AddNewTerminal also makes each new pane the last active terminal, which the old loop never
            // did. Put the user's terminal back so Recent-folder cd and similar still target it.
            var previousLastActive = _lastActiveTerminal;
            for (int i = existingCount; i < neededCount; i++)
            {
                AddNewTerminal(forceTabMode: true);
            }
            if (previousLastActive != null && !previousLastActive.IsDisposed)
            {
                _lastActiveTerminal = previousLastActive;
            }

            // Apply the layout. A preset with fewer slots than open terminals closes nothing:
            // ArrangeAsGrid lays out the first rows*cols documents and leaves the rest where they are.
            _gridManager.ApplyPreset(preset);
        }

        private int GetTerminalCountForPreset(GridLayoutManager.GridPreset preset)
        {
            switch (preset)
            {
                case GridLayoutManager.GridPreset.Horizontal2:
                case GridLayoutManager.GridPreset.Vertical2:
                    return 2;
                case GridLayoutManager.GridPreset.Horizontal3:
                case GridLayoutManager.GridPreset.Vertical3:
                    return 3;
                case GridLayoutManager.GridPreset.Grid2x2:
                    return 4;
                case GridLayoutManager.GridPreset.Grid2x3:
                case GridLayoutManager.GridPreset.Grid3x2:
                    return 6;
                default:
                    return 4;
            }
        }

        /// <summary>
        /// The active terminal pane, when the Owner is typing in it (<see cref="Services.PaneFocusGuard.ShouldKeepFocus"/>:
        /// unsent text on its input line, or a keystroke within the typing window) and it is not
        /// <paramref name="newPaneId"/>; else null (task 2be35d18). Only the ACTIVE pane is a candidate:
        /// <c>LastUserInputUtc</c> also counts text MT types into a pane itself, and MT types into panes the
        /// Owner is not in (a new helper's first prompt). UI thread.
        /// </summary>
        private TerminalDocument OwnerTypingPane(string newPaneId)
        {
            if (!(ActiveTerminalPane() is TerminalDocument active) || active.IsDisposed) return null;
            return IsOwnerTypingIn(active, newPaneId) ? active : null;
        }

        private static bool IsOwnerTypingIn(TerminalDocument pane, string newPaneId) =>
            Services.PaneFocusGuard.ShouldKeepFocus(pane.DocId, pane.Terminal?.LastUserInputUtc,
                pane.Terminal?.InputLineHasTypedText == true, newPaneId, DateTime.UtcNow);

        /// <summary>
        /// Task 2be35d18: a web view MT added for an agent (a subagent's panel, an agent's HUD browser tab)
        /// finished loading a page. Decided at load time, from the state then, never from a pane remembered
        /// earlier, so it cannot send the Owner back to a pane they have since left: when the web view holds
        /// keyboard focus, the Owner pressed a key in the active pane within the typing window, and that
        /// keystroke is the Owner's last input of any kind (<see cref="Services.PaneFocusGuard.OwnerActedAfterKeystroke"/>),
        /// that pane's terminal gets focus back. So a click into the page, the usual way the Owner puts
        /// focus there, keeps it there; so does a mouse move, which cannot be told apart.
        /// Unsent text alone does not count here, so a page the Owner is reading keeps focus when an agent
        /// reloads it. Logged when the web view holds focus, so a live steal can be told from a path this
        /// does not cover. UI thread.
        /// </summary>
        private void KeepFocusAfterWebLoad(string what, bool webViewHasFocus)
        {
            if (!webViewHasFocus) return;
            var active = ActiveTerminalPane();
            var typedAt = active?.Terminal?.LastUserInputUtc;
            // The Owner's last input of any kind must be that keystroke: a click into the page since then
            // (or a mouse move, which cannot be told apart) means focus stays where it is.
            var typing = active != null && !active.IsDisposed && typedAt.HasValue
                && Services.PaneFocusGuard.ShouldKeepFocus(active.DocId, typedAt, false, null, DateTime.UtcNow)
                && !Services.PaneFocusGuard.OwnerActedAfterKeystroke(Services.OwnerInputClock.LastInputAge(), DateTime.UtcNow - typedAt.Value)
                ? active : null;
            _debugLogService?.Info("FocusGuard", typing != null
                ? $"{what} took focus while you were typing in '{typing.TabText}'; focus given back."
                : $"{what} has focus; you were not typing in the active pane, or did something since, so it keeps it.");
            if (typing == null) return;
            typing.FocusTerminal();
            _lastActiveTerminal = typing;
        }

        private TerminalDocument _previousActiveDoc;

        /// <summary>
        /// Task 2be35d18, evidence only: logs a switch to another pane while the Owner was typing in the
        /// pane that was active, with MT's calling methods. An Owner's tab click shows few or no MT frames
        /// (it comes through DockPanelSuite); a steal shows the MT code that did it. It sees only switches
        /// DockPanelSuite reports, not a web view taking focus inside a pane. Changes nothing.
        /// </summary>
        private void LogSwitchAfterTyping(TerminalDocument activeDoc)
        {
            if (activeDoc == null) return;
            var previous = _previousActiveDoc;
            _previousActiveDoc = activeDoc;
            if (previous == null || previous == activeDoc || previous.IsDisposed) return;
            if (!IsOwnerTypingIn(previous, activeDoc.DocId)) return;

            // MT's own frames only: DockPanelSuite and framework frames would use up the list first.
            var callers = (new System.Diagnostics.StackTrace(1, false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>())
                .Select(f => f.GetMethod())
                .Where(m => m?.DeclaringType?.Namespace?.StartsWith("MultiTerminal", StringComparison.Ordinal) == true)
                .Select(m => $"{m.DeclaringType.Name}.{m.Name}")
                .Take(12);
            _debugLogService?.Info("FocusGuard",
                $"'{activeDoc.TabText}' became active while you were typing in '{previous.TabText}'. Called from: {string.Join(" < ", callers)}");
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            OnHostWindowActivated(this);
        }

        private void OnContentAddedForActivation(object sender, DockContentEventArgs e)
        {
            if (e.Content is TerminalDocument doc)
            {
                doc.DockStateChanged -= OnTerminalDockStateChangedForActivation;
                doc.DockStateChanged += OnTerminalDockStateChangedForActivation;
            }

            // A pane restored straight into a floating window never changes dock state, and its window
            // may not exist yet while it is being added: look again once the layout has settled.
            if (IsHandleCreated)
                BeginInvoke(new Action(HookFloatWindowsForActivation));
        }

        private void OnTerminalDockStateChangedForActivation(object sender, EventArgs e) => HookFloatWindowsForActivation();

        /// <summary>
        /// Wires every floating window's Activated event once. Called when content is added, when a pane
        /// changes dock state, and when the active pane changes (a pane dragged from one floating window into
        /// another stays Float, so only the last of these sees its new window).
        /// </summary>
        private void HookFloatWindowsForActivation()
        {
            try
            {
                if (_dockPanel == null || _dockPanel.IsDisposed)
                    return;
                foreach (var floatWindow in _dockPanel.FloatWindows)
                {
                    if (floatWindow == null || floatWindow.IsDisposed || !_activationHookedWindows.Add(floatWindow))
                        continue;
                    floatWindow.Activated += (s, _) => OnHostWindowActivated((Form)s);
                    floatWindow.Disposed += (s, _) => _activationHookedWindows.Remove((Form)s);

                    // Activated before it was wired (Alt+Tab straight into a just-restored window): that
                    // activation was missed, so act on it now. The usual guards still apply.
                    if (Form.ActiveForm == floatWindow)
                        OnHostWindowActivated(floatWindow);
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"HookFloatWindowsForActivation error: {ex.Message}");
            }
        }

        /// <summary>
        /// A MultiTerminal window was activated. Read the mouse now, while it still says how the window was
        /// activated, and restore after the activation has finished moving focus (task 76a9d71a).
        /// </summary>
        private void OnHostWindowActivated(Form window)
        {
            try
            {
                if (window.IsDisposed || !IsHandleCreated)
                    return;
                bool mouseButtonDown = Control.MouseButtons != System.Windows.Forms.MouseButtons.None;
                BeginInvoke(new Action(() => RestoreTerminalFocusOnActivate(window, mouseButtonDown)));
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"OnHostWindowActivated error: {ex.Message}");
            }
        }

        /// <summary>
        /// Puts the keyboard focus back in the pane with the green border, if that pane is in
        /// <paramref name="window"/> and focus is not in some other control there. See <see cref="ActivationFocus"/>.
        /// </summary>
        private void RestoreTerminalFocusOnActivate(Form window, bool mouseButtonDown)
        {
            try
            {
                if (window.IsDisposed || Form.ActiveForm != window)
                    return;

                // A DockContent is itself a Form, so FindForm() would return the pane: TopLevelControl
                // is the window it sits in (the main window or a floating one).
                // A pane showing its Home screen has no terminal to type into: it does not count.
                TerminalDocument bordered = null;
                // Contents, not Documents: a pane in a floating window is not a document.
                foreach (var doc in _dockPanel.Contents.OfType<TerminalDocument>())
                {
                    if (doc.HasFocusBorder && !doc.IsDisposed && !doc.IsStartScreenVisible && doc.TopLevelControl == window)
                    {
                        bordered = doc;
                        break;
                    }
                }

                var focused = FocusStateOf(window, out TerminalDocument focusedPane);
                switch (ActivationFocus.Decide(mouseButtonDown, bordered != null, focused))
                {
                    case ActivationFocusTarget.FocusedPane:
                        focusedPane?.FocusTerminal();
                        break;
                    case ActivationFocusTarget.BorderedPane:
                        bordered?.FocusTerminal();
                        break;
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"RestoreTerminalFocusOnActivate error: {ex.Message}");
            }
        }

        /// <summary>
        /// Follows the ActiveControl chain to the control that really has focus in the window. Only the
        /// terminal itself counts as Terminal: a pane's agent panel, HUD or start screen is another control,
        /// and focus there is kept. <paramref name="focusedPane"/> is the pane whose terminal has focus.
        /// </summary>
        private static ActivationFocusState FocusStateOf(Form window, out TerminalDocument focusedPane)
        {
            focusedPane = null;
            Control c = window.ActiveControl;
            while (c is ContainerControl cc && cc.ActiveControl != null)
                c = cc.ActiveControl;

            // Nothing active, or only a container with nothing deeper (DockPanelSuite's dock panel, a pane,
            // or a pane's own document form): not a control you were typing in.
            if (c == null || c is DockPanel || c is DockPane || c is TerminalDocument)
                return ActivationFocusState.Nothing;

            for (Control p = c; p != null; p = p.Parent)
            {
                if (p is TerminalDocument doc)
                {
                    var terminal = doc.Terminal;
                    if (terminal != null && (terminal == c || terminal.Contains(c)))
                    {
                        focusedPane = doc;
                        return ActivationFocusState.Terminal;
                    }
                    return ActivationFocusState.OtherControl;
                }
            }
            return ActivationFocusState.OtherControl;
        }

        /// <summary>
        /// The terminal the Owner is in, docked or floated (GH #74); see
        /// <see cref="GridLayoutManager.ActiveTerminalOrDocument"/>.
        /// </summary>
        private TerminalDocument ActiveTerminalPane()
            => GridLayoutManager.ActiveTerminalOrDocument(_dockPanel) as TerminalDocument;

        /// <summary>
        /// A floated terminal becoming active (GH #74). It never becomes the active DOCUMENT, so
        /// <see cref="OnActiveDocumentChanged"/> does not fire for it, nor for the move back to a
        /// docked pane that was the active document all along. A tool panel becoming active changes
        /// nothing, as before.
        /// </summary>
        private void OnActiveContentChanged(object sender, EventArgs e)
        {
            if (_dockPanel.ActiveContent is TerminalDocument doc)
                OnActiveTerminalChanged(doc);
        }

        /// <summary>
        /// The docked active document changed. That can happen alone while a FLOATED terminal is the
        /// active content (a tab dragged out to float; an agent closing the docked active pane), so the
        /// active pane is asked for rather than the document: a floated terminal the Owner is working
        /// in keeps its focus and borders (GH #74, pipeline debugger).
        /// </summary>
        private void OnActiveDocumentChanged(object sender, EventArgs e)
            => OnActiveTerminalChanged(ActiveTerminalPane());

        private void OnActiveTerminalChanged(TerminalDocument activeDoc)
        {
            // Both events report a docked tab switch (ActiveContentChanged first); act once.
            if (activeDoc != null && ReferenceEquals(activeDoc, _activeTerminalShown))
                return;
            _activeTerminalShown = activeDoc;

            try
            {
                LogSwitchAfterTyping(activeDoc);
                HookFloatWindowsForActivation();

                // The Attention Rail's highlight has to follow focus changed by clicking a TAB,
                // not just focus it requested itself (task 42052f0c, pipeline run 1).
                SyncAttentionPanelFocus(activeDoc);

                // Update focus borders on all terminals
                SuspendLayout();
                foreach (var termDoc in _gridManager.GetAllTerminalDocuments())
                {
                    termDoc.SetFocusBorder(termDoc == activeDoc);
                }
                ResumeLayout(true);

                if (activeDoc != null)
                {
                    // Focus the terminal when switching
                    activeDoc.FocusTerminal();

                    // If we just switched TO a Home screen, re-read its project list so the
                    // "Last opened" card data reflects any stamp that landed while the tab sat
                    // inactive — a safety net beyond the ProjectOpened live-refresh, and it also
                    // covers stamps from paths we don't hook (e.g. startup restore) (task 17bf9fae).
                    if (activeDoc.IsStartScreenVisible)
                        activeDoc.RefreshStartScreenProjects();
                }

                // Force all panes to refresh their tab strips to show correct active state
                var refreshedPanes = new HashSet<object>();
                foreach (var termDoc in _gridManager.GetAllTerminalDocuments())
                {
                    if (termDoc.Pane?.TabStripControl != null && refreshedPanes.Add(termDoc.Pane))
                    {
                        termDoc.Pane.TabStripControl.Refresh();
                    }
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"OnActiveTerminalChanged error: {ex.Message}");
            }
        }

        /// <summary>
        /// Subscribes the launch record (task 7d20e94c item 2) to a pane. Called at every
        /// TerminalDocument creation site, next to its TerminalExited subscription.
        /// </summary>
        private void WirePaneLaunchRecording(TerminalDocument doc)
        {
            doc.LaunchBegan += OnPaneLaunchBegan;
            doc.ClaudeSessionAdopted += OnPaneClaudeSessionAdopted;
            doc.FormClosing += OnPaneFormClosing;
            doc.BatchCloseRequested += OnPaneBatchCloseRequested;
            doc.SessionExited += OnPaneSessionExited;
            WireSpokenReplies(doc);

            // Task 3d51315b: the owner answering a turn-end question (or simply taking their turn)
            // clears that card at once, instead of when the agent's reply next runs a tool. Wired here
            // because this is the one call every pane creation site makes.
            if (doc.Terminal != null)
                doc.Terminal.PromptSubmitted += (s, e) => OnPanePromptSubmitted(doc);

            // Task e4924065: the header's GitHub band follows the pane's project.
            doc.GitHubLinkRequested += OnPaneGitHubLinkRequested;
            doc.SettingsProjectChanged += (s, projectId) => PostUi(() => RefreshGitHubBands(null));
        }

        private void OnPanePromptSubmitted(TerminalDocument doc)
        {
            try
            {
                string agent = doc?.OriginalAgentName;
                if (string.IsNullOrWhiteSpace(agent)) return;
                _mcpServer?.Broker?.AgentAttention?.NoteOwnerReplied(agent);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"OnPanePromptSubmitted error: {ex.Message}");
            }
        }

        // Item 8: panes MT is closing itself (close_helper, closed with their PM), which never ask about
        // their own helpers, and the PM panes whose "also close helpers?" question is on screen.
        private readonly HashSet<string> _panesClosedByMt = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _helperClosePromptOpen = new HashSet<string>(StringComparer.Ordinal);

        // Item 8 review fix: while a batch close runs, OnPaneFormClosing records here which helpers each
        // PM's answer handled (Yes: closed with it; No: keep running). Null outside a batch.
        private Dictionary<string, IReadOnlyList<string>> _batchHelpersHandled;

        // GH #74: true while a batch close is asking its questions (before anything closes), so a second
        // batch started from inside a question is ignored.
        private bool _batchQuestionsOpen;

        // GH #74: while a batch close is CLOSING, each PM's recorded answer and the helpers its question
        // named. OnPaneFormClosing uses it and asks nothing: a PM with no recorded answer keeps its
        // helpers. Null outside the closing phase of a batch.
        private Dictionary<string, PaneBatchCloseQuestions.Recorded> _batchAnswers;

        /// <summary>
        /// The tab menu's Close All Tabs / Close all but this (task 7d20e94c item 8 review fix). Closing a
        /// fixed list one by one used to close a helper whose tab comes before its PM as a plain
        /// <c>pane_closed</c> (unresumable, never offered), and to go on closing a PM's helpers after
        /// Cancel kept the PM. <see cref="PaneBatchClose"/> decides the order and the skips: PMs before
        /// their helpers; a cancelled close stops the batch; helpers handled by a PM's Yes or No are not
        /// closed again (No means they keep running even though the batch named them).
        /// </summary>
        private void OnPaneBatchCloseRequested(object sender, PaneBatchCloseRequestedEventArgs e)
        {
            if (e != null)
                CloseTerminalBatch(e.Panes);
        }

        /// <summary>
        /// Closes several panes as one batch: the tab menu's Close All Tabs and Close all but this, and
        /// a floating window's close button (GH #74). Every "also close its helpers?" question is asked
        /// FIRST (<see cref="PaneBatchCloseQuestions"/>), so a Cancel closes nothing at all; then the panes
        /// close in <see cref="PaneBatchClose"/> order with those answers. True when every pane was
        /// handled; false when the batch was cancelled or stopped.
        /// </summary>
        private bool CloseTerminalBatch(IReadOnlyList<TerminalDocument> panes)
        {
            if (panes == null || panes.Count == 0)
                return true;
            if (_batchHelpersHandled != null || _batchQuestionsOpen)
            {
                // A batch inside a batch (a menu click while a question is up): ignore it.
                return false;
            }

            var byId = new Dictionary<string, TerminalDocument>(StringComparer.Ordinal);
            foreach (var pane in panes)
            {
                if (pane != null && !string.IsNullOrEmpty(pane.DocId))
                    byId.TryAdd(pane.DocId, pane);
            }

            var plan = new PaneBatchClose(
                panes.Where(p => p != null).Select(p => p.DocId),
                id => _paneLaunches?.GetOpenHelperDocIds(id));

            // Every question before any close, repeated until a pass asks nobody new (a question pumps
            // messages, so a helper can be spawned while it is up). While one is showing, a second batch
            // is ignored above.
            Dictionary<string, PaneBatchCloseQuestions.Recorded> answers;
            _batchQuestionsOpen = true;
            try
            {
                answers = PaneBatchCloseQuestions.AskAll(
                    plan.Order,
                    id => byId.TryGetValue(id, out var pm) && !pm.IsDisposed
                        ? OpenHelperPanesOf(pm).Select(h => h.DocId).ToList()
                        : null,
                    (id, helperIds) => AskCloseHelpers(
                        byId[id],
                        OpenHelperPanesOf(byId[id]).Where(h => helperIds.Contains(h.DocId, StringComparer.Ordinal)).ToList()));
            }
            finally
            {
                _batchQuestionsOpen = false;
            }

            if (answers == null)
            {
                _debugLogService?.Info("MainForm", "Batch close cancelled before anything closed (GH #74).");
                return false;
            }

            // MT may have begun exiting while a question was up; its shutdown pass owns every pane now.
            if (_paneLaunches?.IsShuttingDown == true)
                return false;

            _batchAnswers = answers;
            _batchHelpersHandled = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            try
            {
                for (var id = plan.Next(); id != null; id = plan.Next())
                {
                    if (!byId.TryGetValue(id, out var doc) || doc.IsDisposed || doc.DockPanel == null)
                    {
                        // Already gone: the Owner closed it by hand in another window while a question
                        // was up (floating windows are not disabled by it). The helpers its recorded
                        // answer covered leave the batch, as they would have had the batch closed it:
                        // that close asked its own question, and its answer stands (pipeline debugger).
                        if (_batchAnswers.TryGetValue(id, out var recordedForGone))
                            plan.ReportHelpersHandled(recordedForGone.Helpers);
                        continue;
                    }

                    _batchHelpersHandled.Clear();
                    doc.Close();
                    if (!doc.IsDisposed && doc.DockPanel != null)
                    {
                        _debugLogService?.Info("MainForm", $"Batch close stopped: closing '{doc.CustomTitle}' (docId={id}) was cancelled (task 7d20e94c item 8).");
                        plan.ReportCancelled();
                        break;
                    }

                    if (_batchHelpersHandled.TryGetValue(id, out var handled))
                        plan.ReportHelpersHandled(handled);
                }
            }
            finally
            {
                _batchHelpersHandled = null;
                _batchAnswers = null;
            }

            return !plan.Stopped;
        }

        /// <summary>The helper panes of <paramref name="pm"/>'s current launch that are still open.</summary>
        private List<TerminalDocument> OpenHelperPanesOf(TerminalDocument pm)
        {
            var helperDocIds = _paneLaunches?.GetOpenHelperDocIds(pm.DocId);
            if (helperDocIds == null || helperDocIds.Count == 0)
                return new List<TerminalDocument>();

            return _dockPanel.Contents.OfType<TerminalDocument>()
                .Where(d => d != pm && !d.IsDisposed && helperDocIds.Contains(d.DocId, StringComparer.Ordinal))
                .ToList();
        }

        /// <summary>
        /// Shows "also close <paramref name="pm"/>'s helpers?", owned by the window that holds the PM
        /// (GH #74: a floating window, or the main one), and returns the answer.
        /// </summary>
        private PaneBatchCloseQuestions.Answer AskCloseHelpers(TerminalDocument pm, List<TerminalDocument> helpers)
        {
            DialogResult answer;
            _helperClosePromptOpen.Add(pm.DocId);
            try
            {
                answer = MessageBox.Show(
                    DialogOwner(pm),
                    HelperCloseWithPm.Question(pm.CustomTitle, helpers.Select(h => h.CustomTitle).ToList()),
                    "Close helpers too?",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1);
            }
            finally
            {
                _helperClosePromptOpen.Remove(pm.DocId);
            }

            return answer == DialogResult.Yes ? PaneBatchCloseQuestions.Answer.CloseHelpersToo
                : answer == DialogResult.No ? PaneBatchCloseQuestions.Answer.KeepHelpers
                : PaneBatchCloseQuestions.Answer.Cancel;
        }

        /// <summary>
        /// The window a dialog should belong to (GH #74): the one holding <paramref name="context"/> when
        /// given, else the active form, else the main window, else any floating window, skipping any that
        /// is hidden or minimised. A dialog owned by a minimised window is hidden with it, and with
        /// floating windows the main window is often minimised while the Owner works elsewhere.
        /// </summary>
        private System.Windows.Forms.IWin32Window DialogOwner(Control context = null)
        {
            var candidates = new List<Form>
            {
                context?.TopLevelControl as Form,
                Form.ActiveForm,
                this,
            };
            if (_dockPanel != null)
                candidates.AddRange(_dockPanel.FloatWindows);

            // Never null: this window is always a candidate, so it is the fallback when none is usable.
            return DialogOwnerChoice.Pick(
                candidates,
                f => !f.IsDisposed && f.Visible && f.WindowState != FormWindowState.Minimized) ?? this;
        }

        /// <summary>
        /// The Owner is closing a pane (task 7d20e94c item 8). Every close of a docked pane goes through
        /// <c>Form.Close()</c> (the tab's ✕ via DockPanelSuite's <c>DockContentHandler.Close</c>, the tab
        /// menu's Close, and each pane of Close All / Close all but this, which
        /// <see cref="OnPaneBatchCloseRequested"/> orders PMs first and stops at a Cancel), so FormClosing
        /// is the one cancellable point BEFORE the pane leaves the dock. When this pane's launch spawned helper panes that are
        /// still open, ask once whether to close them too: Yes ends each helper's launch
        /// <c>closed_with_pm</c> first (so it comes back when this session is resumed) and closes it; No
        /// closes only this pane; Cancel keeps this pane open. Never asked during MT's shutdown, for a pane
        /// MT itself is closing, or for a pane with no open helper panes. A pane whose own process already
        /// exited (Home, claude ended) is still asked about: its helpers are what the Owner would lose.
        /// </summary>
        private void OnPaneFormClosing(object sender, FormClosingEventArgs e)
        {
            if (sender is not TerminalDocument pm || e == null || e.Cancel || _paneLaunches == null)
                return;
            if (_paneLaunches.IsShuttingDown || _panesClosedByMt.Contains(pm.DocId))
                return;
            if (_helperClosePromptOpen.Contains(pm.DocId))
            {
                // A second close gesture while the question is showing (nested message pump): ignore it.
                e.Cancel = true;
                return;
            }

            var helpers = OpenHelperPanesOf(pm);
            if (helpers.Count == 0)
                return;

            PaneBatchCloseQuestions.Answer answer;
            if (_batchAnswers == null)
            {
                answer = AskCloseHelpers(pm, helpers);
            }
            else if (_batchAnswers.TryGetValue(pm.DocId, out var recorded))
            {
                // A batch closing: the question was asked before anything closed (GH #74), and the answer
                // covers only the helpers it named, not one spawned since.
                answer = recorded.Answer;
                helpers = helpers.Where(h => recorded.Helpers.Contains(h.DocId, StringComparer.Ordinal)).ToList();
            }
            else
            {
                // A batch closing, and this PM gained helpers after its questions were asked. Nothing is
                // asked once closing has started, because a Cancel now would leave the batch half closed:
                // the PM closes and these helpers keep running (or close later as part of the batch, if
                // it named them).
                _debugLogService?.Info("MainForm", $"'{pm.CustomTitle}' gained helpers after the batch's questions; closing it without asking, its helpers keep running (GH #74).");
                return;
            }

            if (answer == PaneBatchCloseQuestions.Answer.Cancel)
            {
                e.Cancel = true;
                return;
            }

            // In a batch close, the helpers this answer handled (closed with the PM, or kept running) are
            // taken out of the rest of the batch.
            _batchHelpersHandled?.TryAdd(pm.DocId, helpers.Select(h => h.DocId).ToList());

            // MT may have begun exiting while the question was up; its shutdown pass owns every pane now.
            if (answer != PaneBatchCloseQuestions.Answer.CloseHelpersToo || _paneLaunches.IsShuttingDown)
                return;

            foreach (var helper in helpers)
            {
                if (helper.IsDisposed)
                    continue;
                _debugLogService?.Info("MainForm", $"Closing helper '{helper.CustomTitle}' (docId={helper.DocId}) with its PM '{pm.CustomTitle}' (task 7d20e94c item 8)");

                // End FIRST, as close_helper does: the pane_closed its Close raises then finds no open launch.
                _paneLaunches.OnHelperClosedWithPm(helper.DocId);
                _panesClosedByMt.Add(helper.DocId);
                try
                {
                    helper.Close();
                    if (!helper.IsDisposed)
                        helper.Dispose();
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"Closing helper {helper.DocId} with its PM failed: {ex.Message}");
                }
                finally
                {
                    _panesClosedByMt.Remove(helper.DocId);
                }
            }
        }

        private void OnPaneLaunchBegan(object sender, PaneLaunchBeganEventArgs e)
        {
            if (e == null) return;
            _paneLaunches?.OnLaunchBegan(e.DocId, e.TerminalName, e.ProjectId, e.WorkingDirectory, e.Kind, e.ResumeSessionId, e.LaunchGeneration);

            // "Check on terminal start" (task 92eeeb47); debounced and in the background.
            _gitHubWatch?.NotifyTerminalStarted(e.ProjectId);

            // A reused pane must not keep the previous agent's colour (51a8a17b, pipeline Run 1).
            RefreshPaneAttention();
        }

        /// <summary>
        /// The event is POSTED, so by delivery the pane may hold another session or another launch
        /// (pipeline Run 1): it is dropped unless the pane still holds this session, and the tracker
        /// drops it unless its launch generation is the pane's current launch's.
        /// </summary>
        private void OnPaneClaudeSessionAdopted(object sender, ClaudeSessionAdoptedEventArgs e)
        {
            if (e == null) return;
            if (sender is TerminalDocument doc
                && !string.Equals(doc.CurrentClaudeSessionId, e.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                _debugLogService?.Info("LaunchSession", $"Late session adoption dropped for DocId={e.DocId}: '{e.SessionId}' is no longer the pane's session.");
                return;
            }

            _paneLaunches?.OnSessionAdopted(e.DocId, e.SessionId, e.PreviousSessionId, e.LaunchGeneration);

            // The pane now holds a session id, which is how attention entries find it (51a8a17b).
            RefreshPaneAttention();
        }

        /// <summary>
        /// The MCP gateway profile a launch of <paramref name="project"/> uses: the project's when the
        /// gateway is installed, else null. Callers keep their own conditions around it (a config sync,
        /// a distinct project root); this is only the resolution they shared (pipeline Run 1).
        /// </summary>
        private string ResolveGatewayProfile(Models.Project project)
        {
            if (project == null || _gatewayService == null || !_gatewayService.IsGatewayInstalled())
                return null;
            return Services.GatewayIntegrationService.GetGatewayProfileName(project.Name);
        }

        /// <summary>
        /// The transcript's last write time (UTC), or null when it is missing or cannot be read (logged).
        /// The re-stat the PM resume and the helper resume make just before launching.
        /// </summary>
        private DateTime? TryGetTranscriptWriteUtc(string transcriptPath)
        {
            try
            {
                return File.Exists(transcriptPath) ? File.GetLastWriteTimeUtc(transcriptPath) : (DateTime?)null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _debugLogService?.Warning("LaunchSession", $"Cannot re-stat transcript '{transcriptPath}': {ex.Message}");
                return null;
            }
        }

        private void OnTerminalExited(object sender, EventArgs e)
        {
            // The pane stays open here. Whether its tab then closes is OnPaneSessionExited's decision
            // (ticket ec017bcb); this also runs for Home, "Launch as..." and a refused launch.

            // Remove from MCP terminal map and unregister terminal
            if (sender is TerminalDocument doc)
            {
                // The pane stays open but its process is gone: the launch counts as closed (task
                // 7d20e94c, Owner decision). Writes nothing once MT is shutting down.
                _paneLaunches?.OnProcessExited(doc.DocId);

                // Nothing runs in the pane now, so it shows no attention (51a8a17b).
                RefreshPaneAttention();

                // Unregister terminal from broker (sets profile offline)
                if (_mcpServer?.Broker != null && !string.IsNullOrEmpty(doc.DocId))
                {
                    _mcpServer.Broker.UnregisterTerminal(doc.DocId);
                }

                lock (_terminalDocMapLock)
                {
                    var keysToRemove = _terminalDocMap.Where(kvp => kvp.Value == doc).Select(kvp => kvp.Key).ToList();
                    foreach (var key in keysToRemove)
                        _terminalDocMap.Remove(key);
                }
            }
        }

        /// <summary>
        /// The pane's session ended by itself. Posted, so the pane finishes its own exit handling before
        /// it is closed (ticket ec017bcb).
        /// </summary>
        private void OnPaneSessionExited(object sender, EventArgs e)
        {
            if (sender is TerminalDocument doc)
                PostUi(() => CloseTabAfterExit(doc));
        }

        /// <summary>
        /// Closes the tab of a pane whose session exited, when Settings > General says so
        /// (<see cref="SessionExitTab.ShouldClose"/>). The close is the tab ✕'s own, so a PM with open helpers
        /// is still asked about them, and Cancel leaves the pane on Home.
        /// </summary>
        private void CloseTabAfterExit(TerminalDocument doc)
        {
            try
            {
                if (doc.IsDisposed || IsDisposed)
                    return;

                // This pane's open helpers do not count as panes that stay: the close below may take them too.
                var helpers = _paneLaunches?.GetOpenHelperDocIds(doc.DocId);
                int othersStaying = _dockPanel.Contents.OfType<TerminalDocument>()
                    .Count(d => d != doc && !d.IsDisposed && helpers?.Contains(d.DocId, StringComparer.Ordinal) != true);
                if (!SessionExitTab.ShouldClose(
                        _settings?.GetCloseTabOnExit() == true,
                        _paneLaunches?.IsShuttingDown == true,
                        doc.IsTerminalStarted,
                        othersStaying))
                {
                    return;
                }

                bool hadFocus = doc.ContainsFocus || ReferenceEquals(ActiveTerminalPane(), doc);
                _debugLogService?.Info("MainForm", $"Session exited: closing tab docId={doc.DocId} name='{doc.CustomTitle}' (ticket ec017bcb)");
                doc.Close();

                // Keep the keyboard in a terminal, so exit needs no mouse. Skipped while another app is active.
                if (hadFocus && doc.DockPanel == null && Form.ActiveForm != null)
                    ActiveTerminalPane()?.FocusTerminal();
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Closing the tab after its session exited failed (docId={doc.DocId}): {ex.Message}");
            }
        }

        /// <summary>
        /// Document tabs show icons (task 51a8a17b), and only a terminal's means something: its
        /// attention dot. Every other content is given the blank icon here, deliberately replacing
        /// the <c>SystemIcons.Application</c> each panel sets for itself, so a panel opened as a
        /// document does not grow a stray application icon on its tab.
        /// </summary>
        private void OnDockContentAdded(object sender, DockContentEventArgs e)
        {
            if (e?.Content is Form f && !(e.Content is TerminalDocument))
                f.Icon = Services.PaneAttention.TabIcon(Services.PaneAttentionLevel.None, true);
        }

        /// <summary>
        /// Robust teardown when a terminal tab is CLOSED (removed from the dock). The tab-✕ is
        /// supposed to Dispose the <see cref="TerminalDocument"/> — which kills the whole process
        /// tree via the ConPTY Job Object AND unregisters the agent — but with WebView2-hosted docs
        /// DockPanelSuite's close routing can skip Dispose, leaving the claude process alive and the
        /// agent still registered (task a9435da9; the "James stayed on the roster after I closed his
        /// tab" repro). ContentRemoved is the docking library's authoritative "content left the panel"
        /// signal (it does NOT fire when a doc is merely floated or re-docked within the panel), so we
        /// force the teardown here. Every step is idempotent with the normal Dispose/OnTerminalExited
        /// paths, so this is safe even when the ordinary close DID run.
        /// </summary>
        private void OnDockContentRemoved(object sender, DockContentEventArgs e)
        {
            if (!(e.Content is TerminalDocument doc))
                return;

            if (ReferenceEquals(_activeTerminalShown, doc))
                _activeTerminalShown = null;

            _debugLogService?.Info("MainForm",
                $"Terminal tab removed from dock: docId={doc.DocId} name='{doc.CustomTitle}' alreadyDisposed={doc.IsDisposed} — forcing teardown (task a9435da9)");

            // Release the agent: idempotent (sets IsConnected=false + profile offline).
            if (_mcpServer?.Broker != null && !string.IsNullOrEmpty(doc.DocId))
            {
                _mcpServer.Broker.UnregisterTerminal(doc.DocId);
            }

            // A closed helper can never be matched by close_helper again, whoever closed it; and a closed
            // SPAWNER keeps no power over the helpers it spawned (task 7f389704, pipeline Run 1).
            _mcpServer?.SpawnService?.Panes.Forget(doc.DocId);
            _mcpServer?.SpawnService?.Panes.ForgetSpawner(doc.DocId);
            _mcpServer?.SpawnService?.HelperWorktrees.Forget(doc.DocId);
            _mcpServer?.SpawnService?.BlockUsage.Forget(doc.DocId);

            // The Owner closed the pane (task 7d20e94c). A close_helper close already ended the launch
            // first, and nothing is written once MT is shutting down.
            _paneLaunches?.OnPaneClosed(doc.DocId);

            // Drop it from the terminal -> doc map.
            lock (_terminalDocMapLock)
            {
                var keysToRemove = _terminalDocMap.Where(kvp => kvp.Value == doc).Select(kvp => kvp.Key).ToList();
                foreach (var key in keysToRemove)
                    _terminalDocMap.Remove(key);
            }

            // Guarantee the process tree dies. Deferred via BeginInvoke to avoid reentrancy inside
            // the ContentRemoved event, and re-checked at run time: only dispose if the form is still
            // alive, the doc is genuinely still removed (DockPanel == null — guards the theoretical
            // remove-then-readd), and it hasn't already been disposed. Dispose() runs _terminal.Stop()
            // -> TerminateJobObject kills shell + claude + MCP children.
            if (!doc.IsDisposed && IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!doc.IsDisposed && doc.DockPanel == null)
                            doc.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Error("MainForm", $"Deferred terminal dispose failed (docId={doc.DocId}): {ex.Message}");
                    }
                }));
            }
        }

        /// <summary>
        /// Handles the "Launch as..." context menu request from a terminal.
        /// Restarts the pane's Claude under the specified identity, as a NEW session (no --resume).
        /// </summary>
        private void OnLaunchAsIdentityRequested(object sender, LaunchAsIdentityEventArgs e)
        {
            if (string.IsNullOrEmpty(e?.IdentityName))
                return;

            // Get the terminal document that was right-clicked
            if (!(sender is TerminalDocument doc))
                return;

            string workingDirectory = doc.GetWorkingDirectory();
            string identityName = e.IdentityName;

            // Claude profile (ticket c8ee0eec), decided BEFORE the running session is touched, so a
            // refusal leaves it exactly as it was. "Launch as..." names no project: the profile is that of
            // the project owning the folder Claude will sit in (the identity's active-task worktree when
            // it has one, as ResolveSpawnDir decides below; else the pane's folder). A folder no project
            // owns keeps the profile the pane is already running under.
            string launchAsLabel = $"'{identityName}' (Launch as)";
            string predictedDir = ResolveSpawnDir(identityName, workingDirectory, out string predictedWorktree);
            string predictedFolder = string.IsNullOrEmpty(predictedWorktree) ? predictedDir : predictedWorktree;
            string paneProfileName = doc.LaunchClaudeProfileName;

            // Item 8: when that folder belongs to no project and there is more than one profile, ask
            // which one, with the pane's current profile preselected. A folder a project owns is never
            // asked about. Asked before the running session is touched, so Cancel changes nothing.
            // Item 34: a pane whose current profile is no longer configured shows that name as a
            // selected entry that cannot be launched, so Enter does not move the pane to Default.
            string pickedProfileName = null;
            var pickerProfiles = ClaudeProfileResolver.GetAllProfiles();
            if (pickerProfiles.Count > 1 && DescribeClaudeProfileChoice(predictedFolder).CanChoose)
            {
                using var profilePicker = new Dialogs.IdentityPickerProfileDialog(
                    identityName, predictedFolder, pickerProfiles,
                    paneProfileName, _currentTheme, DescribeClaudeProfileHint);
                if (profilePicker.ShowDialog(DialogOwner()) != DialogResult.OK)
                    return;

                // The session may have exited and its tab closed while the picker was up (ticket ec017bcb).
                if (doc.IsDisposed)
                    return;

                pickedProfileName = profilePicker.SelectedClaudeProfileName;

                // From here the pick replaces the pane's profile as the one a folder with no owner
                // gets (null = Default), including in the second decision below.
                paneProfileName = Models.ClaudeProfile.NormalizeName(pickedProfileName);
            }

            if (!TryGetLaunchClaudeProfile(null, predictedFolder, launchAsLabel, out var claudeProfile, inheritedProfileName: paneProfileName, requestedProfileName: pickedProfileName))
                return;

            // Unregister the old terminal from MCP
            _mcpServer?.Broker?.UnregisterTerminal(doc.DocId);

            // This replaces the running launch, so retire its nonce BEFORE the new identity is
            // pre-registered with it (task 19a26090): the process being stopped below must not
            // keep proof that could overwrite the new identity.
            doc.RotateLaunchNonce();

            // Register with the new identity name
            // With the doc's launch nonce, as every other pane registration passes (ticket 9a731cda
            // run 1). doc.StartTerminal below injects that same nonce into the child env; without it
            // on the row, the MCP self-registration's owner pid makes the row pid-held and the deployed
            // plugin's credential post (no ownerPid) is refused, losing native delivery.
            string terminalName = PreRegisterTerminalWithName(doc.DocId, identityName, launchNonce: doc.LaunchNonce);

            // AC7 launch-root strategy (task c6ed236c): same logic as AddNewTerminal —
            // when this identity owns an active task with a materialized worktree, spawn
            // at the project repo root and let the in-shell cd narrow to the worktree.
            // Without this, "Launch as..." preserves the prior terminal's cwd and the
            // env var stays empty — bypassing the wiring fix from AddNewTerminal.
            workingDirectory = ResolveSpawnDir(terminalName, workingDirectory, out string taskWorktreePath);

            // The broker may have registered another name than the one asked for (a held name), and that
            // name has its own active task or none, so the folder can differ from the predicted one. The
            // profile follows the real folder. The old session is already unregistered by now, so a
            // refusal here stops it and returns the pane to its start screen rather than leave it
            // running under a name the broker no longer knows.
            //
            // Item 34: a profile the human picked above is passed here as the REQUESTED profile again.
            // It was picked for the predicted folder; if the real folder belongs to a project that
            // uses another profile, the policy refuses ("was chosen for it, but its folder belongs to
            // project ...") instead of the project's profile silently replacing the pick. When
            // nothing was picked (no prompt was shown) there is nothing to contradict, and the real
            // folder's owner decides.
            string launchFolder = string.IsNullOrEmpty(taskWorktreePath) ? workingDirectory : taskWorktreePath;
            if (!SameLaunchFolder(launchFolder, predictedFolder)
                && !TryGetLaunchClaudeProfile(null, launchFolder, launchAsLabel, out claudeProfile, inheritedProfileName: paneProfileName, requestedProfileName: pickedProfileName))
            {
                ReleaseGhostRegistration(doc.DocId, "MainForm.OnLaunchAsIdentityRequested");

                // ReturnToStartScreen, not Terminal.Stop() + ShowStartScreen() (pipeline Run 1, task
                // 7d20e94c): the same visible result, but it also ends the pane's Claude session hold
                // and raises TerminalExited, so OnTerminalExited ends the stopped launch's row
                // (process_exit) instead of leaving it open until the pane's next launch or MT's exit.
                doc.ReturnToStartScreen();
                return;
            }

            // Built by LaunchCommandBuilder like every other launch (task cb4883b6). The hand-rolled
            // command this replaced passed --plugin-dir only: no --mcp-config (so no core MCP servers,
            // even on a working machine), no channel flag (task 5999a182), no forced statusline.
            // No --resume: this starts a fresh session under the new name. Resuming a past session is the
            // project launch prompt's job (task ec2ed636, TryChooseLaunchSession), which knows the session's
            // own cwd; this path keeps the pane's cwd and could not find a session recorded elsewhere.
            // A project pane when the folder belongs to a project, else the global project model.
            var launchAsModel = DecideLaunchClaudeModel(ClaudeModelRole.ProjectPane, null, workingDirectory, null, launchAsLabel);
            string autoRunCommand = LaunchCommandBuilder.BuildClaudeCommand(null, workingDirectory, model: launchAsModel.Model).AutoRunCommand;
            // The registered name (a held name comes back suffixed), not the one asked for (pipeline Run 1).
            autoRunCommand = WithLaunchExtraArgs(autoRunCommand, null, workingDirectory, terminalName, launchAsLabel, attended: true);

            // Quiet start (GitHub #34, pipeline run 1): "Launch as..." is not a project launch, so it passes
            // no projectId (that would also set MULTITERMINAL_PROJECT_PM and the "(PM)" badge, which this
            // route deliberately does not get). The project is passed for the quiet-start lookup only:
            // the one registered for the launch folder, else the pane's last launch project.
            string quietStartProjectId = _projectService?.DiscoverProject(workingDirectory)?.Id ?? doc.LaunchProjectId;

            // Stop current terminal and restart with new identity
            doc.Terminal.Stop();
            doc.CustomTitle = terminalName;
            doc.StartTerminal(workingDirectory, terminalName, autoRunCommand, taskWorktreePath: taskWorktreePath,
                quietStartProjectId: quietStartProjectId, claudeProfile: claudeProfile, launchKind: Services.PaneLaunchKind.Claude,
                subagentModel: launchAsModel.SubagentModel);

            // Auto-initialization is handled by OnClaudeCodeDetected when Claude Code's output is detected.
            // This ensures injection happens AFTER Claude Code is ready, not just after WebView2 loads.
            // TerminalControl.DoStart() resets its ClaudeStartupDetector so the event fires for restarted terminals.
            _debugLogService?.Trace("MainForm.OnLaunchAsIdentityRequested", $"Terminal restarted for {terminalName}, waiting for Claude Code detection to auto-inject");
        }

        private bool _sessionSaveCompleted;
        private bool _exitConfirmDialogOpen;

        // Task 7d20e94c: the pane launch record. Null when the MCP server did not start (no database);
        // every use is null-conditional. _paneLaunches holds the docId -> current launch map and the
        // shutdown guard; see PaneLaunchTracker for its threading.
        private PaneLaunchRecorder _paneLaunchRecorder;
        private PaneLaunchTracker _paneLaunches;

        private async void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // Confirm a genuine user-initiated close (title-bar X, Alt+F4, or the window's
            // system-menu Close \u2014 all reported as CloseReason.UserClosing) so an accidental
            // click doesn't quit the app. UserClosing also keeps OS shutdown / Task Manager
            // (which we can't reliably block) from getting a confirmation dialog.
            //
            // Two guards:
            //  - _sessionSaveCompleted: the session-save path below cancels and re-triggers
            //    Close() internally; that second pass must not prompt again.
            //  - _exitConfirmDialogOpen: the modal MessageBox runs a nested message pump, so
            //    a second close gesture (double-click the X, taskbar Close, Alt+F4) can
            //    re-enter this handler while the dialog is still up. Swallow that re-entrant
            //    close so we don't stack a second dialog or race the teardown.
            if (e.CloseReason == CloseReason.UserClosing && !_sessionSaveCompleted)
            {
                if (_exitConfirmDialogOpen)
                {
                    // A confirmation is already showing \u2014 ignore this duplicate close request.
                    e.Cancel = true;
                    return;
                }

                // GitHub #19: the question can be turned off ("Don't ask again" below, or Settings >
                // General). Skipping it only skips the dialog; everything after this block still runs.
                var settings = _settings ?? SettingsService.Default;
                if (settings.GetConfirmExit())
                {
                    // TaskDialog, not MessageBox: its verification checkbox is the "Don't ask again".
                    var yesButton = TaskDialogButton.Yes;
                    var noButton = TaskDialogButton.No;
                    var page = new TaskDialogPage
                    {
                        Caption = "Exit MultiTerminal",
                        Heading = "Are you sure you want to exit MultiTerminal?",
                        Text = "You can turn this question back on in Settings > General.",
                        Icon = TaskDialogIcon.Information,
                        DefaultButton = noButton, // default to No \u2014 accidental Enter won't exit
                        Verification = new TaskDialogVerificationCheckBox("Don't ask again"),
                    };
                    page.Buttons.Add(yesButton);
                    page.Buttons.Add(noButton);

                    TaskDialogButton confirm;
                    _exitConfirmDialogOpen = true;
                    try
                    {
                        confirm = TaskDialog.ShowDialog(DialogOwner(), page);
                    }
                    finally
                    {
                        _exitConfirmDialogOpen = false;
                    }

                    if (confirm != yesButton)
                    {
                        e.Cancel = true;
                        return;
                    }

                    // Saved only on Yes: ticking it and then answering No changes nothing.
                    if (page.Verification.Checked) settings.SetConfirmExit(false);
                }
            }

            // Task 7d20e94c shutdown guard: from here MT is really exiting (a declined confirmation
            // returned above), and the panes are stopped further down. Every open launch of this run is
            // marked mt_exit NOW and the close handlers stop writing, because MT stopping a pane is not
            // the Owner closing it; without this every clean exit would mark every helper closed.
            // Idempotent, so the session-save pass's re-triggered Close() does nothing twice.
            _paneLaunches?.BeginShutdown();

            // Background crash-recovery indexing stops at the next chunk (review of PR #105), so the session-memory
            // flush below and the database's Dispose do not wait for a whole transcript.
            _crashRecoveryStop = true;

            // Stop the UI timers whose ticks start async work (GitHub #38). Disposed only in Dispose,
            // they kept starting awaits while MT closed, and an await that finishes after the message
            // loop has ended posts to a dead UI context: the BeginInvoke crash, on the way out.
            try { _messageQueueTimer?.Stop(); _sessionSyncTimer?.Stop(); }
            catch (Exception) { /* best-effort: shutdown continues */ }

            // Stop the worktree janitor before any other shutdown work \u2014 its
            // timer thread should not fire mid-shutdown.
            try { _worktreeJanitorTimer?.Dispose(); _worktreeJanitorTimer = null; }
            catch (Exception ex) { _debugLogService?.Info("MainForm", $"Janitor timer dispose: {ex.Message}"); }

            try { _idleRemoteModeTimer?.Dispose(); _idleRemoteModeTimer = null; }
            catch (Exception ex) { _debugLogService?.Info("MainForm", $"Idle remote-mode timer dispose: {ex.Message}"); }

            // Close any live Code Review popups so their bounds/zoom get flushed
            // to SettingsService. The CloseAll call is idempotent \u2014 safe even if
            // a popup has already been closed manually.
            try { Dialogs.CodeReviewPopupManager.CloseAll(); }
            catch (Exception ex) { _debugLogService?.Info("MainForm", $"Code Review popup CloseAll: {ex.Message}"); }

            // Save session context for all active terminals before closing
            if (!_sessionSaveCompleted)
            {
                _sessionSaveCompleted = true; // Set before await to prevent re-entrancy on double-click
                e.Cancel = true;
                Text += " \u2014 Saving session state...";

                try
                {
                    // Mechanical save — fast, guaranteed (<1 sec per terminal)
                    var terminals = _gridManager.GetAllTerminalDocuments()
                        .Where(d => d.Terminal?.ConPty != null && d.Terminal.IsRunning)
                        .ToList();

                    // Ticket c8ee0eec item 33: both saves below are PANE-scoped. Each pane's name, folder
                    // and Claude profile are read here, on the UI thread, once.
                    var panes = terminals
                        .Select(d => new Services.ClaudePaneSnapshot(d.CustomTitle, d.GetWorkingDirectory(), d.LaunchClaudeProfile))
                        .ToList();

                    // There is ONE context file, for one project folder (SessionContextWriter.ContextProjectDir),
                    // written once. It is written for a pane that sits in that folder when there is one,
                    // and then under THAT pane's profile; if that profile has no usable folder here,
                    // nothing is written (never Default, never the folder's profile). When no pane is in
                    // that folder, the first named pane supplies the agent name and the folder decides
                    // the profile, but ONLY if that is also the profile the pane itself runs under:
                    // one pane's task context is never written into another profile's folder.
                    var contextPane = Services.SessionContextWriter.ChooseContextPane(
                        Services.SessionContextWriter.ContextProjectDir, panes, out bool contextPaneInProject);
                    if (contextPane != null && !contextPaneInProject)
                    {
                        var folderRoot = Services.ClaudeProfileDataRoots.ForFolder(Services.SessionContextWriter.ContextProjectDir);
                        var paneRoot = contextPane.Profile == null
                            ? null
                            : Services.ClaudeProfileDataRoots.ForPaneOrFolder(contextPane.Profile, contextPane.Folder);
                        if (Services.SessionContextWriter.SameContextRoot(folderRoot, paneRoot))
                            await Services.SessionContextWriter.WriteContextAsync(contextPane.AgentName, _ => folderRoot);
                        else
                            _debugLogService?.Warning("ClaudeProfile", $"Session context not written for '{contextPane.AgentName}': its terminal does not run under the Claude profile of the context project folder, or one of the two has no usable folder on this machine.");
                    }
                    else if (contextPane != null)
                    {
                        var contextRoot = contextPane.Profile == null
                            ? null
                            : Services.ClaudeProfileDataRoots.ForPaneOrFolder(contextPane.Profile, contextPane.Folder);
                        if (contextRoot == null)
                            _debugLogService?.Warning("ClaudeProfile", $"Session context not written for '{contextPane.AgentName}': the Claude profile its terminal runs under is not known or has no usable folder on this machine.");
                        else
                            await Services.SessionContextWriter.WriteContextAsync(contextPane.AgentName, _ => contextRoot);
                    }

                    // Flush session memory — index any completed sessions that haven't been embedded yet.
                    // Each pane's sessions are read under the profile that pane runs under, once per
                    // distinct (profile folder, working folder): two panes in one folder under two
                    // profiles are two flushes.
                    var sessionMemDb = _mcpServer?.Broker?.SessionMemoryDb;
                    if (sessionMemDb != null)
                    {
                        await System.Threading.Tasks.Task.Run(() =>
                        {
                            var flushes = Services.ClaudeProfileDataRoots.PlanPaneFlush(
                                panes,
                                pane => Services.ClaudeProfileDataRoots.ForProfileName(pane.ProfileName),
                                m => _debugLogService?.Warning("ClaudeProfile", m));
                            foreach (var flush in flushes)
                            {
                                try
                                {
                                    sessionMemDb.IndexProjectSessionsUnder(flush.Root, flush.Folder, flush.AgentName);
                                }
                                catch (Exception ex)
                                {
                                    _debugLogService?.Error("MainForm", $"Session memory flush failed for {flush.Folder}: {ex.Message}");
                                }
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"Session save failed: {ex.Message}");
                }

                Close(); // Re-trigger close, this time _sessionSaveCompleted is true so it proceeds
                return;
            }

            // Freeze all terminal splitter layouts FIRST to prevent bogus ratio saves
            // during the shutdown resize/layout cascade
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
                doc.FreezeLayout();

            // Batch all settings changes to avoid multiple disk writes
            _settings.BeginBatch();

            // Save window bounds (use RestoreBounds if maximized to get normal size)
            if (WindowState == FormWindowState.Normal)
                _settings.SetWindowBounds(new Rectangle(Left, Top, Width, Height));
            else
                _settings.SetWindowBounds(RestoreBounds);

            _settings.SetWindowState(WindowState);

            // Save dock panel layout (used by LoadFromXml on restore)
            try
            {
                _dockPanel.SaveAsXml(_settings.GetLayoutFilePath());
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MultiTerminal", $"Failed to save layout: {ex.Message}");
            }

            // Save all panel visibility and dock positions
            SavePanelState("ChatPanel", _chatPanel);
            SavePanelState("TasksPanel", _tasksPanel);
            SavePanelState("ActivityPanel", _activityPanel);
            SavePanelState("ProfilePanel", _profilePanel);
            SavePanelState("InboxPanel", _inboxPanel);
            SavePanelState("AttentionPanel", _attentionPanel);
            SavePanelState("OfficePanel", _officePanel);
            SavePanelState("DebugPanel", _debugPanel);
            SavePanelState("FilePreviewPanel", _filePreviewPanel);

            // Oracle is an OracleService-owned singleton (not a _xxxPanel field), but she's a
            // DockContent now — persist her dock side here too so EnsureVisible() can restore it
            // on the no-XML restore path (zero saved terminals), where LoadFromXml never runs.
            SavePanelState("OraclePanel", _oracleService?.DockContent as DockContent);

            // Save session before closing
            SaveSession();

            // Write all batched settings to disk
            _settings.EndBatch();

            // Set all profiles offline before stopping
            if (_mcpServer?.Broker?.TaskDb != null)
            {
                try
                {
                    _mcpServer.Broker.TaskDb.SetAllProfilesOffline();
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MultiTerminal", $"Failed to set profiles offline: {ex.Message}");
                }
            }

            // --- Fast shutdown: fire-and-forget blocking waits, kill without waiting ---
            // The Environment.Exit failsafe at the end ensures we never hang.

            // Everything is saved; from here a control that throws while it is torn down is only recorded.
            Services.Startup.UiThreadExceptionHandler.BeginShutdown();

            // Start the failsafe timer FIRST — everything below is best-effort cleanup.
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                Environment.Exit(0);
            });

            // Stop Oracle advisory agent and digest timer
            try
            {
                _oracleDigestTimer?.Stop();
                _oracleDigestTimer?.Dispose();
                _oracleService?.Shutdown();
                _oracleService?.Dispose();
            }
            catch { }

            // Kill all agent processes (Kill is fast, no WaitForExit needed)
            lock (_agentProcessMap)
            {
                foreach (var kvp in _agentProcessMap)
                {
                    try { kvp.Value.Dispose(); } catch { }
                }
                _agentProcessMap.Clear();
            }

            // Kill companion processes — fire-and-forget, no WaitForExit
            _ = Task.Run(() =>
            {
                try { _companionManager?.StopAll(); } catch { }
            });

            // Stop MCP server — fire-and-forget, no blocking .Wait()
            if (_mcpServer != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await _mcpServer.StopAsync(); } catch { }
                });
            }

            // Stop the MultiRemote gateway — fire-and-forget, same pattern as the REST host
            if (_remoteGateway != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await _remoteGateway.StopAsync(); } catch { }
                });
            }

            // Close all terminals (sends kill signal, doesn't wait for process exit)
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                try { doc.Terminal?.Stop(); } catch { }
            }

            // Explicitly dispose all WebView2 panels to prevent zombie processes.
            // WebView2 can hang during implicit dispose if it has pending navigation or JS,
            // which blocks the entire process from exiting and requires a reboot.
            DisposePanel(_chatPanel);
            DisposePanel(_tasksPanel);
            DisposePanel(_activityPanel);
            DisposePanel(_profilePanel);
            DisposePanel(_inboxPanel);
            DisposePanel(_attentionPanel);
            DisposePanel(_officePanel);
            DisposePanel(_debugPanel);
            DisposePanel(_filePreviewPanel);

            // Dispose embedded agent panels
            lock (_embeddedAgentMap)
            {
                foreach (var kvp in _embeddedAgentMap)
                {
                    try { kvp.Value.Control?.Dispose(); } catch { }
                }
            }

            // Dispose all terminal documents (each has a WebView2 renderer)
            foreach (var doc in _gridManager.GetAllTerminalDocuments())
            {
                try { doc.Dispose(); } catch { }
            }

            // GH #74: floating windows have no owner, so they no longer close with this window. Every
            // terminal, floated ones included, was stopped and disposed just above (a window left with
            // no panes disposes itself); what can remain is a floating window of panels (Oracle, Tasks).
            // Close those now rather than leave them on screen. CloseFloatingWindow declines while
            // shutting down, so the library closes or hides their panes; the layout was saved earlier.
            foreach (var floatWindow in _dockPanel.FloatWindows.ToList())
            {
                try { floatWindow.Close(); }
                catch (Exception ex) { _debugLogService?.Error("MainForm", $"Closing a floating window at exit: {ex.Message}"); }
            }
        }

        private void DisposePanel(DockContent panel)
        {
            if (panel == null || panel.IsDisposed) return;
            try { panel.Dispose(); }
            catch (Exception ex)
            {
                _debugLogService?.Error("MultiTerminal", $"Failed to dispose panel: {ex.Message}");
            }
        }

        private void SaveSession()
        {
            var terminals = _gridManager.GetAllTerminalDocuments();
            if (terminals.Count == 0)
                return;

            // A helper spawned while the Attention rail was closed has not had its link stamped yet.
            StampHelperLinks();

            // Save terminal states
            var sessionData = terminals.Select(t => new TerminalSessionInfo
            {
                WorkingDirectory = t.GetWorkingDirectory() ?? _settings?.GetLastDirectory(),
                FontSize = t.GetFontSize(),
                CustomTitle = t.CustomTitle,

                // The pane's team link, so the Attention rail's By team grouping survives a restart
                // (task d71bb221).
                PaneKey = t.PaneKey,
                HelperName = t.HelperLinkName,
                SpawnerPaneKey = t.HelperLinkSpawnerPaneKey,
                SpawnerName = t.HelperLinkSpawnerName,
            }).ToList();

            _settings.SetSessionTerminals(sessionData);

            // Save layout preset based on terminal count
            var preset = GridLayoutManager.GetRecommendedPreset(terminals.Count);
            _settings.SetSessionLayout(preset.ToString());
        }

        private void SavePanelState(string panelKey, DockContent panel)
        {
            if (panel == null || panel.IsDisposed)
            {
                _settings.Set($"Panel_{panelKey}_Visible", "false");
                return;
            }
            _settings.Set($"Panel_{panelKey}_Visible", panel.Visible ? "true" : "false");
            // Use VisibleState instead of DockState — it preserves the last docked position
            // even when the panel is hidden (DockState returns Hidden/Unknown when not visible)
            _settings.Set($"Panel_{panelKey}_DockState", panel.VisibleState.ToString());
        }

        private DockState GetSavedDockState(string panelKey, DockState defaultDock)
        {
            var savedState = _settings.Get($"Panel_{panelKey}_DockState");
            if (!string.IsNullOrEmpty(savedState) && Enum.TryParse<DockState>(savedState, out var parsed))
            {
                if (parsed == DockState.DockLeft || parsed == DockState.DockRight ||
                    parsed == DockState.DockTop || parsed == DockState.DockBottom ||
                    parsed == DockState.Document)
                {
                    return parsed;
                }
            }
            return defaultDock;
        }

        /// <summary>
        /// Resolves where a hidden-but-alive panel should reappear when it is toggled back on.
        /// </summary>
        /// <param name="panel">The panel being reopened. May be null.</param>
        /// <param name="panelKey">Settings key for the panel.</param>
        /// <param name="defaultDock">Where to put it when nothing better is known.</param>
        /// <returns>The dock state to reopen at.</returns>
        /// <remarks>
        /// <see cref="GetSavedDockState"/> reads settings, and settings are only written by
        /// <see cref="SavePanelState"/> at shutdown. Mid-session that value is therefore stale — for
        /// a panel that had never been shown when the app last closed it is literally
        /// <c>Unknown</c>, which the whitelist rejects — so every reopen lands on the hardcoded
        /// default instead of where the user last dragged the panel. <c>VisibleState</c> is the
        /// value that actually tracks the drag AND survives hiding, which is precisely what
        /// <see cref="SavePanelState"/> uses it for; consult it first and keep settings as the
        /// cross-restart fallback.
        /// </remarks>
        private DockState GetReopenDockState(DockContent panel, string panelKey, DockState defaultDock)
        {
            DockState live = panel?.VisibleState ?? DockState.Unknown;
            if (live == DockState.DockLeft || live == DockState.DockRight ||
                live == DockState.DockTop || live == DockState.DockBottom ||
                live == DockState.Document)
            {
                return live;
            }

            return GetSavedDockState(panelKey, defaultDock);
        }

        /// <summary>
        /// Every dashboard-header panel icon, paired with a way to reach the panel it stands for
        /// (task f2e32f6c).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The key is BOTH the <c>TogglePanelRequested</c> key and the <c>btn-{key}</c> element id in
        /// <c>dashboard.html</c> — they are already the same string for all ten, and
        /// <see cref="DashboardHeaderControl.UpdatePanelState"/> looks the button up by it.
        /// </para>
        /// <para>
        /// The accessor is a delegate, not a captured reference, because every <c>Toggle*Panel</c>
        /// method RECREATES its panel when the user has closed it (<c>if (_x == null || _x.IsDisposed)
        /// { _x = new ... }</c>). A reference captured once would point at a disposed instance for the
        /// rest of the session and report it as permanently hidden.
        /// </para>
        /// <para>
        /// This table exists so that adding a panel is ONE row rather than a new call site. The two
        /// worst bugs in this area were both hand-written per-type lists that someone forgot to
        /// extend — the <c>HudTabContainer.ApplyTheme</c> chain, and the zoom chain where six of
        /// seven renderers went unwired for months with nothing failing.
        /// </para>
        /// </remarks>
        private static readonly (string Key, Func<MainForm, DockContent> Get)[] PanelIndicators =
        {
            ("tasks",     f => f._tasksPanel),
            ("chat",      f => f._chatPanel),
            ("activity",  f => f._activityPanel),
            ("office",    f => f._officePanel),
            ("profiles",  f => f._profilePanel),
            ("inbox",     f => f._inboxPanel),
            ("attention", f => f._attentionPanel),
            ("debug",     f => f._debugPanel),
            ("preview",   f => f._filePreviewPanel),
        };

        /// <summary>
        /// Panels whose <see cref="Control.VisibleChanged"/> this form has already subscribed to.
        /// Identity comparison, because a recreated panel is a different instance that needs its own
        /// hook and must not be mistaken for the old one.
        /// </summary>
        private readonly HashSet<DockContent> _panelIndicatorHooked =
            new HashSet<DockContent>(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Pushes the true open/closed state of every panel to the dashboard header, so its icons
        /// light up while their panel is open (task f2e32f6c).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Pushes ALL ten every time rather than just the one that changed. It costs ten queued JSON
        /// messages, and in exchange a missed trigger self-heals on the next sync instead of leaving
        /// one icon permanently wrong — which is the failure mode this whole ticket is about.
        /// </para>
        /// <para>
        /// It also hooks <c>VisibleChanged</c> as it goes. That is the only way to catch the user
        /// closing a panel with its own X button, which never reaches the toggle dispatch. Hooking
        /// here rather than at construction means recreated panels are picked up automatically, and
        /// means there is exactly one place that knows about the subscription.
        /// </para>
        /// <para>
        /// An icon lit over a closed panel is worse than an unlit icon over an open one: the first
        /// asserts something false, the second merely omits. That is why the X path is handled at all
        /// rather than being left to the next ticket.
        /// </para>
        /// </remarks>
        private void SyncPanelIndicators()
        {
            if (_dashboardHeader == null || _dashboardHeader.IsDisposed) return;

            foreach (var (key, get) in PanelIndicators)
            {
                DockContent panel = null;
                try
                {
                    panel = get(this);
                }
                catch
                {
                    // A field can be mid-teardown. An indicator is not worth an exception.
                }

                bool open = panel != null && !panel.IsDisposed && panel.Visible;
                _dashboardHeader.UpdatePanelState(key, open);

                if (panel != null && !panel.IsDisposed && _panelIndicatorHooked.Add(panel))
                {
                    panel.VisibleChanged += OnPanelVisibilityChanged;
                    panel.Disposed += (s, e) => _panelIndicatorHooked.Remove(panel);
                }
            }
        }

        private void OnPanelVisibilityChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            SyncPanelIndicators();
        }

        private void RestorePanelStates()
        {
            bool isDark = _currentTheme.IsDark;

            if (RestoreSinglePanel("ChatPanel", _chatPanel, DockState.DockRight))
                _chatPanel.ApplyTheme(isDark);
            if (RestoreSinglePanel("TasksPanel", _tasksPanel, DockState.DockBottom))
                _tasksPanel.ApplyTheme(isDark);
            if (RestoreSinglePanel("ActivityPanel", _activityPanel, DockState.DockRight))
                _activityPanel.ApplyTheme(isDark);
            if (RestoreSinglePanel("ProfilePanel", _profilePanel, DockState.DockRight))
                _profilePanel.SetTheme(isDark);
            if (RestoreSinglePanel("InboxPanel", _inboxPanel, DockState.DockRight))
                _inboxPanel.ApplyTheme(isDark);
            if (RestoreSinglePanel("AttentionPanel", _attentionPanel, DockState.DockRight))
                _attentionPanel.ApplyTheme(isDark);
            if (RestoreSinglePanel("OfficePanel", _officePanel, DockState.DockRight))
                _officePanel.ApplyTheme(isDark);
            RestoreSinglePanel("DebugPanel", _debugPanel, DockState.DockBottom);
            if (RestoreSinglePanel("FilePreviewPanel", _filePreviewPanel, DockState.DockBottom))
                _filePreviewPanel.ApplyTheme(isDark);

            // Panels restored at startup are OPEN, and without this their icons come up dark — the
            // state most users see first, straight after launch (task f2e32f6c).
            SyncPanelIndicators();
        }

        private void ApplyThemesToPanels()
        {
            bool isDark = _currentTheme.IsDark;
            ProjectSettings.ProjectSettingsForm.ApplyThemeToAll(isDark);
            if (_chatPanel != null && !_chatPanel.IsDisposed && _chatPanel.Visible)
                _chatPanel.ApplyTheme(isDark);
            if (_tasksPanel != null && !_tasksPanel.IsDisposed && _tasksPanel.Visible)
                _tasksPanel.ApplyTheme(isDark);
            if (_activityPanel != null && !_activityPanel.IsDisposed && _activityPanel.Visible)
                _activityPanel.ApplyTheme(isDark);
            if (_profilePanel != null && !_profilePanel.IsDisposed && _profilePanel.Visible)
                _profilePanel.SetTheme(isDark);
            if (_inboxPanel != null && !_inboxPanel.IsDisposed && _inboxPanel.Visible)
                _inboxPanel.ApplyTheme(isDark);
            if (_attentionPanel != null && !_attentionPanel.IsDisposed && _attentionPanel.Visible)
                _attentionPanel.ApplyTheme(isDark);
            if (_officePanel != null && !_officePanel.IsDisposed && _officePanel.Visible)
                _officePanel.ApplyTheme(isDark);
            if (_filePreviewPanel != null && !_filePreviewPanel.IsDisposed && _filePreviewPanel.Visible)
                _filePreviewPanel.ApplyTheme(isDark);
            _oracleService?.ApplyTheme(isDark);
        }

        private bool RestoreSinglePanel(string panelKey, DockContent panel, DockState defaultDock)
        {
            if (panel == null || panel.IsDisposed) return false;
            if (_settings.Get($"Panel_{panelKey}_Visible") != "true") return false;

            // Parse saved dock state, fall back to default
            var dockState = defaultDock;
            var savedState = _settings.Get($"Panel_{panelKey}_DockState");
            if (!string.IsNullOrEmpty(savedState) && Enum.TryParse<DockState>(savedState, out var parsed))
            {
                // Only use valid dockable states (not Hidden, Unknown, or Float)
                if (parsed == DockState.DockLeft || parsed == DockState.DockRight ||
                    parsed == DockState.DockTop || parsed == DockState.DockBottom ||
                    parsed == DockState.Document)
                {
                    dockState = parsed;
                }
            }

            try
            {
                panel.Show(_dockPanel, dockState);
                _debugLogService?.Trace("RestoreSession", $"Restored {panelKey} at {dockState}");
                return true;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("RestoreSession", $"Failed to restore {panelKey}: {ex.Message}");
                return false;
            }
        }

        private void RestoreSession()
        {
            _debugLogService?.Trace("RestoreSession", "Starting...");

            _restoredTerminalTitles.Clear();
            _pendingTerminalSessions = _settings.GetSessionTerminals();
            int terminalCount = _pendingTerminalSessions?.Count ?? 0;
            _debugLogService?.Trace("RestoreSession", $"Session terminals: {terminalCount}");

            bool restoredFromXml = false;
            string layoutPath = _settings.GetLayoutFilePath();

            // Try XML-based restore first — preserves full layout (positions, proportions, dock sides)
            if (terminalCount > 0 && System.IO.File.Exists(layoutPath))
            {
                try
                {
                    _terminalRestorePairing = new TerminalRestorePairing(_pendingTerminalSessions, ReadLayoutTerminalPaneKeys(layoutPath));
                    _dockPanel.LoadFromXml(layoutPath, GetContentFromPersistString);
                    restoredFromXml = true;
                    _debugLogService?.Trace("RestoreSession", "Restored layout from XML");

                    RestoreSessionsMissingFromLayout();

                    // Apply themes to restored panels (LoadFromXml restores positions but not runtime state)
                    ApplyThemesToPanels();

                    // Show start screens on restored terminals
                    foreach (var pane in _dockPanel.Contents.OfType<TerminalDocument>())
                    {
                        pane.ShowStartScreen();
                    }

                    // Focus the first terminal
                    var firstTerminal = _dockPanel.Contents.OfType<TerminalDocument>().FirstOrDefault();
                    if (firstTerminal != null)
                    {
                        firstTerminal.Activate();
                        _lastActiveTerminal = firstTerminal;
                    }
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("RestoreSession", $"XML restore failed, falling back to manual: {ex.Message}");
                    restoredFromXml = false;
                }
            }

            // Fallback: manual restore from session data
            if (!restoredFromXml)
            {
                if (terminalCount == 0)
                {
                    _debugLogService?.Trace("RestoreSession", "No session data, creating default terminal...");
                    AddNewTerminal();
                }
                else
                {
                    foreach (var session in _pendingTerminalSessions)
                    {
                        var doc = CreateTerminalForRestore(session);
                        doc.Show(_dockPanel, DockState.Document);
                        doc.ShowStartScreen();
                    }

                    // Apply grid layout to arrange terminals evenly
                    var terminals = _gridManager.GetDockedTerminalDocuments();
                    if (terminals.Count > 1)
                    {
                        var preset = GridLayoutManager.GetRecommendedPreset(terminals.Count);
                        _gridManager.ApplyPreset(preset);
                        _debugLogService?.Trace("RestoreSession", $"Applied preset {preset} for {terminals.Count} terminals");
                    }

                    // Focus the first terminal
                    var firstDoc = terminals.FirstOrDefault();
                    if (firstDoc != null)
                    {
                        firstDoc.Activate();
                        _lastActiveTerminal = firstDoc;
                    }
                }

                // Restore panel visibility and dock positions from saved state (manual mode only)
                RestorePanelStates();
            }

            // Resolve the current project now that terminals have their directories
            _debugLogService?.Trace("RestoreSession", "Calling RefreshCurrentProject...");
            RefreshCurrentProject();
            _debugLogService?.Trace("RestoreSession", "RefreshCurrentProject returned");

            // Ensure Oracle is visible on launch. If the saved layout already restored her
            // dock/float position (via the "Oracle" factory case above), this is a no-op;
            // otherwise (first run, zero-terminal relaunch, or a layout saved before Oracle was
            // dockable) show her at her settings-persisted dock side, falling back to Float.
            _oracleService?.EnsureVisible(GetSavedDockState("OraclePanel", DockState.Float));

            // Signal loading complete (splash will show main form when animation finishes)
            _debugLogService?.Trace("RestoreSession", "Invoking LoadingComplete event...");
            LoadingComplete?.Invoke(this, EventArgs.Empty);
            _debugLogService?.Trace("RestoreSession", "LoadingComplete event invoked");

            // Refresh dashboard with project info now that session is restored
            RefreshDashboardProjectInfo();

            // Index sessions for vector search (session sync is handled by
            // SessionLineageService in InitializeMcpServerAndChatPanel — the old
            // SessionSyncService.SyncProject relied on sessions-index.json which
            // Claude Code stopped writing after Feb 2026)
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sessionIndexingService.IndexAllSessionsAsync();
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("MainForm", $"Session indexing error: {ex.Message}");
                }
            });

            // Start message queue polling timer (every 2 seconds)
            _messageQueueTimer = new System.Windows.Forms.Timer();
            _messageQueueTimer.Interval = 2000; // 2 seconds
            _messageQueueTimer.Tick += OnMessageQueueTimerTick;
            _messageQueueTimer.Start();
            _debugLogService?.Info("MainForm", "Message queue timer started (2 second interval)");

            // Start session sync timer — imports completed JSONL sessions into session_lineage (every 30 seconds)
            _sessionSyncTimer = new System.Windows.Forms.Timer();
            _sessionSyncTimer.Interval = 30000; // 30 seconds
            _sessionSyncTimer.Tick += OnSessionSyncTimerTick;
            _sessionSyncTimer.Start();
            _debugLogService?.Info("MainForm", "Session sync timer started (30 second interval)");
        }

        /// <summary>
        /// Periodic session sync handler - imports new sessions to SessionLineageService (multiterminal.db).
        /// </summary>
        private void OnSessionSyncTimerTick(object sender, EventArgs e)
        {
            // Skip if already indexing
            if (_sessionIndexingService?.IsIndexing == true)
            {
                _debugLogService?.Warning("MainForm", "Session sync skipped - indexing already in progress");
                return;
            }

            var lineageService = _mcpServer?.Broker?.SessionLineageService;
            if (lineageService == null)
            {
                _debugLogService?.Warning("MainForm", "Session sync skipped - SessionLineageService not available");
                return;
            }

            _debugLogService?.Trace("MainForm", "Session sync timer triggered - starting background sync");

            var debugLog = _debugLogService;
            var projectDb = _sharedProjectDatabase;

            // Run sync in background — same logic as startup, syncs all registered projects
            _ = Task.Run(() =>
            {
                try
                {
                    var projects = projectDb?.GetAllProjects();
                    if (projects == null || projects.Count == 0)
                        return;

                    int totalImported = 0, totalSkipped = 0, totalFailed = 0;

                    foreach (var project in projects)
                    {
                        if (string.IsNullOrEmpty(project.Path))
                            continue;

                        string claudeFolder = Services.SessionLineageService.GetClaudeProjectFolder(project.Path);
                        if (claudeFolder == null)
                            continue;

                        var result = lineageService.SyncNewSessions(claudeFolder);
                        totalImported += result.Imported;
                        totalSkipped += result.Skipped;
                        totalFailed += result.Failed;
                    }

                    if (totalImported > 0)
                    {
                        debugLog?.Info("MainForm", $"Session sync (periodic): {totalImported} imported, {totalSkipped} skipped, {totalFailed} failed across {projects.Count} projects");
                        // Notify HUD Sessions tab to refresh
                        _mcpServer?.Broker?.FireSessionLineageUpdated(null);
                    }
                }
                catch (Exception ex)
                {
                    debugLog?.Error("MainForm", $"Session sync error: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Message queue polling handler - processes pending messages that failed immediate delivery.
        /// Also handles periodic cleanup of old delivered messages.
        /// </summary>
        private async void OnMessageQueueTimerTick(object sender, EventArgs e)
        {
            if (_mcpServer?.Broker == null) return;

            _debugLogService?.Trace("MainForm", $"OnMessageQueueTimerTick ENTRY (2s timer fired)");

            try
            {
                // Process pending messages (retry delivery)
                int delivered = await _mcpServer.Broker.ProcessPendingMessages();
                if (delivered > 0)
                {
                    _debugLogService?.Trace("MainForm", $"Message queue: {delivered} pending messages delivered");
                }

                // Periodic cleanup of old messages (once per hour)
                _messageQueueCleanupCounter++;
                if (_messageQueueCleanupCounter >= CleanupIntervalTicks)
                {
                    _messageQueueCleanupCounter = 0;
                    int cleaned = _mcpServer.Broker.CleanupOldMessages(24);
                    if (cleaned > 0)
                    {
                        _debugLogService?.Trace("MainForm", $"Message queue: cleaned up {cleaned} old messages");
                    }
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Message queue timer error: {ex.Message}");
            }
        }

        private IDockContent GetContentFromPersistString(string persistString)
        {
            // The Project pane (and its predecessor PromptTreeDocument) was retired in ticket e20e2ce0.
            // A saved layout that still names it falls through to null, and DockPanelSuite skips it.

            // Oracle: re-bind a saved dock/float position to the live always-on singleton
            // (created in InitializeOracle before this restore runs). Returns null if Oracle
            // failed to initialize, in which case DockPanelSuite skips the saved entry.
            if (persistString == "Oracle")
            {
                return _oracleService?.DockContent;
            }

            if (TerminalPersistString.TryParse(persistString, out string layoutPaneKey))
            {
                // Pair each restored TerminalDocument pane with its saved session: by the pane key
                // the entry carries, or in order for a layout saved before GH #74 (TerminalRestorePairing).
                // Reconciliation (task d14048ef): returning null skips the saved entry —
                // DockPanelSuite's documented contract, the same one the Oracle re-bind above
                // relies on — so a drifted layout.xml can't spawn an extra TerminalDocument.
                //
                // (1) No session left for this entry ⇒ a phantom blank pane. The pre-fix
                //     code created CreateTerminalForRestore(null) here, which is exactly the
                //     orphan/blank renderer that defeated the statusline. Skip it.
                TerminalSessionInfo sessionInfo = _terminalRestorePairing?.Take(layoutPaneKey);
                if (sessionInfo == null)
                {
                    // Record the drop in the in-app debug log so a skipped pane can be traced if
                    // reconciliation ever drops one the user expected (adversary finding, task
                    // d14048ef). The log exists by now (created in InitializeDockPanel on the
                    // constructor path; this factory runs from RestoreSession on Shown). Trace level
                    // records in Debug builds only: Release's Info floor drops it (follow-up 5512c1df).
                    string skipMsg = $"[RestoreSession] Skipping extra TerminalDocument pane (key {layoutPaneKey ?? "none"}, no saved session left of {_pendingTerminalSessions?.Count ?? 0}) — drifted layout would spawn a phantom blank terminal";
                    _debugLogService?.Trace("RestoreSession", skipMsg);
                    return null;
                }

                // (2) Agent name already materialized this restore ⇒ duplicate identity. Belt to
                //     the SettingsService read-dedup suspenders: if a dup somehow survived into the
                //     session list, skip the second same-named pane (and let the next pane consume
                //     the next session, preserving pairing for the remaining terminals).
                string title = sessionInfo?.CustomTitle;
                if (!string.IsNullOrEmpty(title) && !_restoredTerminalTitles.Add(title))
                {
                    string dupMsg = $"[RestoreSession] Skipping duplicate TerminalDocument for agent '{title}' (one-name-one-terminal invariant)";
                    _debugLogService?.Trace("RestoreSession", dupMsg);
                    return null;
                }

                return CreateTerminalForRestore(sessionInfo);
            }

            // Handle Chat, Activity, and Tasks panels (recreate if disposed)
            if (persistString == "ChatPanel")
            {
                if (_chatPanel == null || _chatPanel.IsDisposed)
                {
                    _chatPanel = new ChatPanelDocument();
                    if (_mcpServer?.Broker != null)
                    {
                        _chatPanel.Initialize(_mcpServer.Broker);
                        _chatPanel.InjectRequested += OnChatInjectRequested;
                        _chatPanel.ReplyRequested += OnChatReplyRequested;
                    }
                }
                return _chatPanel;
            }

            if (persistString == "ActivityPanel")
            {
                if (_activityPanel == null || _activityPanel.IsDisposed)
                {
                    _activityPanel = new ActivityPanelDocument();
                    if (_mcpServer?.Broker?.ActivityService != null)
                    {
                        _activityPanel.Initialize(_mcpServer.Broker.ActivityService, _mcpServer.PoolCoordinator, _mcpServer.Broker, _mcpServer.Broker.TaskDb);
                    }
                }
                return _activityPanel;
            }

            if (persistString == "TasksPanel")
            {
                if (_tasksPanel == null || _tasksPanel.IsDisposed)
                {
                    _tasksPanel = new TasksPanelDocument();
                    _tasksPanel.SetDebugLogService(_debugLogService);
                    if (_mcpServer?.Broker != null)
                    {
                        _tasksPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService, _settings);
                        WireTasksPanelEvents(_tasksPanel);
                    }
                }
                return _tasksPanel;
            }

            if (persistString == "ProfilePanel")
            {
                if (_profilePanel == null || _profilePanel.IsDisposed)
                {
                    _profilePanel = new ProfilePanel.ProfilePanelDocument();
                    if (_mcpServer?.Broker != null)
                    {
                        _profilePanel.SetMessageBroker(_mcpServer.Broker);
                    }
                }
                return _profilePanel;
            }

            if (persistString == "InboxPanel")
            {
                if (_inboxPanel == null || _inboxPanel.IsDisposed)
                {
                    _inboxPanel = new InboxPanelDocument();
                    if (_mcpServer?.Broker != null)
                    {
                        _inboxPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.DefaultInboxRecipient);
                    }
                    _inboxPanel.ApplyTheme(_currentTheme.IsDark);
                }
                return _inboxPanel;
            }

            // Missing until task edcdcdd5: the pane declared "AttentionPanel" as its persist string
            // but nothing here answered to it, so LoadFromXml got null and silently dropped the pane
            // on every restart. RestoreSinglePanel only runs on the no-layout-file path.
            if (persistString == "AttentionPanel")
            {
                if (_attentionPanel == null || _attentionPanel.IsDisposed)
                {
                    _attentionPanel = new AttentionPanel.AttentionPanelDocument();
                    WireAttentionPanel();
                }
                return _attentionPanel;
            }

            if (persistString == "OfficePanel")
            {
                if (_officePanel == null || _officePanel.IsDisposed)
                {
                    _officePanel = new OfficePanel.OfficePanelDocument();
                    if (_mcpServer?.Broker?.ActivityService != null)
                    {
                        _officePanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService);
                    }
                }
                return _officePanel;
            }

            if (persistString == "DebugPanel")
            {
                if (_debugPanel == null || _debugPanel.IsDisposed)
                {
                    _debugPanel = new DebugPanel();
                    _debugPanel.Initialize(_debugLogService);
                }
                return _debugPanel;
            }

            if (persistString == "FilePreviewPanel")
            {
                if (_filePreviewPanel == null || _filePreviewPanel.IsDisposed)
                {
                    _filePreviewPanel = new FilePreviewPanel.FilePreviewPanelDocument();
                    _filePreviewPanel.DebugLogService = _debugLogService;
                }
                return _filePreviewPanel;
            }

            return null;
        }

        /// <summary>
        /// Brings back, docked, every saved session the layout had no entry for
        /// (<see cref="TerminalRestorePairing.TakeRemaining"/>), under the same one-name-one-terminal
        /// rule as the layout's own entries. Each pane is caught on its own, so one failure cannot
        /// turn a successful layout restore into the manual one, which would restore every session
        /// a second time.
        /// </summary>
        private void RestoreSessionsMissingFromLayout()
        {
            var remaining = _terminalRestorePairing?.TakeRemaining();
            if (remaining == null) return;

            foreach (var session in remaining)
            {
                try
                {
                    string title = session.CustomTitle;
                    if (!string.IsNullOrEmpty(title) && !_restoredTerminalTitles.Add(title))
                    {
                        _debugLogService?.Trace("RestoreSession", $"[RestoreSession] Not restoring session '{title}' missing from the layout: the name is already restored");
                        continue;
                    }

                    var doc = CreateTerminalForRestore(session);
                    doc.Show(_dockPanel, DockState.Document);
                    _debugLogService?.Info("RestoreSession", $"[RestoreSession] Restored session '{title}' that the saved layout had no pane for (GH #74)");
                }
                catch (Exception ex)
                {
                    _debugLogService?.Error("RestoreSession", $"Could not restore a session missing from the layout: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// The pane keys of the terminal entries in a saved layout (GH #74), read before
        /// <c>LoadFromXml</c> so <see cref="TerminalRestorePairing"/> knows which sessions a later
        /// entry is keyed to. Empty for a layout from before #74, or one that cannot be read (the load
        /// that follows then fails or pairs in order, as before).
        /// </summary>
        private List<string> ReadLayoutTerminalPaneKeys(string layoutPath)
        {
            try
            {
                using var stream = System.IO.File.OpenRead(layoutPath);
                return TerminalPersistString.ReadLayoutPaneKeys(stream);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                _debugLogService?.Warning("RestoreSession", $"Could not read pane keys from the layout, pairing in order: {ex.Message}");
                return new List<string>();
            }
        }

        private TerminalDocument CreateTerminalForRestore(TerminalSessionInfo sessionInfo)
        {
            var doc = new TerminalDocument();
            doc.Terminal.SetDebugLogService(_debugLogService);
            doc.SetDebugLogService(_debugLogService); // Enable status bar logging
            doc.SetTheme(_currentTheme);
            doc.SetMessageBroker(_mcpServer?.Broker); // Enable status bar updates
            doc.TerminalExited += OnTerminalExited;
            WirePaneLaunchRecording(doc);
            doc.Terminal.FontSizeChanged += OnTerminalFontSizeChanged;
            doc.AgentSplitRatioChanged += OnAgentSplitRatioChanged;
            doc.HudSplitRatioChanged += OnHudSplitRatioChanged;
            doc.StatusBarHeightChanged += OnStatusBarHeightChanged;
            doc.HudTabZoomChanged += OnHudTabZoomChanged;
            doc.Terminal.TerminalClicked += OnTerminalClicked;
            doc.SaveAsPromptRequested += OnSaveAsPromptRequested;
            doc.DirectoryChanged += OnTerminalDirectoryChanged;
            doc.ProjectFileChanged += OnProjectFileChanged;
            doc.ClaudeCodeDetected += OnClaudeCodeDetected;
            doc.TaskDropped += OnTaskDroppedOnTerminal;

            // Wire up "Launch as..." context menu support
            doc.GetAvailableIdentities = () => GetAvailableIdentities().ToArray();
            doc.LaunchAsIdentityRequested += OnLaunchAsIdentityRequested;
            WireStartScreenEvents(doc);

            if (sessionInfo != null)
            {
                doc.PendingWorkingDirectory = sessionInfo.WorkingDirectory;
                doc.SetFontSize(sessionInfo.FontSize);
                if (!string.IsNullOrEmpty(sessionInfo.CustomTitle))
                {
                    doc.CustomTitle = sessionInfo.CustomTitle;
                }

                // The pane's key and helper link from the last run (task d71bb221). A link whose PM
                // pane is not restored, or is restored under another name, resolves to "Helpers of
                // <recorded PM>" (or "PM unknown" with no recorded name); it is never re-guessed.
                doc.RestorePaneKey(sessionInfo.PaneKey);
                doc.SetHelperLink(sessionInfo.HelperName, sessionInfo.SpawnerPaneKey, sessionInfo.SpawnerName);
            }
            else
            {
                doc.SetFontSize(_settings?.GetTerminalFontSize() ?? 10f);
            }

            // Apply global split ratios and zoom levels
            if (_settings != null)
            {
                doc.ApplyAgentSplitRatio(_settings.GetAgentPanelSplitRatio());
                doc.ApplyHudSplitRatio(_settings.GetHudSplitRatio());
                ApplySavedHudTabZooms(doc);
                doc.ApplyStatusBarHeight(_settings.GetStatusBarHeight());
            }

            _lastActiveTerminal = doc;
            return doc;
        }

        #region Panels and projects

        private void ToggleFilePreviewPanel()
        {
            if (_filePreviewPanel == null || _filePreviewPanel.IsDisposed)
            {
                _filePreviewPanel = new FilePreviewPanel.FilePreviewPanelDocument();
                _filePreviewPanel.DebugLogService = _debugLogService;
                _filePreviewPanel.ApplyTheme(_currentTheme.IsDark);
                _filePreviewPanel.Show(_dockPanel, GetSavedDockState("FilePreviewPanel", DockState.DockBottom));
                return;
            }

            if (_filePreviewPanel.Visible)
            {
                _filePreviewPanel.Hide();
            }
            else
            {
                _filePreviewPanel.Show(_dockPanel, GetSavedDockState("FilePreviewPanel", DockState.DockBottom));
                _filePreviewPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleChatPanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_chatPanel == null || _chatPanel.IsDisposed)
            {
                _chatPanel = new ChatPanelDocument();
                if (_mcpServer?.Broker != null)
                {
                    _chatPanel.Initialize(_mcpServer.Broker);
                    _chatPanel.InjectRequested += OnChatInjectRequested;
                    _chatPanel.ReplyRequested += OnChatReplyRequested;
                    _chatPanel.UpdateConnectionStatus(true);
                }
                _chatPanel.ApplyTheme(_currentTheme.IsDark);
                _chatPanel.Show(_dockPanel, GetSavedDockState("ChatPanel", DockState.DockRight));
                return;
            }

            if (_chatPanel.Visible)
            {
                _chatPanel.Hide();
            }
            else
            {
                _chatPanel.Show(_dockPanel, GetSavedDockState("ChatPanel", DockState.DockRight));
                _chatPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleActivityPanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_activityPanel == null || _activityPanel.IsDisposed)
            {
                _activityPanel = new ActivityPanelDocument();
                if (_mcpServer?.Broker?.ActivityService != null)
                {
                    _activityPanel.Initialize(_mcpServer.Broker.ActivityService, _mcpServer.PoolCoordinator, _mcpServer.Broker, _mcpServer.Broker.TaskDb);
                }
                _activityPanel.ApplyTheme(_currentTheme.IsDark);
                _activityPanel.Show(_dockPanel, GetSavedDockState("ActivityPanel", DockState.DockRight));
                return;
            }

            if (_activityPanel.Visible)
            {
                _activityPanel.Hide();
            }
            else
            {
                _activityPanel.Show(_dockPanel, GetSavedDockState("ActivityPanel", DockState.DockRight));
                _activityPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleOfficePanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_officePanel == null || _officePanel.IsDisposed)
            {
                _officePanel = new OfficePanel.OfficePanelDocument();
                if (_mcpServer?.Broker?.ActivityService != null)
                {
                    _officePanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService);
                }
                _officePanel.ApplyTheme(_currentTheme.IsDark);
                _officePanel.Show(_dockPanel, GetSavedDockState("OfficePanel", DockState.DockRight));
                return;
            }

            if (_officePanel.Visible)
            {
                _officePanel.Hide();
            }
            else
            {
                _officePanel.Show(_dockPanel, GetSavedDockState("OfficePanel", DockState.DockRight));
                _officePanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleAgentPanel()
        {
            // Agent panels are always embedded in terminals.
            // Toggle visibility of all EmbeddedAgentPanels across terminals.
            if (_embeddedAgentMap.Count == 0) return;

            // Get unique terminals that have embedded agents
            var terminals = new HashSet<TerminalDocument>();
            foreach (var info in _embeddedAgentMap.Values)
            {
                if (info.Terminal?.EmbeddedAgentPanel != null)
                    terminals.Add(info.Terminal);
            }

            foreach (var terminal in terminals)
            {
                terminal.EmbeddedAgentPanel.Visible = !terminal.EmbeddedAgentPanel.Visible;
            }
        }

        /// <summary>
        /// Create an embedded agent panel for a specific AgentProcess.
        /// </summary>
        private void CreateAgentPanel(AgentProcess agent, string agentName, string agentTerminalId, string spawnerName = null, string taskDescription = null, string subagentType = null, bool isTeamAgent = false)
        {
            CreateAgentPanel((IAgentMessageSource)agent, agentName, agentTerminalId, spawnerName, taskDescription, subagentType, isTeamAgent);
        }

        /// <summary>
        /// Create an embedded agent panel for any IAgentMessageSource.
        /// Used by both AgentProcess (piped I/O) and TranscriptTailer (native team watching).
        /// Always embeds in a terminal's EmbeddedAgentPanel (spawner → last active → first available).
        /// </summary>
        /// <param name="preferredTarget">The spawner's terminal when the caller has already identified the
        /// document itself (the native-teammate cwd match). It then replaces the name lookup entirely:
        /// re-deriving the document from its display title is how a placeholder tab, now titled just
        /// "Proj" (GH #26), title-scanned into a sibling "Bob - Proj" terminal (158d60ac).</param>
        private void CreateAgentPanel(IAgentMessageSource source, string agentName, string panelKey, string spawnerName = null, string taskDescription = null, string subagentType = null, bool isTeamAgent = false, TerminalDocument preferredTarget = null)
        {
            string layout = _settings?.GetAgentPanelLayout() ?? "SplitRight";

            // DoNotShow - skip panel creation entirely
            if (layout == "DoNotShow")
                return;

            // A tailer stopped for good (its member was removed, or the team or root went away while
            // this card waited for the UI thread) has nothing more to show (268acc24).
            if (source is TranscriptTailer { IsShutDown: true })
            {
                _debugLogService?.Info("CreateAgentPanel", $"Skipping '{agentName}': its tailer has already been shut down");
                return;
            }

            // Always embed in a terminal's EmbeddedAgentPanel.
            // Priority: caller's document → exact name lookup → fuzzy name → identity scan → last active → first available.
            TerminalDocument targetTerminal = null;

            if (preferredTarget != null)
            {
                lock (_terminalDocMapLock)
                {
                    // The match was made before a BeginInvoke, so the pane may have closed since.
                    if (!preferredTarget.IsDisposed && _terminalDocMap.ContainsValue(preferredTarget))
                        targetTerminal = preferredTarget;
                }
                _debugLogService?.Info("CreateAgentPanel", targetTerminal != null
                    ? $"  Using caller's terminal for '{agentName}' (spawner='{spawnerName}')"
                    : $"  Caller's terminal for '{agentName}' has closed; not falling back to a name lookup");
            }
            else if (!string.IsNullOrEmpty(spawnerName))
            {
                _debugLogService?.Info("CreateAgentPanel", $"Looking for spawner '{spawnerName}' in _agentNameToTerminalDoc ({_agentNameToTerminalDoc.Count} entries)");
                lock (_terminalDocMapLock)
                {
                    // Primary: exact agent name → terminal lookup (populated at registration)
                    if (_agentNameToTerminalDoc.TryGetValue(spawnerName, out var namedTerminal))
                    {
                        targetTerminal = namedTerminal;
                        _debugLogService?.Info("CreateAgentPanel", $"  MATCH FOUND via name map: spawner='{spawnerName}'");
                    }

                    // Fuzzy match: "Agent Alice" → "Alice", or "Alice" → "Agent Alice"
                    // The hook may record "Alice" but register_terminal uses "Agent Alice" or vice versa
                    if (targetTerminal == null)
                    {
                        foreach (var kvp in _agentNameToTerminalDoc)
                        {
                            if (kvp.Key.Contains(spawnerName, StringComparison.OrdinalIgnoreCase) ||
                                spawnerName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                            {
                                targetTerminal = kvp.Value;
                                _debugLogService?.Info("CreateAgentPanel", $"  MATCH FOUND via fuzzy name: '{kvp.Key}' ~ '{spawnerName}'");
                                break;
                            }
                        }
                    }

                    // Fallback: match the spawner's identity across all terminals (handles unregistered
                    // or renamed terminals). This used to be a Contains scan over Text/TabText, which
                    // matched "Proj" inside "Bob - Proj" (158d60ac); display text is not an identity.
                    if (targetTerminal == null)
                    {
                        targetTerminal = TerminalDocument.FindByIdentity(_terminalDocMap.Values, spawnerName);
                        if (targetTerminal != null)
                            _debugLogService?.Info("CreateAgentPanel", $"  MATCH FOUND via identity: spawner='{spawnerName}'");
                    }
                }
            }

            // Fallback for NON-team agents only: try last active terminal, then first available.
            // Team agents MUST route to their spawner's terminal — wrong terminal causes
            // jittering and stale panels. Better to skip the panel than show it on the wrong terminal.
            if (!isTeamAgent)
            {
                if (targetTerminal?.EmbeddedAgentPanel == null && _lastActiveTerminal?.EmbeddedAgentPanel != null)
                {
                    targetTerminal = _lastActiveTerminal;
                    _debugLogService?.Info("CreateAgentPanel", $"FALLBACK: Using last active terminal for non-team agent '{agentName}'");
                }

                if (targetTerminal?.EmbeddedAgentPanel == null)
                {
                    lock (_terminalDocMapLock)
                    {
                        foreach (var kvp in _terminalDocMap)
                        {
                            if (kvp.Value.EmbeddedAgentPanel != null)
                            {
                                targetTerminal = kvp.Value;
                                _debugLogService?.Info("CreateAgentPanel", $"Using first available terminal '{kvp.Key}' as fallback for '{agentName}'");
                                break;
                            }
                        }
                    }
                }
            }
            else if (targetTerminal?.EmbeddedAgentPanel == null)
            {
                _debugLogService?.Warning("CreateAgentPanel", $"Team agent '{agentName}' spawner '{spawnerName ?? "null"}' not found in any terminal — skipping panel to avoid misrouting");
                return;
            }

            if (targetTerminal?.EmbeddedAgentPanel == null)
            {
                _debugLogService?.Error("CreateAgentPanel", $"No terminal with EmbeddedAgentPanel found for '{agentName}' - cannot create panel");
                return;
            }

            _debugLogService?.Info("CreateAgentPanel", $"Embedding agent '{agentName}' in terminal '{targetTerminal.TabText}'");

            var slot = targetTerminal.EmbeddedAgentPanel.AddAgentSlot(agentName);
            var control = new AgentPanelControl { Dock = DockStyle.Fill, DebugLogService = _debugLogService };
            control.PageLoaded += (s, e) =>
            {
                if (!control.IsDisposed) KeepFocusAfterWebLoad($"Agent panel '{agentName}'", control.HasKeyboardFocus);
            };
            slot.Controls.Add(control);
            control.AttachAgent(source, agentName, taskDescription, subagentType, isTeamAgent);
            control.ApplyTheme(_currentTheme.IsDark);

            // Apply global agent panel zoom and propagate changes to all panels
            double agentZoom = _settings?.GetAgentPanelZoom() ?? 1.0;
            control.SetZoomFactor(agentZoom);
            control.ZoomChanged += (s, zoom) => OnEmbeddedAgentPanelZoomChanged(zoom);

            _embeddedAgentMap[panelKey] = (control, slot, targetTerminal);

            // Manual close via the X button inside the agent panel WebView
            control.CloseRequested += (s, e) =>
            {
                async void HandleEmbeddedCloseRequested()
                {
                    // If agent is still running, prompt user before closing
                    if (control.HasActiveAgent)
                    {
                        var result = MessageBox.Show(
                            DialogOwner(),
                            "An agent is still running in this panel.\n\nTerminate the agent process?",
                            "Close Agent Panel",
                            MessageBoxButtons.YesNoCancel,
                            MessageBoxIcon.Question);

                        if (result == DialogResult.Cancel) return;
                        if (result == DialogResult.Yes)
                            await control.StopAgentAsync();
                    }

                    if (_embeddedAgentMap.Remove(panelKey, out var info))
                        TearDownAgentCard(info, collapseIfEmpty: true);
                }

                try
                {
                    if (InvokeRequired)
                        BeginInvoke(new Action(HandleEmbeddedCloseRequested));
                    else
                        HandleEmbeddedCloseRequested();
                }
                catch (ObjectDisposedException) { }
            };

            // Remove the slot when the agent stops, unless it FINISHED (exit 0) and Settings > General >
            // Agent Panel > On Complete is "Keep open" (GH #89): then the panel stays, showing
            // "completed", until the Owner closes it with its X. Any other stop (a team reclaiming
            // the transcript, the watcher shutting down, an error) still removes it.
            void OnSourceStopped(int exitCode)
            {
                void HandleEmbeddedStopped()
                {
                    // Only this card: after a wake (268acc24) the key can belong to a newer card.
                    if (!_embeddedAgentMap.TryGetValue(panelKey, out var current) || !ReferenceEquals(current.Control, control))
                        return;

                    if (exitCode == 0 && _settings?.GetAgentPanelCloseMode() == "ManualClose")
                        return;

                    // Complete() raises Stopped outside its lock, so a wake on another thread can get in
                    // first: a member that is working again keeps its card.
                    if (exitCode == 0 && source.IsActive)
                        return;

                    if (_embeddedAgentMap.Remove(panelKey, out var info))
                        TearDownAgentCard(info, collapseIfEmpty: true);
                }

                try
                {
                    if (InvokeRequired)
                        BeginInvoke(new Action(HandleEmbeddedStopped));
                    else
                        HandleEmbeddedStopped();
                }
                catch (ObjectDisposedException) { }
            }

            // Unsubscribed when the card goes, whichever path removes it (they all dispose the control):
            // a woken member gets a new card, and the old card's handler must not outlive it (268acc24).
            EventHandler<int> stoppedHandler = (s, exitCode) => OnSourceStopped(exitCode);
            source.Stopped += stoppedHandler;
            control.Disposed += (s, e) => source.Stopped -= stoppedHandler;

            // The agent may have finished between being announced and this card being built (the
            // announcement is queued to the UI thread): its Stopped(0) went to nobody, so apply it now.
            if (source is TranscriptTailer { IsCompleted: true })
                OnSourceStopped(0);
        }

        /// <summary>
        /// Whether a subagent or agent-team member found by the team watcher gets a new card beside its
        /// terminal: Settings "Display subagents in a side panel", off by default (ticket df722d0d). Read at
        /// each discovery, so a change applies to subagents found after it. The watcher still runs either
        /// way (Office pane, the header's subagents count, idle-subagent reminders) and still stops the
        /// agent's transcript reader when it finishes. spawn_agent processes do not come through here.
        /// </summary>
        private bool SubagentCardsWanted(string agentName)
        {
            if (_settings?.GetShowSubagentPanel() == true)
                return true;
            _debugLogService?.Trace("MainForm", $"No side card for {agentName}: Display subagents in a side panel is off");
            return false;
        }

        /// <summary>
        /// Take down one embedded agent card that the caller has already removed from
        /// <c>_embeddedAgentMap</c> (925c8cff: the one teardown every card-removal path uses). Detaches
        /// the agent first, so its Stopped cannot reach the card again; then removes the slot, disposes
        /// the control and, when <paramref name="collapseIfEmpty"/>, collapses the pane's agent panel
        /// once it holds no card.
        /// <para>A stale entry is allowed for: a card whose pane or control was already disposed (its
        /// terminal closed) skips the parts that need it, rather than touching a disposed object.</para>
        /// <para>Does not stop the agent. The removal paths used to call <c>StopAgentAsync</c> after
        /// <c>DetachAgent</c>, which did nothing: <c>StopAgentAsync</c> acts on the attached agent, and
        /// <c>DetachAgent</c> has just cleared it. Team and subagent tailers are stopped by the watcher
        /// that removed them.</para>
        /// </summary>
        private static void TearDownAgentCard((AgentPanelControl Control, Panel Slot, TerminalDocument Terminal) card, bool collapseIfEmpty)
        {
            bool controlLive = card.Control != null && !card.Control.IsDisposed;
            bool terminalLive = card.Terminal != null && !card.Terminal.IsDisposed;

            if (controlLive)
                card.Control.DetachAgent();
            if (terminalLive)
                card.Terminal.EmbeddedAgentPanel?.RemoveAgentSlot(card.Slot);
            if (controlLive)
                card.Control.Dispose();
            if (collapseIfEmpty && terminalLive && card.Terminal.EmbeddedAgentPanel?.AgentSlotCount == 0)
                card.Terminal.ForceCollapseAgentPanel();
        }

        /// <summary>What to do with a team member's card when the member is announced.</summary>
        internal enum TeamCardAction
        {
            /// <summary>No card for this key yet: build one.</summary>
            Create,
            /// <summary>This agent already has its card: leave it.</summary>
            Keep,
            /// <summary>This agent's card is still showing after it completed, and it woke: re-attach it.</summary>
            Reattach,
            /// <summary>The card is stale (its pane closed) or holds another agent: remove it, build a new one.</summary>
            Replace
        }

        /// <summary>
        /// The card decision for an announced team member (268acc24). <paramref name="sameAgent"/>: the
        /// existing, live card is attached to the announced tailer. A card left from a closed pane, or
        /// a card kept open (On Complete = Keep open) for an earlier agent of the same name, gives way
        /// whatever <paramref name="isWake"/> says; before, it blocked the new member's card for good.
        /// </summary>
        internal static TeamCardAction DecideTeamCard(bool hasEntry, bool stale, bool sameAgent, bool isWake)
        {
            if (!hasEntry) return TeamCardAction.Create;
            if (stale || !sameAgent) return TeamCardAction.Replace;
            return isWake ? TeamCardAction.Reattach : TeamCardAction.Keep;
        }

        /// <summary>
        /// Initialize the TeamWatcherService to detect native Claude Code agent teams
        /// and display their conversations in Agent Panel tabs.
        /// </summary>
        private void InitializeTeamWatcher()
        {
            try
            {
                // Derive the project slug from the working directory
                // Pattern: H:\DevLaptop\Foo\Bar → H--DevLaptop-Foo-Bar
                string workingDir = System.IO.Directory.GetCurrentDirectory();
                string projectSlug = GetClaudeProjectSlug(workingDir);

                _teamWatcher = new TeamWatcherService(projectSlug);
                _teamWatcher.DebugLogService = _debugLogService;

                _teamWatcher.TeammateDiscovered += (s, e) =>
                {
                    // Resolve spawner: if hook didn't provide it, try matching the team lead's
                    // cwd against registered terminal working directories.
                    string resolvedSpawner = e.SpawnerName;
                    // When the cwd match finds the lead's terminal, hand that DOCUMENT on rather than a
                    // name for CreateAgentPanel to look up again: a display title is not an identity, and
                    // a placeholder tab titled just "Proj" title-scans into "Bob - Proj" (158d60ac).
                    TerminalDocument spawnerDoc = null;
                    if (string.IsNullOrEmpty(resolvedSpawner) && !string.IsNullOrEmpty(e.LeadCwd))
                    {
                        lock (_terminalDocMapLock)
                        {
                            foreach (var kvp in _terminalDocMap)
                            {
                                string termCwd = kvp.Value.GetWorkingDirectory();
                                // c8ee0eec item 12: the team was found under one Claude profile's folder, so
                                // only a pane launched under THAT profile can be its lead. A pane of another
                                // profile sitting in the same folder is not a match.
                                if (!string.IsNullOrEmpty(termCwd) &&
                                    termCwd.Equals(e.LeadCwd, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(TeamWatcherService.GetConfigRootForProfileName(kvp.Value.LaunchClaudeProfileName), e.ConfigRoot, StringComparison.OrdinalIgnoreCase))
                                {
                                    spawnerDoc = kvp.Value;
                                    resolvedSpawner = kvp.Value.CustomTitle ?? kvp.Value.TabText ?? kvp.Key;
                                    _debugLogService?.Info("MainForm", $"Resolved spawner for team '{e.TeamName}' via cwd match: '{resolvedSpawner}' (cwd={e.LeadCwd})");
                                    break;
                                }
                            }
                        }
                    }

                    _debugLogService?.Info("MainForm", $"Native teammate discovered: {e.MemberName} in team {e.TeamName}, spawner: {resolvedSpawner ?? "(unknown)"}");

                    // TeamKey, not TeamName: the same team name can exist under two Claude profiles.
                    string panelKey = $"team:{e.TeamKey}:{e.MemberName}";

                    void DoCreate()
                    {
                        // A late announcement from a tailer already stopped for good (a member removed and
                        // replaced while its wake was on the way) must not touch the map: Replace would
                        // dispose the replacement's card, and CreateAgentPanel would then refuse this one.
                        if (e.Tailer is TranscriptTailer { IsShutDown: true })
                            return;

                        string cardName = $"{e.MemberName} ({e.TeamName})";
                        bool hasEntry = _embeddedAgentMap.TryGetValue(panelKey, out var existing);
                        bool stale = hasEntry && (existing.Control == null || existing.Control.IsDisposed
                            || existing.Terminal == null || existing.Terminal.IsDisposed);
                        bool sameAgent = hasEntry && !stale && ReferenceEquals(existing.Control.AttachedAgent, e.Tailer);

                        var action = DecideTeamCard(hasEntry, stale, sameAgent, e.IsWake);
                        if (action == TeamCardAction.Keep)
                        {
                            _debugLogService?.Trace("MainForm", $"{e.MemberName} ({e.TeamName}) already has its card; announcement ignored");
                            return;
                        }
                        if (action == TeamCardAction.Reattach)
                        {
                            existing.Control.AttachAgent(e.Tailer, cardName, e.TaskDescription, e.SubagentType, isTeamAgent: true);
                            return;
                        }
                        if (action == TeamCardAction.Replace)
                        {
                            _embeddedAgentMap.Remove(panelKey);
                            // No collapse: the new card is added next, possibly to the same pane.
                            TearDownAgentCard(existing, collapseIfEmpty: false);
                            _debugLogService?.Info("MainForm", $"Replacing the {(stale ? "stale" : "earlier")} card of {e.MemberName} with the new agent's card");
                        }

                        // Settings "Display subagents in a side panel", off by default (ticket df722d0d): no NEW
                        // card (a replaced one was removed above). A card already showing keeps being updated.
                        if (!SubagentCardsWanted(cardName))
                            return;

                        CreateAgentPanel(e.Tailer, cardName, panelKey, resolvedSpawner, e.TaskDescription, e.SubagentType, isTeamAgent: true, preferredTarget: spawnerDoc);
                    }

                    // Asynchronous (not wait) to prevent deadlocks when multiple terminals discover
                    // team agents concurrently. RunOnUiThread, not InvokeRequired: the watcher reports
                    // existing teams before this form has a handle, when InvokeRequired is false off-thread
                    // and the panel would be built on the watcher's thread (GitHub #38).
                    RunOnUiThread(DoCreate);
                };

                _teamWatcher.TeamRemoved += (s, e) =>
                {
                    _debugLogService?.Info("MainForm", $"Native team removed: {e.TeamName} (members: {string.Join(", ", e.MemberNames)})");

                    // Same route as the discovery handlers: before this form has a handle a discovery is
                    // queued, so the removal must queue behind it rather than run first on the watcher's
                    // thread and leave the panel it should close to be created afterwards (GitHub #38).
                    RunOnUiThread(() => CleanupTeamPanels(e.TeamKey, e.ConfigRoot, e.IsDefaultRoot, e.MemberNames, e.TranscriptPaths));
                };

                _teamWatcher.MemberRemoved += (s, e) =>
                {
                    string panelKey = $"team:{e.TeamKey}:{e.MemberName}";
                    _debugLogService?.Info("MainForm", $"Native teammate removed: {e.MemberName} from team {e.TeamName}, closing panel");

                    void CloseAgentPanel()
                    {
                        // A member that finished cleanly keeps its card under On Complete = Keep open,
                        // even when the lead then stops it: the removal is not a failure (268acc24).
                        if (_settings?.GetAgentPanelCloseMode() == "ManualClose"
                            && _embeddedAgentMap.TryGetValue(panelKey, out var kept)
                            && kept.Control?.AttachedAgent is TranscriptTailer { IsCompleted: true })
                        {
                            _debugLogService?.Info("MainForm", $"Keeping the finished card of {e.MemberName} open (On Complete = Keep open)");
                            return;
                        }

                        if (_embeddedAgentMap.Remove(panelKey, out var embedded))
                            TearDownAgentCard(embedded, collapseIfEmpty: true);
                    }

                    // Queued behind any pending creation of this panel, as for TeamRemoved above.
                    RunOnUiThread(CloseAgentPanel);
                };

                _teamWatcher.SubagentDiscovered += (s, e) =>
                {
                    // Resolve spawner from session_agent_map when hook tracking missed it
                    string resolvedSpawner = e.SpawnerName;
                    if (string.IsNullOrEmpty(resolvedSpawner) && !string.IsNullOrEmpty(e.ParentSessionId))
                    {
                        try
                        {
                            resolvedSpawner = _mcpServer?.Broker?.TaskDb?.GetSessionAgentName(e.ParentSessionId);
                            if (!string.IsNullOrEmpty(resolvedSpawner))
                                _debugLogService?.Info("MainForm", $"Resolved spawner from session_agent_map: session={e.ParentSessionId} → {resolvedSpawner}");
                        }
                        catch { /* best effort */ }
                    }

                    _debugLogService?.Info("MainForm", $"Non-team subagent discovered: {e.MemberName}, spawner: {resolvedSpawner ?? "(unknown)"}, desc: \"{e.TaskDescription ?? ""}\"");

                    // Built by the watcher, with the Claude profile folder in it for any profile but
                    // Default: a same-named subagent under a second profile is another panel, not a
                    // duplicate of the first to be dropped (which also left its tailer running).
                    string panelKey = e.SubagentPanelKey;

                    void DoCreate()
                    {
                        // The key is built from the display name, which repeats ("verifier"). A finished
                        // panel kept open by On Complete = Keep open (GH #89) gives way to the new agent;
                        // otherwise the new agent would run with no panel at all.
                        if (_embeddedAgentMap.TryGetValue(panelKey, out var held) && held.Control?.HasActiveAgent != true
                            && _embeddedAgentMap.Remove(panelKey, out var finished))
                        {
                            // No collapse: the new agent's card is added next.
                            TearDownAgentCard(finished, collapseIfEmpty: false);
                        }

                        if (!_embeddedAgentMap.ContainsKey(panelKey) && SubagentCardsWanted(e.MemberName))
                            CreateAgentPanel(e.Tailer, e.MemberName, panelKey, resolvedSpawner, e.TaskDescription, e.SubagentType);
                    }

                    // See TeammateDiscovered above: never build the panel on the watcher's thread (GitHub #38).
                    RunOnUiThread(DoCreate);
                };

                // Wire broker event for SubagentStop hook → close agent panel
                if (_mcpServer?.Broker != null)
                {
                    _mcpServer.Broker.AgentPanelCloseRequested += (s, transcriptPath) =>
                    {
                        _teamWatcher?.StopOrphanTailer(transcriptPath);
                    };
                }

                // Bridge team agent SendMessage calls to ChatPanel via MessageBroker
                _teamWatcher.TeamMessageSent += (s, e) =>
                {
                    try
                    {
                        var json = System.Text.Json.JsonDocument.Parse(e.Message.Content);
                        var root = json.RootElement;
                        string msgType = root.TryGetProperty("type", out var t) ? t.GetString() : "";
                        string recipient = root.TryGetProperty("recipient", out var r) ? r.GetString() : "";
                        string content = root.TryGetProperty("content", out var c) ? c.GetString() : "";

                        if (msgType == "message" && !string.IsNullOrEmpty(content))
                        {
                            _mcpServer?.Broker?.RecordTeamMessage(e.MemberName, recipient, content, e.TeamName);
                            // Native team agents deliver messages via Claude Code's built-in
                            // SendMessage/teammate-message channel. No inbox bridging needed —
                            // writing to InboxFileWriter caused duplicate delivery.
                        }
                    }
                    catch (Exception ex)
                    {
                        _debugLogService?.Trace("MainForm", $"Failed to parse team message from {e.MemberName}: {ex.Message}");
                    }
                };

                _teamWatcher.StartWatching();
                _debugLogService?.Info("MainForm", $"TeamWatcherService started (slug: {projectSlug})");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Error initializing TeamWatcher: {ex.Message}");
            }
        }

        /// <summary>
        /// Initialize and start the Oracle advisory agent.
        /// Oracle is always-on: launches with MultiTerminal in a dockable/floatable terminal,
        /// auto-restarts on crash, only shuts down when MT closes. Her dock/float position is
        /// persisted across sessions. Clicking Oracle in the dashboard header activates her.
        /// </summary>
        private readonly OracleBootstrapGate _oracleBootstrap = new OracleBootstrapGate(); // Only send digest bootstrap once per app session
        private System.Windows.Forms.Timer _oracleDigestTimer; // Recurring digest trigger

        private void InitializeOracle()
        {
            // Oracle is OPT-IN for now — the advisory-agent feature isn't complete enough to
            // distribute, so it does NOT auto-start with MultiTerminal. Re-enable by setting the
            // MULTITERMINAL_ORACLE env var to 1/true/on/yes/enabled (MULTITERMINAL_* convention).
            // Absent/empty/anything-else = off. When off we skip creation entirely; the rest of the
            // app is already null-safe on _oracleService (EnsureVisible, the "Oracle" dock-restore
            // factory, SavePanelState, and the digest-timer teardown all use ?. guards).
            var oracleFlag = Environment.GetEnvironmentVariable("MULTITERMINAL_ORACLE")?.Trim();
            var oracleEnabled = oracleFlag != null && new[] { "1", "true", "on", "yes", "enabled" }
                .Contains(oracleFlag, StringComparer.OrdinalIgnoreCase);
            if (!oracleEnabled)
            {
                _debugLogService?.Info("MainForm", "Oracle disabled (opt-in): set MULTITERMINAL_ORACLE=1 to enable. Not starting.");
                return;
            }

            try
            {
                _oracleService = new OracleService(
                    log: (source, msg) => _debugLogService?.Info(source, msg),
                    debugLogService: _debugLogService);

                // Start Oracle first so it generates its docId. Pass the dock panel so Oracle
                // is hosted as a dockable/floatable DockContent. The form is created here
                // (before RestoreSession's LoadFromXml) so the layout-restore factory can
                // re-bind a saved "Oracle" position to this live instance.
                _oracleService.Start(_dockPanel);

                // Register Oracle terminal with the same docId so broker and ConPTY are in sync.
                //
                // Run 6: this discarded the RegisterResult. "Oracle" is a REAL name, not the exempt
                // "Unassigned" sentinel, so gate (4) applies to it — and a refusal here would leave
                // Oracle running under a name the broker had rejected: visible in the dock, addressable
                // by nobody, with nothing logged. Exactly the class 4c3f60d set out to eliminate, missed
                // because the census that guarantees its absence could not see a `?.` receiver.
                //
                // Oracle is a singleton with a fixed name, so there is no placeholder to fall back to
                // the way PreRegisterTerminalWithName does. The honest handling is therefore to say so:
                // Oracle still starts (it is useful locally even when unaddressable), but the refusal
                // reaches the log with the broker's own sentence instead of vanishing.
                //
                // Ticket 9a731cda run 1: registered WITH Oracle's launch nonce (the one injected into her
                // terminal's env), through OracleService so the nonce and docId come from one owner. A
                // nonce-less row would become pid-held once her MCP server's self-registration binds
                // claude.exe's pid, and a pid-held row refuses the deployed plugin's credential post,
                // which omits ownerPid; her bootstrap fires only on MessagingCredentialsStored.
                var oracleRegistration = _oracleService.RegisterWithBroker(_mcpServer?.Broker);
                if (oracleRegistration != null && !oracleRegistration.Success)
                {
                    _debugLogService?.Warning("MainForm", $"Registration of '{OracleService.OracleName}' was refused by the broker. Oracle is running but is NOT addressable — messages to it will not route. Broker said: {oracleRegistration.Error ?? "(no reason given)"}");
                }

                // Apply user's font size and theme to Oracle's terminal
                float oracleFontSize = _settings?.GetTerminalFontSize() ?? 10f;
                _oracleService.SetFontSize(oracleFontSize);
                _oracleService.ApplyTheme(_currentTheme.IsDark);

                // Start recurring digest timer (every 2 hours)
                _oracleDigestTimer = new System.Windows.Forms.Timer { Interval = 2 * 60 * 60 * 1000 };
                _oracleDigestTimer.Tick += OnOracleDigestTimerTick;
                _oracleDigestTimer.Start();

                _debugLogService?.Info("MainForm", $"Oracle started (always-on, dockable/floatable, docId={_oracleService.DocId}, digest every 2h)");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Failed to initialize Oracle: {ex.Message}");
            }
        }

        private async void OnOracleDigestTimerTick(object sender, EventArgs e)
        {
            var oracleTerminal = _mcpServer?.Broker?.GetTerminal(OracleService.OracleName);
            if (oracleTerminal == null || !HasSessionRoute(oracleTerminal.Name, oracleTerminal.ChannelPort))
            {
                _debugLogService?.Warning("MainForm", "Oracle digest timer: Oracle not connected, or has no native ingress or channel port");
                return;
            }

            try
            {
                string digestMessage = "Scheduled digest check: run the /daily-intel skill to process the digest pipeline. Do NOT call get_daily_digest directly — you MUST use /daily-intel.";
                bool delivered = await DeliverToSessionAsync(oracleTerminal.Name, oracleTerminal.ChannelPort, "System", digestMessage);
                _debugLogService?.Info("MainForm", $"Oracle scheduled digest {(delivered ? "delivered" : "failed")}");
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("MainForm", $"Oracle digest timer failed: {ex.Message}");
            }
        }

        // Oracle terminal management removed — OracleService now owns the terminal
        // via OracleTerminalForm (always-on, hidden popup, auto-restart)

        private void CleanupTeamPanels(string teamKey, string configRoot, bool isDefaultRoot, List<string> memberNames = null, List<string> transcriptPaths = null)
        {
            // Three matches, each confined to the removed team's own Claude profile folder:
            //  1. team panels, by teamKey: TeamWatcherService's (profile folder, team name) identity,
            //     the value those panel keys were built from;
            //  2. orphan subagent panels by member name, only among panels whose key says they are
            //     under configRoot (TeamWatcherService.SelectOrphanSubagentPanels);
            //  3. orphan panels by transcript path, and the team's transcripts are under its root.
            // So removing one profile's team (or dropping a whole profile, which removes each of its
            // teams) does not close a panel that belongs to another profile.
            string prefix = $"team:{teamKey}:";

            // Close and remove team-keyed embedded panels
            var embeddedKeys = _embeddedAgentMap.Keys.Where(k => k.StartsWith(prefix)).ToList();

            // Also remove orphan panels that match the team's agent names. The match is by name in
            // either direction ("Agent Alice" vs "Alice"), among this root's subagent panels only.
            foreach (var key in TeamWatcherService.SelectOrphanSubagentPanels(_embeddedAgentMap.Keys, memberNames, configRoot, isDefaultRoot))
            {
                if (!embeddedKeys.Contains(key))
                    embeddedKeys.Add(key);
            }

            // Match orphan panels by transcript path stored in the agent's slot tag
            if (transcriptPaths != null)
            {
                foreach (var kvp in _embeddedAgentMap)
                {
                    if (embeddedKeys.Contains(kvp.Key)) continue;
                    if (kvp.Value.Control?.AttachedAgent is TranscriptTailer tailer)
                    {
                        // Check if any of the tailer's transcript files match a team transcript
                        foreach (var tp in transcriptPaths)
                        {
                            if (tailer.HasTranscriptFile(tp))
                            {
                                embeddedKeys.Add(kvp.Key);
                                _debugLogService?.Info("CleanupTeamPanels", $"Matched orphan panel '{kvp.Key}' by transcript path");
                                break;
                            }
                        }
                    }
                }
            }

            // Track which terminals had slots removed so we can force-collapse if empty
            var affectedTerminals = new HashSet<TerminalDocument>();

            foreach (var key in embeddedKeys)
            {
                if (_embeddedAgentMap.Remove(key, out var info))
                {
                    if (info.Terminal != null)
                        affectedTerminals.Add(info.Terminal);
                    // Collapsed below, once per terminal, after all of the team's cards are gone.
                    TearDownAgentCard(info, collapseIfEmpty: false);
                }
            }

            // Force-collapse any affected terminal's agent panel if it has no remaining slots.
            // This is the direct fix — don't rely on VisibilityRequested event chain.
            foreach (var terminal in affectedTerminals)
            {
                if (terminal.EmbeddedAgentPanel?.AgentSlotCount == 0)
                {
                    terminal.ForceCollapseAgentPanel();
                }
            }
        }

        /// <summary>
        /// Convert a project path to Claude Code's project slug format.
        /// H:\DevLaptop\Foo\Bar → H--DevLaptop-Foo-Bar
        /// </summary>
        private static string GetClaudeProjectSlug(string projectPath)
        {
            if (string.IsNullOrEmpty(projectPath)) return "unknown";

            string normalized = projectPath.Replace('/', '\\').TrimEnd('\\');
            var sb = new System.Text.StringBuilder();

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (c == ':')
                {
                    sb.Append("--");
                    if (i + 1 < normalized.Length && normalized[i + 1] == '\\')
                        i++; // Skip the backslash after colon
                }
                else if (c == '\\')
                {
                    sb.Append('-');
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private void ToggleTasksPanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_tasksPanel == null || _tasksPanel.IsDisposed)
            {
                _tasksPanel = new TasksPanelDocument();
                _tasksPanel.SetDebugLogService(_debugLogService);
                if (_mcpServer?.Broker != null)
                {
                    _tasksPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService, _settings);
                    WireTasksPanelEvents(_tasksPanel);
                }
                _tasksPanel.ApplyTheme(_currentTheme.IsDark);
                _tasksPanel.Show(_dockPanel, GetSavedDockState("TasksPanel", DockState.DockBottom));
                return;
            }

            if (_tasksPanel.Visible)
            {
                _tasksPanel.Hide();
            }
            else
            {
                _tasksPanel.Show(_dockPanel, GetSavedDockState("TasksPanel", DockState.DockBottom));
                _tasksPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleInboxPanel()
        {
            if (_inboxPanel == null || _inboxPanel.IsDisposed)
            {
                _inboxPanel = new InboxPanelDocument();
                if (_mcpServer?.Broker != null)
                {
                    _inboxPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.DefaultInboxRecipient);
                }
                _inboxPanel.ApplyTheme(_currentTheme.IsDark);
                _inboxPanel.Show(_dockPanel, GetSavedDockState("InboxPanel", DockState.DockRight));
                return;
            }

            if (_inboxPanel.Visible)
            {
                _inboxPanel.Hide();
            }
            else
            {
                _inboxPanel.Show(_dockPanel, GetSavedDockState("InboxPanel", DockState.DockRight));
                _inboxPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        /// <summary>
        /// Wires the attention panel's three outbound events (task 2289bb8a items 4, 6, 7).
        /// </summary>
        /// <remarks>
        /// Called from every place the panel can come into existence — initial construction and
        /// the toggle's recreate-after-close path — because a panel recreated by the toggle with
        /// no wiring looks completely normal and silently does nothing when clicked.
        /// </remarks>
        /// <summary>
        /// Attention state changed on a background thread; repaint on the UI thread
        /// (task 2289bb8a item 5).
        /// </summary>
        /// <remarks>
        /// COALESCED (task 85af4635, pipeline run 1 debugger). One event per changed card is the
        /// right granularity for the SOURCE — <c>AgentAttentionService</c> raises on every live
        /// activity line so cards keep moving — but it is the wrong granularity for the SINK:
        /// <see cref="RefreshAttentionPanel"/> rebuilds the entire rail from
        /// <c>Snapshot()</c> every time, so N queued refreshes do N times the work to arrive at
        /// the state the last one alone would have produced.
        /// <para>
        /// That was free while the refresh was pure in-memory work. It stopped being free the
        /// moment it touched disk, and <c>AgentActivityWatcher</c> drains up to 200 rows per tick —
        /// so a late-prime replay queued 200 full rebuilds. Dropping the redundant posts is
        /// lossless precisely BECAUSE the refresh is a full rebuild: intermediate snapshots are
        /// skipped, never merged, and the final state is identical.
        /// </para>
        /// </remarks>
        private void OnAgentAttentionChanged(object sender, AgentAttentionEntry e)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;

                // Interlocked, not a plain bool: this fires from the watcher's background thread
                // and from the broker's, so a check-then-set would let two posts through.
                if (System.Threading.Interlocked.Exchange(ref _attentionRefreshPending, 1) == 1) return;

                BeginInvoke(new Action(() =>
                {
                    // Cleared BEFORE the rebuild, so a change arriving DURING it still queues one
                    // more pass. Clearing afterwards would drop that event and leave the rail
                    // showing state it had already been told was out of date.
                    System.Threading.Interlocked.Exchange(ref _attentionRefreshPending, 0);
                    RefreshPaneAttention();
                    RefreshAttentionPanel();
                    // An agent reaching a pause is when its queued GitHub notices go out (task e4924065).
                    DeliverAllGitHubNotices();
                }));
            }
            catch
            {
                // The form can be tearing down between the check and the post. Release the latch
                // so a later event is not suppressed by a post that never landed.
                System.Threading.Interlocked.Exchange(ref _attentionRefreshPending, 0);
            }
        }

        /// <summary>
        /// 1 while an attention repaint is already queued. See <see cref="OnAgentAttentionChanged"/>.
        /// </summary>
        private int _attentionRefreshPending;

        /// <summary>
        /// Colours each terminal pane's header and tab by what its agent needs from the Owner (task
        /// 51a8a17b). UI thread. In-memory only (the attention snapshot and the open panes), so it is
        /// cheap enough to run on every attention change; the matching rules are
        /// <see cref="Services.PaneAttention.Assign"/>.
        /// </summary>
        private void RefreshPaneAttention()
        {
            try
            {
                var broker = _mcpServer?.Broker;
                if (broker?.AgentAttention == null || _dockPanel == null) return;

                var docs = new Dictionary<string, TerminalDocument>(StringComparer.Ordinal);
                var panes = new List<Services.PaneAttention.PaneInfo>();

                // Contents, not Documents: Documents leaves out a floated terminal (pipeline Run 1).
                foreach (var doc in _dockPanel.Contents.OfType<TerminalDocument>())
                {
                    if (doc == null || doc.IsDisposed) continue;
                    string id = doc.InstanceId.ToString();
                    docs[id] = doc;

                    // The rule ClaudeProfilePaneLookup.Match uses: the confirmed name, and the tab
                    // title only while the pane has none.
                    string name = string.IsNullOrEmpty(doc.OriginalAgentName) ? doc.CustomTitle : doc.OriginalAgentName;
                    panes.Add(new Services.PaneAttention.PaneInfo
                    {
                        PaneId = id,
                        SessionId = doc.CurrentClaudeSessionId,
                        AgentName = name,
                        // The cards' rule (AttentionTeamResolver.IsHelperPane): launched as a helper,
                        // or its helper link still names the agent it runs.
                        IsHelper = doc.LaunchedAsHelper
                            || (!string.IsNullOrEmpty(doc.HelperLinkName)
                                && string.Equals(doc.HelperLinkName, name, StringComparison.OrdinalIgnoreCase)),
                        IsLive = doc.HasActiveLaunch,
                    });
                }

                foreach (var kv in Services.PaneAttention.Assign(panes, broker.AgentAttention.Snapshot()))
                {
                    if (docs.TryGetValue(kv.Key, out var doc)) doc.SetPaneAttention(kv.Value);
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Info("PaneAttention", $"Refresh failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Startup crash recovery: indexes every registered project's session transcripts that
        /// the session-memory index has not seen yet (files idle for 2+ minutes; already-indexed
        /// sessions are skipped by <c>IsSessionIndexed</c>).
        /// Called on a background task from <c>InitializeMcpServerAndChatPanel</c> so that one
        /// large transcript cannot hold up the services started after it. Concurrent writers are
        /// already expected: the REST API is live throughout, and each file's write goes through
        /// <c>SqliteWriteGate</c>. Never throws; failures are logged as before.
        /// </summary>
        // Set once MT is really closing (OnFormClosing, after the exit confirmation); read by the background
        // crash-recovery indexing (review of PR #105).
        private volatile bool _crashRecoveryStop;

        private void RunCrashRecoveryIndexing()
        {
            try
            {
                var sessionMemDb = _mcpServer?.Broker?.SessionMemoryDb;
                var projects = _mcpServer?.Broker?.ProjectService?.GetAllRegisteredProjects();
                if (sessionMemDb == null || projects == null) return;

                // a5ac5f71: this loop runs AFTER the REST server is live, so its write
                // burst overlaps incoming API writes — the prime startup-contention window.
                // The markers bound that window in the WriteContention log stream.
                var recoverySw = System.Diagnostics.Stopwatch.StartNew();
                Services.WriteContentionDiagnostics.MarkPhase("Crash-recovery session indexing started in background (REST API is already accepting requests)");
                foreach (var project in projects)
                {
                    // MT is closing (set in OnFormClosing after the exit confirmation): stop. The indexer checks
                    // the same flag per file and per chunk, so a large transcript cannot hold up the close.
                    if (_crashRecoveryStop) return;

                    if (!string.IsNullOrEmpty(project.Path))
                        sessionMemDb.IndexProjectSessions(project.Path, () => _crashRecoveryStop);
                }

                Services.WriteContentionDiagnostics.MarkPhase($"Crash-recovery session indexing finished in {recoverySw.ElapsedMilliseconds}ms");
            }
            catch (Exception crEx)
            {
                _debugLogService?.Error("MainForm", $"Session memory crash recovery failed: {crEx.Message}");
                if (Services.WriteContentionDiagnostics.IsBusyException(crEx))
                {
                    Services.WriteContentionDiagnostics.LogBusy("MainForm.CrashRecovery", crEx.Message);
                }
            }
        }

        /// <summary>
        /// Builds and starts the poller that feeds observed tool activity into the attention
        /// rail (task edcdcdd5). Must run AFTER <c>_mcpServer.StartAsync()</c>: the REST host is
        /// what assigns <c>Broker.ActivityFeedService</c>, and constructing this earlier is exactly
        /// the bug that shipped first — a null-guard that logged "Not started" on every launch.
        /// </summary>
        private void StartAgentActivityWatcher()
        {
            try
            {
                if (_agentActivityWatcher != null) return;

                var broker = _mcpServer?.Broker;
                if (broker?.ActivityFeedService == null || broker.AgentAttention == null)
                {
                    _debugLogService?.Warning(
                        "AgentActivityWatcher",
                        "Not started: ActivityFeedService or AgentAttention unavailable AFTER StartAsync. "
                        + "The attention rail will show blocks that never clear.");
                    return;
                }

                // Start() arms its timer even when the first watermark read fails and retries on
                // every tick, so holding the instance here cannot strand a dead watcher behind the
                // idempotence guard above (pipeline run 1, adversary finding).
                var watcher = new MCPServer.Services.AgentActivityWatcher(
                    broker.ActivityFeedService,
                    broker.AgentAttention,
                    msg => _debugLogService?.Info("AgentActivityWatcher", msg),
                    ChatQuestionDetector.FindQuestionForSession);
                watcher.Start();
                _agentActivityWatcher = watcher;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("AgentActivityWatcher", $"Failed to start: {ex.Message}");
            }
        }

        /// <summary>
        /// Starts the sweep that turns a provably-dead terminal owner into a real disconnect
        /// (task d1151661 item 3). Without it, a terminal that crashed or was killed leaves the
        /// Terminals list but keeps its card on the Attention rail and its place in every other panel
        /// that only listens for <c>TerminalDisconnected</c>.
        /// </summary>
        private void StartTerminalLivenessReaper()
        {
            try
            {
                if (_terminalLivenessReaper != null) return;

                var broker = _mcpServer?.Broker;
                if (broker == null)
                {
                    _debugLogService?.Warning("TerminalLivenessReaper", "Not started: broker unavailable.");
                    return;
                }

                var reaper = new MCPServer.Services.TerminalLivenessReaper(
                    broker.ReapDeadOwnerTerminals,
                    msg => _debugLogService?.Info("TerminalLivenessReaper", msg));
                reaper.Start();
                _terminalLivenessReaper = reaper;

                // GET /api/health asks this instance whether it is running before advertising
                // ca-embedded-v1 (ticket 9a731cda item 2); a disabled reaper answers false.
                broker.LivenessReaper = reaper;
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalLivenessReaper", $"Failed to start: {ex.Message}");
            }
        }

        /// <summary>
        /// The shared placeholder name every restored/anonymous terminal carries until its agent
        /// registers a real one. Not an identity: the broker itself skips profile creation for it.
        /// </summary>
        private static bool IsUnassignedSentinel(string name)
            => string.Equals(name, "Unassigned", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A terminal went away; its attention card goes with it (task edcdcdd5).
        /// </summary>
        /// <remarks>
        /// Keyed by agent name because that is what the broker knows about a terminal. The service
        /// is thread-safe and the panel repaint is marshalled by <see cref="OnAgentAttentionChanged"/>,
        /// so this can run on whatever thread the broker raises the event from.
        /// </remarks>
        private void OnMcpTerminalDisconnectedForAttention(object sender, TerminalInfo e)
        {
            try
            {
                if (e == null || IsTemporaryAgent(e.Name) || IsUnassignedSentinel(e.Name)) return;

                // The event is per ROW but the eviction is per NAME. If another live terminal still
                // carries this name, its cards are not this row's to delete (task d1151661 pipeline
                // Run 3, adversary M1: a reaped or closed Diana evicted a relaunched live Diana's card).
                var broker = _mcpServer?.Broker;
                if (broker == null || broker.IsAgentNameHeldByLiveTerminal(e.Name)) return;

                broker.AgentAttention?.NoteTerminalGone(e.Name);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("AttentionPanel", $"Card removal on disconnect failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Rebuilds the attention panel's cards from observed state plus board claims
        /// (task 2289bb8a item 5).
        /// </summary>
        /// <remarks>
        /// Known limitation, deliberately not hidden: this runs when ATTENTION changes, so a
        /// ticket claim's rendered age only advances when something else about the session does.
        /// The card still says how old the claim was when last read, which is the honest half —
        /// what it will not do is silently refresh a stale claim into looking current.
        /// </remarks>
        private void RefreshAttentionPanel()
        {
            if (_attentionPanel == null || _attentionPanel.IsDisposed) return;

            var broker = _mcpServer?.Broker;
            if (broker == null) return;

            try
            {
                var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // Name -> docId for the LIVE terminals only (task 85af4635, pipeline run 1).
                // Built from the loop that was already running for colours, so it costs nothing.
                var liveDocIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in broker.GetTerminals())
                {
                    if (t?.Name == null) continue;
                    if (!colors.ContainsKey(t.Name)) colors[t.Name] = t.Color;
                    if (!string.IsNullOrWhiteSpace(t.DocId) && !liveDocIds.ContainsKey(t.Name))
                    {
                        liveDocIds[t.Name] = t.DocId;
                    }
                }

                // Project id -> display name, so a claimed task can name the project it belongs to.
                // Built once per refresh rather than per agent: the registry read is the expensive
                // half and every agent would otherwise repeat it.
                Dictionary<string, string> projectNames;
                try
                {
                    projectNames = Services.WorkingOnProject.NameIndex(broker.GetProjectsList()?.Select(p => (p?.Id, p?.Name)));
                }
                catch (Exception projEx)
                {
                    // A registry hiccup costs the project LINE, not the rail: an empty index, so the
                    // cards still render, just without a project name.
                    _debugLogService?.Info("AttentionPanel", $"Project name lookup failed: {projEx.Message}");
                    projectNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                var claims = new Dictionary<string, AttentionPanel.AttentionTicketClaim>(StringComparer.OrdinalIgnoreCase);

                // Fallback project per agent, for the many terminals that never block and so never
                // receive the notification that is the ONLY writer of entry.Project (task 42052f0c).
                var agentProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // One snapshot for both the claims loop and the active-task projects below.
                var allTasks = broker.GetTasks();
                foreach (var task in allTasks)
                {
                    if (task == null || string.IsNullOrWhiteSpace(task.Assignee)) continue;
                    if (!string.Equals(task.Status, "in_progress", StringComparison.OrdinalIgnoreCase)) continue;

                    if (claims.TryGetValue(task.Assignee, out var existing) && existing.UpdatedAtUtc >= task.UpdatedAt)
                    {
                        continue;
                    }

                    claims[task.Assignee] = new AttentionPanel.AttentionTicketClaim
                    {
                        TaskId = task.Id,
                        ItemLabel = DescribeChecklistPosition(task),
                        UpdatedAtUtc = task.UpdatedAt,
                    };

                    // Same winner as the claim above (newest in-progress task), so the project line
                    // and the ticket chip can never describe two different tickets.
                    if (task.ProjectId != null && projectNames.TryGetValue(task.ProjectId, out var pname))
                    {
                        agentProjects[task.Assignee] = pname;
                    }
                    else
                    {
                        // The claim moved to a task whose project cannot be named. Drop any name
                        // carried over from the PREVIOUS winner rather than leaving it attached to
                        // a ticket it no longer describes.
                        agentProjects.Remove(task.Assignee);
                    }
                }

                var snapshot = broker.AgentAttention.Snapshot();

                // Usage stats per agent, for the cards' context fill and the header's account quota
                // (task 85af4635). Read here rather than inside the projector so the projector stays
                // pure — it takes prepared inputs and touches no disk, which is what lets the whole
                // projection be tested without a running app.
                //
                // EXACT PATH ONLY — never the name-only glob. Measured on a live machine (run 1
                // debugger): ReadFor(name) with no docId does a Directory.GetFiles over the whole
                // of %TEMP% (86,881 entries there) and parses every match — 48 ms per agent, 344 ms
                // per refresh with 7 agents. RefreshAttentionPanel is BeginInvoke'd once per
                // activity row with no coalescing, and AgentActivityWatcher drains up to 200 rows
                // every 2s, so that is ~68 SECONDS of frozen UI on one batch. This method was pure
                // in-memory work before usage stats were added, which is exactly why the
                // un-coalesced fan-out had never cost anything.
                //
                // Restricting to live terminals is also what makes the number TRUE. The glob adopts
                // the newest file matching a name whatever its age; the same probe found readings
                // 40 and 58 DAYS old being returned as available, with real percentages, for agents
                // whose current run had written nothing. An agent with no live terminal now gets no
                // reading and the card shows "--%", which is the honest answer.
                var agentStats = new Dictionary<string, Services.TerminalUsageStats>(
                    StringComparer.OrdinalIgnoreCase);
                Services.TerminalUsageStats accountQuota = null;
                var statsReader = new Services.StatusLineStatsReader();

                // Belt and braces behind the docId: a file written before this process started
                // cannot describe a terminal running inside it. Mirrors TerminalDocument's
                // _launchedAtMs floor (task 1ba59334), which exists for this same failure.
                long processStartMs = new DateTimeOffset(
                    System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();

                foreach (var entry in snapshot)
                {
                    string agent = entry?.AgentName;
                    if (string.IsNullOrWhiteSpace(agent) || agentStats.ContainsKey(agent)) continue;
                    if (!liveDocIds.TryGetValue(agent, out string docId)) continue;

                    // Scoped INSIDE the loop: wrapping the whole loop let one bad agent silently
                    // cost every agent after it, as an order-dependent subset nobody could see.
                    try
                    {
                        agentStats[agent] = statsReader.ReadFor(agent, docId, processStartMs);
                    }
                    catch (Exception statsEx)
                    {
                        _debugLogService?.Info(
                            "AttentionPanel", $"Usage stats read failed for '{agent}': {statsEx.Message}");
                    }
                }

                // ONE read for the whole account, not one per agent. The 5h/7d numbers live in a
                // single shared file; reading them through ReadFor meant N parses of that same file
                // with all but one result discarded — and worse, it returned early when a
                // terminal's own file was missing, so an account-scoped number was suppressed by
                // the absence of something unrelated to it.
                try
                {
                    accountQuota = statsReader.ReadAccountQuota();
                }
                catch (Exception quotaEx)
                {
                    _debugLogService?.Info("AttentionPanel", $"Account quota read failed: {quotaEx.Message}");
                }

                // What each pane's header shows, so the card names the same project and the same
                // "working on" marker as the agent's own terminal (task 19a26090). Read from the
                // header's last render rather than recomputed: two computations are two chances to
                // disagree, which is the defect this ticket was opened for.
                var paneProjects = new Dictionary<string, AttentionPanel.AttentionPaneProject>(StringComparer.OrdinalIgnoreCase);
                // Launched panes first: PaneAgentName falls back to the displayed title, and an
                // unlaunched pane restored with an agent's old title must not claim that agent's
                // card ahead of the pane the agent is actually running in (pipeline Run 1, debugger).
                // Running first, then panes with a launched identity: an exited pane keeps its
                // OriginalAgentName, so "has a name" alone is not "is running" (Run 2, debugger LOW).
                var panesLaunchedFirst = _gridManager.GetAllTerminalDocuments()
                    .OrderBy(d => d.IsTerminalStarted ? 0 : 1)
                    .ThenBy(d => string.IsNullOrEmpty(d.OriginalAgentName) ? 1 : 0);
                foreach (var doc in panesLaunchedFirst)
                {
                    string agent = doc.PaneAgentName;
                    if (string.IsNullOrWhiteSpace(agent) || string.IsNullOrWhiteSpace(doc.HeaderProjectName)) continue;
                    if (TerminalRegistrationBinder.IsUnassigned(agent) || paneProjects.ContainsKey(agent)) continue;
                    paneProjects[agent] = new AttentionPanel.AttentionPaneProject
                    {
                        Project = doc.HeaderProjectName,
                        WorkingOn = doc.HeaderWorkingOnProject,
                    };
                }

                // Agents with no pane (e.g. ClarionAssistant tabs) still get a marker from their
                // active task, compared against whatever project their card ends up showing.
                var activeTaskProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in snapshot)
                {
                    string agent = entry?.AgentName;
                    if (string.IsNullOrWhiteSpace(agent) || paneProjects.ContainsKey(agent) || activeTaskProjects.ContainsKey(agent)) continue;
                    string activeProject = Services.WorkingOnProject.ActiveTaskProjectName(allTasks, agent, projectNames, out _);
                    if (activeProject != null) activeTaskProjects[agent] = activeProject;
                }

                // Team roles for the By team order (task d71bb221): PM from the tab's own role, helper
                // and its PM from the pane link. Same launched-first pane order as paneProjects, so a
                // stale restored pane cannot claim a running agent's role.
                StampHelperLinks();
                var teamLinks = AttentionPanel.AttentionTeamResolver.Resolve(
                    panesLaunchedFirst.Select(d => new AttentionPanel.AttentionPaneTeamFacts
                    {
                        PaneKey = d.PaneKey,
                        AgentName = TerminalRegistrationBinder.IsUnassigned(d.PaneAgentName) ? null : d.PaneAgentName,
                        DisplayedAsPm = d.DisplayedRole == MultiTerminal.Terminal.TerminalRole.ProjectManager,
                        LaunchedAsHelper = d.LaunchedAsHelper,
                        LinkHelperName = d.HelperLinkName,
                        LinkSpawnerPaneKey = d.HelperLinkSpawnerPaneKey,
                        LinkSpawnerName = d.HelperLinkSpawnerName,
                    }));

                var cards = AttentionPanel.AttentionCardProjector.Project(
                    snapshot, colors, claims, DateTime.UtcNow, agentProjects, agentStats, paneProjects, activeTaskProjects, teamLinks);

                // The account reading is offered ALONGSIDE the per-terminal copies rather than
                // instead of them: From() already ranks a shared-source reading above a
                // per-terminal one, so the authoritative file wins when it is usable and the
                // existing fallback still applies when it is not. No new precedence to get wrong.
                var quotaCandidates = new List<Services.TerminalUsageStats>(agentStats.Values);
                if (accountQuota != null) quotaCandidates.Add(accountQuota);

                _attentionPanel.SetSessions(
                    cards, AttentionPanel.AttentionQuota.From(quotaCandidates),
                    AttentionPanel.AttentionTeamLayout.Build(cards));
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("AttentionPanel", $"RefreshAttentionPanel failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Stamps each spawned helper pane with the stable key of the pane that spawned it
        /// (task d71bb221), so the Attention rail can group it under its PM and the link survives a
        /// restart.
        /// </summary>
        /// <remarks>
        /// The spawner comes from <c>SpawnedPaneRegistry</c>, which records only a NONCE-PROVEN
        /// spawner pane — never the name the caller typed into <c>spawn_helper</c>. A helper with no
        /// proven spawner (the phone app, an old MCP server) is stamped with no spawner key, and the
        /// rail files it under "PM unknown" rather than guessing. Re-checked on every call while the
        /// key is missing, so a proof that lands after the pane registers still upgrades the link.
        /// Done here rather than at spawn time so the spawn path is untouched.
        /// </remarks>
        private void StampHelperLinks()
        {
            try
            {
                var panes = _gridManager?.GetAllTerminalDocuments();
                if (panes == null || panes.Count == 0) return;
                var registry = _mcpServer?.SpawnService?.Panes;

                foreach (var doc in panes)
                {
                    if (!doc.LaunchedAsHelper) continue;
                    string agent = doc.PaneAgentName;
                    if (string.IsNullOrWhiteSpace(agent) || TerminalRegistrationBinder.IsUnassigned(agent)) continue;

                    bool sameAgent = string.Equals(doc.HelperLinkName, agent, StringComparison.OrdinalIgnoreCase);
                    if (sameAgent && doc.HelperLinkSpawnerPaneKey != null) continue;

                    var (spawnerDocId, spawnerNameAtSpawn) = registry?.SpawnerFor(doc.DocId) ?? (null, null);
                    var matches = spawnerDocId == null
                        ? new List<TerminalDocument>()
                        : panes.Where(p => !ReferenceEquals(p, doc)
                                           && string.Equals(p.DocId, spawnerDocId, StringComparison.Ordinal)).ToList();

                    // Exactly one pane, still running the agent the registry recorded AT SPAWN TIME:
                    // its key AND that name are the link (pipeline Run 1). The name is what lets the
                    // rail notice later that the pane has been reused for somebody else. This stamp
                    // is lazy, so the spawner may already have left its pane; a pane now running
                    // anyone else (or nobody) stamps an unproven link instead of attributing the
                    // helper to the newcomer, and that is retried on the next call because its key
                    // is still missing. The unproven link keeps the name recorded at spawn time, so
                    // the rail can still say "Helpers of <name>" if the pane never comes back
                    // (pipeline Run 2: dropping it left the helper "PM unknown" for good after a
                    // restart, since a restored pane is not LaunchedAsHelper and is never re-stamped).
                    var spawner = matches.Count == 1 ? matches[0] : null;
                    string spawnerName = spawner?.PaneAgentName;
                    bool stillTheSpawner = spawnerNameAtSpawn != null
                        && !string.IsNullOrWhiteSpace(spawnerName)
                        && !TerminalRegistrationBinder.IsUnassigned(spawnerName)
                        && string.Equals(spawnerName, spawnerNameAtSpawn, StringComparison.OrdinalIgnoreCase);
                    if (!stillTheSpawner)
                    {
                        doc.SetHelperLink(agent, null, spawnerNameAtSpawn);
                    }
                    else
                    {
                        doc.SetHelperLink(agent, spawner.PaneKey, spawnerName);
                    }
                }
            }
            catch (Exception ex)
            {
                // Costs the grouping, never the rail.
                _debugLogService?.Info("AttentionPanel", $"Helper link stamp failed: {ex.Message}");
            }
        }

        /// <summary>
        /// "item 3 of 7" for the first checklist item that is not done, or a done summary.
        /// Null when the ticket has no checklist — the card then shows the ticket id alone rather
        /// than inventing a position within a plan that does not exist.
        /// </summary>
        private static string DescribeChecklistPosition(MultiTerminal.MCPServer.Models.KanbanTask task)
        {
            var items = task?.GetChecklist();
            if (items == null || items.Count == 0) return null;

            for (int i = 0; i < items.Count; i++)
            {
                if (!string.Equals(items[i]?.Status, "done", StringComparison.OrdinalIgnoreCase))
                {
                    return $"item {i + 1} of {items.Count}";
                }
            }

            return $"all {items.Count} done";
        }

        private void WireAttentionPanel()
        {
            if (_attentionPanel == null) return;

            _attentionPanel.FocusSessionRequested += (s, sessionId) =>
            {
                // Echo the click back only if a terminal was actually focused. The view highlights
                // optimistically the instant a card is clicked; confirming unconditionally would
                // leave that optimistic mark standing for a card whose terminal is gone, which is
                // the highlight claiming focus landed somewhere it did not (task 42052f0c).
                if (FocusTerminalForSession(sessionId)) _attentionPanel?.SetFocusedSession(sessionId);
                else _attentionPanel?.SetFocusedSession(null);
            };
            _attentionPanel.OpenTicketRequested += (s, taskId) => OpenTicketInTasksPanel(taskId);

            _attentionPanel.OrderChanged += (s, order) => _settings?.SetAttentionPanelOrder(order);
            _attentionPanel.AmbientChanged += (s, ambient) => _settings?.SetAttentionPanelAmbient(ambient);
            _attentionPanel.AlarmChanged += (s, alarm) => _settings?.SetAttentionPanelAlarm(alarm);

            // Ctrl+wheel zoom, saved like the chat panel's (task d71bb221) and restored by
            // ApplyAttentionPanelSettings below.
            _attentionPanel.ZoomChanged += (s, zoom) => _settings?.SetAttentionPanelZoom(zoom);

            // Covers the two RECREATE paths (GetContentFromPersistString, ToggleAttentionPanel),
            // which run long after LoadSettings and so must re-push the stored preferences
            // themselves. On the CONSTRUCTION path this is a deliberate no-op — see
            // ApplyAttentionPanelSettings.
            ApplyAttentionPanelSettings();
        }

        /// <summary>
        /// Pushes the stored Attention Rail preferences into the panel.
        /// </summary>
        /// <remarks>
        /// Separate from <see cref="WireAttentionPanel"/> because subscribing and loading have
        /// different timing requirements, and conflating them silently discarded every saved
        /// preference (task 42052f0c, pipeline run 1).
        /// <para>
        /// <c>WireAttentionPanel</c> is called from <c>InitializeDockPanel</c>, which the
        /// constructor runs BEFORE <c>LoadSettings</c> — and <c>LoadSettings</c> is where
        /// <c>_settings</c> is first assigned. So the loads read a null <c>_settings</c>, the
        /// <c>?? "default"</c> fallbacks fired every launch, and the rail always came up on the
        /// defaults. The saves worked, which is what made it invisible: a preference appeared to
        /// take, then reverted on next start with nothing failing. <c>order</c> had this defect
        /// before this ticket; the ticket copied the shape twice more, which is how it was caught.
        /// </para>
        /// <para>
        /// The null guard is what makes calling this from <c>WireAttentionPanel</c> safe on the
        /// construction path: it returns rather than pushing wrong defaults, and
        /// <c>LoadSettings</c> calls it again a moment later with real values. Pushing early would
        /// be harmless but dishonest — it would look like the preferences had been applied.
        /// </para>
        /// </remarks>
        private void ApplyAttentionPanelSettings()
        {
            if (_attentionPanel == null || _settings == null) return;

            _attentionPanel.SetOrder(_settings.GetAttentionPanelOrder());
            _attentionPanel.SetAmbient(_settings.GetAttentionPanelAmbient());
            _attentionPanel.SetAlarm(_settings.GetAttentionPanelAlarm());

            // Held as a pending value and applied once the WebView2 initialises, like ChatPanel.
            _attentionPanel.SetZoomFactor(_settings.GetAttentionPanelZoom());
        }

        /// <summary>
        /// Brings the terminal for a session to the front, including from a hidden tab
        /// (task 2289bb8a item 6).
        /// </summary>
        /// <remarks>
        /// Pulling a document out from behind other tabs is exactly what <c>Activate()</c> already
        /// does for docked content, so this reuses the established
        /// <c>Activate(); FocusTerminal();</c> idiom rather than reaching into the tab strip.
        /// <para>
        /// The panel sends a session key. Terminals are matched by agent name, and the key IS the
        /// agent name for any session MultiTerminal has not seen a notification from — so both are
        /// tried, in that order.
        /// </para>
        /// </remarks>
        /// <returns>
        /// <c>true</c> when a terminal was found and focused. Callers use this to avoid asserting a
        /// focus change that did not happen (task 42052f0c, pipeline run 1).
        /// </returns>
        private bool FocusTerminalForSession(string sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return false;

            string agentName = _mcpServer?.Broker?.AgentAttention?.Get(sessionKey)?.AgentName;
            if (string.IsNullOrWhiteSpace(agentName)) agentName = sessionKey;

            var candidates = _gridManager.GetAllTerminalDocuments()
                .Where(d => string.Equals(d.CustomTitle, agentName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // A LIVE terminal beats one still showing the start screen. Task edcdcdd5 item 7 gives
            // a terminal its title at PRE-registration, before the process launches, so for a
            // window two documents can carry the same title: the not-yet-launched one and the real
            // terminal. The previous FirstOrDefault took whichever the collection happened to yield
            // first, which is how clicking a newly created agent's card focused the Home tab
            // instead (Owner's live pass 2026-09-03). The start screen is chosen only when it is
            // the ONLY candidate — that case is still a real terminal, just not booted yet.
            var doc = candidates.FirstOrDefault(d => !d.IsStartScreenVisible) ?? candidates.FirstOrDefault();

            if (candidates.Count > 1)
            {
                // Kept as a Trace rather than removed with the bug: the duplicate-title window is a
                // consequence of pre-registration, so it can widen again if that timing changes,
                // and the symptom (focus lands on the wrong terminal) is silent.
                _debugLogService?.Trace(
                    "AttentionPanel",
                    $"Ambiguous focus target for agent '{agentName}': {candidates.Count} documents share the title " +
                    $"[{string.Join(", ", candidates.Select(c => "startScreen=" + c.IsStartScreenVisible))}]; " +
                    $"chose startScreen={doc?.IsStartScreenVisible}.");
            }

            if (doc == null)
            {
                _debugLogService?.Trace("AttentionPanel", $"No terminal found for session '{sessionKey}' (agent '{agentName}')");
                return false;
            }

            // Surface, not Activate: the pane may be in a minimised floating window (GH #74).
            GridLayoutManager.Surface(doc);
            doc.FocusTerminal();
            _lastActiveTerminal = doc;
            return true;
        }

        /// <summary>
        /// Tells the Attention Rail which session has focus when focus changed OUTSIDE the rail.
        /// </summary>
        /// <remarks>
        /// This is the caller the rail's focus contract always described and never had. Both
        /// <c>SetFocusedSession</c>'s own remarks and the view's optimistic-highlight comment
        /// claimed the host corrected the highlight when the owner switched terminals by clicking a
        /// TAB — but the only call site was the echo inside <c>FocusSessionRequested</c>, which
        /// merely repeated the id the view had just set itself. The highlight was therefore click
        /// history wearing the label of focus, and it was wrong in exactly the case it was
        /// documented to handle (task 42052f0c, pipeline run 1).
        /// <para>
        /// Resolution mirrors <see cref="FocusTerminalForSession"/> in reverse: the panel keys cards
        /// by session id where one is known, and by agent name otherwise, so this prefers the
        /// observed session id and falls back to the terminal's own name. A non-terminal document
        /// clears the highlight rather than leaving it stale — no agent terminal has focus, and
        /// saying nothing would let the previous card keep claiming it.
        /// </para>
        /// </remarks>
        private void SyncAttentionPanelFocus(TerminalDocument activeDoc)
        {
            if (_attentionPanel == null) return;

            string agentName = activeDoc?.CustomTitle;
            if (string.IsNullOrWhiteSpace(agentName))
            {
                _attentionPanel.SetFocusedSession(null);
                return;
            }

            string sessionId = _mcpServer?.Broker?.AgentAttention?.GetByAgent(agentName)?.SessionId;
            _attentionPanel.SetFocusedSession(string.IsNullOrWhiteSpace(sessionId) ? agentName : sessionId);
        }

        /// <summary>
        /// Reveals the Tasks panel and selects a ticket in it, read-only (task 2289bb8a item 7).
        /// </summary>
        /// <remarks>
        /// Reuses the route ticket <c>f5744489</c> built: the board HUD binds to the SELECTED card,
        /// and its board mode is read-only — <c>HandleSetTaskActive</c> refuses as its first
        /// statement. So opening a colleague's ticket to read it cannot claim or re-activate it.
        /// <para>
        /// Deliberately does NOT touch the focused terminal. The owner clicked a ticket id to read
        /// something, not to switch which agent they were watching.
        /// </para>
        /// </remarks>
        private void OpenTicketInTasksPanel(string taskId)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return;

            if (_tasksPanel == null || _tasksPanel.IsDisposed)
            {
                _tasksPanel = new TasksPanelDocument();
                _tasksPanel.SetDebugLogService(_debugLogService);
                if (_mcpServer?.Broker != null)
                {
                    _tasksPanel.Initialize(_mcpServer.Broker, _mcpServer.Broker.ActivityService, _settings);
                    WireTasksPanelEvents(_tasksPanel);
                }

                _tasksPanel.ApplyTheme(_currentTheme.IsDark);
            }

            if (!_tasksPanel.Visible)
            {
                _tasksPanel.Show(_dockPanel, GetSavedDockState("TasksPanel", DockState.DockBottom));
                _tasksPanel.ApplyTheme(_currentTheme.IsDark);
            }

            _tasksPanel.Activate();
            _tasksPanel.SetSelectedTask(taskId);
        }

        private void ToggleAttentionPanel()
        {
            // Recreate panel if it was disposed (user closed it with the X button)
            if (_attentionPanel == null || _attentionPanel.IsDisposed)
            {
                _attentionPanel = new AttentionPanel.AttentionPanelDocument();
                WireAttentionPanel();
                _attentionPanel.ApplyTheme(_currentTheme.IsDark);
                _attentionPanel.Show(_dockPanel, GetSavedDockState("AttentionPanel", DockState.DockLeft));
                return;
            }

            if (_attentionPanel.Visible)
            {
                _attentionPanel.Hide();
            }
            else
            {
                _attentionPanel.Show(_dockPanel, GetReopenDockState(_attentionPanel, "AttentionPanel", DockState.DockLeft));
                _attentionPanel.ApplyTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleProfilePanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_profilePanel == null || _profilePanel.IsDisposed)
            {
                _profilePanel = new ProfilePanel.ProfilePanelDocument();
                if (_mcpServer?.Broker != null)
                {
                    _profilePanel.SetMessageBroker(_mcpServer.Broker);
                }
                _profilePanel.SetTheme(_currentTheme.IsDark);
                _profilePanel.Show(_dockPanel, GetSavedDockState("ProfilePanel", DockState.DockRight));
                return;
            }

            if (_profilePanel.Visible)
            {
                _profilePanel.Hide();
            }
            else
            {
                _profilePanel.Show(_dockPanel, GetSavedDockState("ProfilePanel", DockState.DockRight));
                _profilePanel.SetTheme(_currentTheme.IsDark);
            }
        }

        private void ToggleDebugPanel()
        {
            // Recreate panel if it was disposed (user closed it with X button)
            if (_debugPanel == null || _debugPanel.IsDisposed)
            {
                _debugPanel = new DebugPanel();
                _debugPanel.Initialize(_debugLogService);
                _debugPanel.Show(_dockPanel, GetSavedDockState("DebugPanel", DockState.DockBottom));
                return;
            }

            if (_debugPanel.Visible)
            {
                _debugPanel.Hide();
            }
            else
            {
                _debugPanel.Show(_dockPanel, GetSavedDockState("DebugPanel", DockState.DockBottom));
            }
        }

        private void ToggleHud()
        {
            var doc = _lastActiveTerminal ?? ActiveTerminalPane();
            doc?.ToggleHud();
        }


        /// <summary>
        /// Resolves <c>_currentProject</c> from the last active terminal's folder (else the last
        /// directory), auto-registering a discovered project. It was RefreshProjectPanel until the
        /// Project pane was retired (ticket e20e2ce0); the pane was only one of its effects.
        /// </summary>
        private void RefreshCurrentProject([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            _debugLogService?.Trace("RefreshCurrentProject", $"Called by: {caller}");
            string workingDir = _lastActiveTerminal?.GetWorkingDirectory() ?? _settings?.GetLastDirectory();

            if (!string.IsNullOrEmpty(workingDir))
            {
                // Check for project in this directory
                var project = _projectService?.DiscoverProject(workingDir);
                if (project != null)
                {
                    // Auto-register if not already registered (skipped when its id belongs to another folder)
                    if (!_projectService.IsProjectRegistered(workingDir))
                    {
                        _projectService.AutoRegisterDiscoveredProject(workingDir, project);
                    }

                    // A project deleted in MT is not current, though its folder still holds project.json (GitHub #102).
                    _currentProject = _projectService.IsDeletedProject(project.Id) ? null : project;
                    return;
                }
            }

            _currentProject = null;
        }

        private TerminalDocument FindEmptyTerminal()
        {
            // Look for a terminal that hasn't had any commands typed
            // For simplicity, we'll just return null and always create a new one
            // In a more sophisticated implementation, you could track terminal state
            return null;
        }

        private TerminalDocument AddNewTerminalForProject()
        {
            var doc = new TerminalDocument();
            doc.Terminal.SetDebugLogService(_debugLogService);
            doc.SetDebugLogService(_debugLogService); // Enable status bar logging
            doc.SetTheme(_currentTheme);
            doc.SetMessageBroker(_mcpServer?.Broker); // Enable status bar updates
            doc.TerminalExited += OnTerminalExited;
            WirePaneLaunchRecording(doc);
            doc.Terminal.FontSizeChanged += OnTerminalFontSizeChanged;
            doc.AgentSplitRatioChanged += OnAgentSplitRatioChanged;
            doc.HudSplitRatioChanged += OnHudSplitRatioChanged;
            doc.StatusBarHeightChanged += OnStatusBarHeightChanged;
            doc.HudTabZoomChanged += OnHudTabZoomChanged;
            doc.Terminal.TerminalClicked += OnTerminalClicked;
            doc.SaveAsPromptRequested += OnSaveAsPromptRequested;
            doc.DirectoryChanged += OnTerminalDirectoryChanged;
            doc.ProjectFileChanged += OnProjectFileChanged;
            doc.ClaudeCodeDetected += OnClaudeCodeDetected;
            doc.TaskDropped += OnTaskDroppedOnTerminal;

            // Wire up "Launch as..." context menu support
            doc.GetAvailableIdentities = () => GetAvailableIdentities().ToArray();
            doc.LaunchAsIdentityRequested += OnLaunchAsIdentityRequested;
            WireStartScreenEvents(doc);

            // Show as tab
            doc.Show(_dockPanel, DockState.Document);

            // Pre-register with MessageBroker so the terminal is routable immediately, and start it
            StartPlainShell(doc, _settings?.GetLastDirectory(), () => PreRegisterTerminal(doc.DocId, doc.LaunchNonce));

            // Apply font size and saved split ratios
            float terminalFontSize = _settings?.GetTerminalFontSize() ?? 10f;
            doc.SetFontSize(terminalFontSize);
            if (_settings != null)
            {
                doc.ApplyAgentSplitRatio(_settings.GetAgentPanelSplitRatio());
                doc.ApplyHudSplitRatio(_settings.GetHudSplitRatio());
                ApplySavedHudTabZooms(doc);
                doc.ApplyStatusBarHeight(_settings.GetStatusBarHeight());
            }

            return doc;
        }

        private void OnSaveAsPromptRequested(object sender, SavePromptRequestEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.SelectedText))
            {
                ShowSavePromptDialog(promptText: e.SelectedText);
            }
        }

        private void ShowSavePromptDialog(string promptText = null, Prompt existingPrompt = null, string defaultCategory = null)
        {
            string workingDir = _lastActiveTerminal?.GetWorkingDirectory() ?? _settings?.GetLastDirectory();
            string projectName = _currentProject?.Name
                ?? (string.IsNullOrEmpty(workingDir) ? "Current Directory" : Path.GetFileName(workingDir));

            var categories = _promptService.GetCategories(workingDir);

            using (var dialog = new SavePromptDialog(categories, projectName, _currentTheme))
            {
                if (existingPrompt != null)
                {
                    // Edit mode
                    dialog.IsEditMode = true;
                    dialog.SelectedCategory = existingPrompt.Category;
                    dialog.Description = existingPrompt.Description;
                    dialog.PromptText = existingPrompt.Text;
                    dialog.SetIsGlobal(existingPrompt.IsGlobal);
                    dialog.AllowPromptEdit = true;
                }
                else if (!string.IsNullOrEmpty(promptText))
                {
                    // Save selected text
                    dialog.PromptText = promptText;
                    dialog.AllowPromptEdit = false;
                    if (!string.IsNullOrEmpty(defaultCategory))
                    {
                        dialog.SelectedCategory = defaultCategory;
                    }
                }
                else
                {
                    // New prompt from scratch
                    dialog.AllowPromptEdit = true;
                    if (!string.IsNullOrEmpty(defaultCategory))
                    {
                        dialog.SelectedCategory = defaultCategory;
                    }
                }

                if (dialog.ShowDialog(DialogOwner()) == DialogResult.OK)
                {
                    var prompt = existingPrompt ?? new Prompt();
                    prompt.Category = dialog.Category;
                    prompt.Description = dialog.Description;
                    prompt.Text = dialog.PromptText;
                    prompt.IsGlobal = dialog.IsGlobal;

                    _promptService.SavePrompt(prompt, workingDir);
                }
            }
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _oracleDigestTimer?.Stop();
                _oracleDigestTimer?.Dispose();
                _idleSubagentTimer?.Stop();
                _idleSubagentTimer?.Dispose();
                _oracleService?.Dispose();
                _projectService?.Dispose();

                _messageQueueTimer?.Stop();
                _messageQueueTimer?.Dispose();
                _sessionSyncTimer?.Stop();
                _sessionSyncTimer?.Dispose();
                _speech?.Dispose();
                _teamWatcher?.Dispose();
                _codeGraphWatcher?.Dispose();
                // Before the project DB it reads and writes (task 92eeeb47).
                _gitHubWatch?.Dispose();
                // Before the DB it reads (task edcdcdd5).
                _agentActivityWatcher?.Dispose();
                // Before the broker state and profile DB its sweep writes (task d1151661).
                _terminalLivenessReaper?.Dispose();
                // Dispose the coordinator after the watcher that uses it, before the DB it indexes.
                _mcpServer?.Broker?.CodeGraphIndexCoordinator?.Dispose();
                _sessionIndexingService?.Dispose();
                _chatTaskDatabase?.Dispose();
                _sharedProjectDatabase?.Dispose();
                _gatewayService?.Dispose();
                _debugLogService?.Dispose();
                // bb2b0104: each of these now owns its own multiterminal.db connection — dispose them.
                // CodeGraphDb is disposed after its watcher (_codeGraphWatcher) and coordinator above.
                _mcpServer?.Broker?.SessionMemoryDb?.Dispose();
                _mcpServer?.Broker?.KnowledgeDb?.Dispose();
                _mcpServer?.Broker?.CodeGraphDb?.Dispose();
                _mcpServer?.Broker?.BranchMetadata?.Dispose();
                _ownerProfileService?.Dispose();
                _sourceControlAccountService?.Dispose();
                // MCP server already stopped in OnFormClosing (fire-and-forget StopAsync).
                // Calling Dispose here would invoke StopAsync().GetAwaiter().GetResult()
                // a second time, risking a UI-thread deadlock. Skip it — the process is exiting.
                _mcpServer = null;
                // Gateway likewise already StopAsync'd in OnFormClosing; null it rather than
                // block the UI thread on DisposeAsync (same rationale as _mcpServer above).
                _remoteGateway = null;
                _gatewayRestartLock?.Dispose();
                _dockPanel?.Dispose();
                _dashboardHeader?.Dispose();
                _toolStrip?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
