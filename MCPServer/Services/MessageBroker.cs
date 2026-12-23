using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.Services;
using MultiTerminal.Services.Presence;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// Routes messages between terminals and maintains message queues.
    /// Supports SQLite persistence for reliable delivery with retry.
    /// </summary>
    public class MessageBroker : IDisposable, IRemoteModeSink, ITaskServiceHost, IProfileServiceHost, IGlossBackfillHost, IDeferredGatedWriteHost
    {
        private bool _isDisposed;

        private readonly ConcurrentDictionary<string, TerminalInfo> _terminals = new ConcurrentDictionary<string, TerminalInfo>();
        private readonly ConcurrentDictionary<string, BlockingCollection<Message>> _messageQueues = new ConcurrentDictionary<string, BlockingCollection<Message>>();
        private readonly List<Message> _messageHistory = new List<Message>();
        private readonly object _historyLock = new object();
        private const int MaxHistorySize = 1000;

        // Kanban task cache + CRUD + single write path were extracted to TaskService (ticket e7e89f4b).
        // The broker keeps its full public task surface as one-line delegations to this service and reaches
        // back in as the service's ITaskServiceHost (event raising, activity/inbox, project resolution,
        // worktree lifecycle). Constructed in the ctor after _taskDb + the worktree services exist.
        private readonly TaskService _taskService;

        // Team-member profile cache + CRUD + write path were extracted to ProfileService (ticket 86f3fd21,
        // the second broker region — validates the extraction template). The broker keeps its full public
        // profile surface as one-line delegations and reaches back in as the service's IProfileServiceHost
        // (event raising + IsTemporaryAgent). The terminal-registration region reaches the relocated
        // _profiles cache through the service's read accessors + the public write path (MutateProfile/
        // InsertProfile — persist-first since e1643ccc; no cache-only bypass remains).
        private readonly ProfileService _profileService;
        private readonly TaskDatabase _taskDb;
        private readonly MultiTerminal.Services.WorktreeManager _worktrees;
        private readonly MultiTerminal.Services.WorktreeAutoCommitService _autoCommit;
        private readonly MultiTerminal.Services.WorktreeMergeService _merge;

        // Per-task lock serializing the helper-branch INTEGRATION merge (run in the
        // canonical worktree at task-done) against activation-time worktree CREATION,
        // so a helper worktree can't be created/moved while the canonical branch is
        // mid-merge (per-agent isolation, task bab81a92). Prune-all is intentionally
        // NOT under this lock — it is guarded by WorktreePruneCoordinator plus the
        // activation-side status re-check (create is skipped once the task goes done).
        // Process-scoped; contention is rare (at most one create vs one teardown).
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _taskWorktreeLocks
            = new System.Collections.Concurrent.ConcurrentDictionary<string, object>();

        private static object TaskWorktreeLock(string taskId)
            => _taskWorktreeLocks.GetOrAdd(taskId ?? string.Empty, _ => new object());
        private readonly MultiTerminal.Services.WorktreeJanitorService _janitor;

        // Project storage
        private readonly ConcurrentDictionary<string, Project> _projects = new ConcurrentDictionary<string, Project>();
        private readonly ProjectDatabase _projectDb;
        public ProjectDatabase ProjectDatabase => _projectDb;

        // Team member profile storage: relocated to ProfileService (ticket 86f3fd21). See _profileService.

        // Office agent tracking (for Office Panel animation - not registered terminals)
        private readonly ConcurrentDictionary<string, OfficeAgentInfo> _officeAgents = new ConcurrentDictionary<string, OfficeAgentInfo>();

        // Elicitation relay: in-memory store for pending MCP elicitation requests
        private readonly ConcurrentDictionary<string, ElicitationRequest> _pendingElicitations = new ConcurrentDictionary<string, ElicitationRequest>();
        private readonly ConcurrentDictionary<string, ElicitationResponse> _elicitationResponses = new ConcurrentDictionary<string, ElicitationResponse>();

        // Remote mode: when true, hooks relay questions/elicitations to ClaudeRemote on phone.
        // Backed by SettingsService (key: remoteMode.enabled) so the flag survives MT restart.
        private const string SettingRemoteMode = "remoteMode.enabled";

        // Message queue persistence for reliable delivery
        private readonly MessageQueueDatabase _messageQueueDb;

        // HTTP client for the gateway notification forward (ForwardMessagePushAsync)
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        // Terminal colors for chat UI
        private readonly string[] _terminalColors = new[]
        {
            "#4A90D9", // Blue
            "#50B498", // Green
            "#E67E22", // Orange
            "#9B59B6", // Purple
            "#E74C3C", // Red
            "#1ABC9C", // Teal
            "#F39C12", // Yellow
            "#3498DB"  // Light Blue
        };
        private int _colorIndex = 0;

        /// <summary>
        /// Raised when a new message is sent.
        /// </summary>
        public event EventHandler<Message> MessageSent;

        /// <summary>
        /// Raised when a terminal registers.
        /// </summary>
        public event EventHandler<TerminalInfo> TerminalRegistered;

        /// <summary>
        /// Raised when a terminal disconnects.
        /// </summary>
        public event EventHandler<TerminalInfo> TerminalDisconnected;

        /// <summary>
        /// Raised when tasks are updated (created, claimed, or status changed).
        /// </summary>
        public event EventHandler<List<KanbanTask>> TasksUpdated;

        /// <summary>
        /// Raised when a task is claimed by a terminal (for toast notifications).
        /// </summary>
        public event EventHandler<TaskClaimedEventArgs> TaskClaimed;

        /// <summary>
        /// Raised when an activity event occurs (task created, plan updated, build completed, etc.).
        /// This is the primary event for the Activity Panel feed.
        /// </summary>
        public event EventHandler<ActivityEvent> ActivityRecorded;

        /// <summary>
        /// Raised when a plan is updated (phase change, assignment change, etc.).
        /// </summary>
        public event EventHandler<PlanUpdateEventArgs> PlanUpdated;

        /// <summary>
        /// Raised when projects are updated (created, modified, or deleted).
        /// </summary>
        public event EventHandler<List<Project>> ProjectsUpdated;

        /// <summary>
        /// Raised when team member profiles are updated (created, modified, or deleted).
        /// </summary>
        public event EventHandler<List<TeamMemberProfile>> ProfilesUpdated;

        /// <summary>
        /// Raised when a helper session is updated (spawned, status changed, completed).
        /// </summary>
        public event EventHandler<HelperSession> HelperSessionUpdated;

        /// <summary>
        /// Raised when a helper logs a message.
        /// </summary>
        public event EventHandler<HelperMessage> HelperMessageLogged;

        /// <summary>
        /// Raised when inbox messages are created or updated.
        /// Event args contain the updated message list for the affected user.
        /// </summary>
        public event EventHandler<InboxUpdatedEventArgs> InboxUpdated;

        /// <summary>
        /// Raised when an office agent is spawned (for Office Panel animation).
        /// </summary>
        public event EventHandler<OfficeAgentInfo> OfficeAgentSpawned;

        /// <summary>
        /// Raised when an office agent departs (for Office Panel animation).
        /// </summary>
        public event EventHandler<OfficeAgentInfo> OfficeAgentDeparted;

        /// <summary>
        /// Raised when a SubagentStop hook requests closing an agent panel.
        /// The string payload is the transcript file path.
        /// </summary>
        public event EventHandler<string> AgentPanelCloseRequested;

        /// <summary>
        /// Request that an agent panel be closed (called from REST API on SubagentStop hook).
        /// </summary>
        public void RequestAgentPanelClose(string transcriptPath)
        {
            RaiseSafe(AgentPanelCloseRequested, transcriptPath);
        }

        /// <summary>
        /// Raised when a pipeline agent report is saved for a task.
        /// Payload contains taskId and reportId so the UI can refresh badges.
        /// </summary>
        public event EventHandler<ReportSavedEventArgs> ReportSaved;

        /// <summary>
        /// Notify subscribers that a new agent report was saved for a task.
        /// Called from TaskReportsController after SaveTaskReport().
        /// </summary>
        public void NotifyReportSaved(string taskId, string reportId, string agentName, string verdict)
        {
            RaiseSafe(ReportSaved, new ReportSavedEventArgs
            {
                TaskId = taskId,
                ReportId = reportId,
                AgentName = agentName,
                Verdict = verdict
            });
        }

        /// <summary>
        /// Raised when a Claude Code Notification hook delivers a runtime notification.
        /// Payload is a dictionary with: id, notification_type, raw_type, tool_use_id, title,
        /// message, agent_name, session_id, cwd, created_at.
        /// <para>
        /// Raised on EVERY notification, whether or not it was persisted. See the remarks on
        /// <see cref="RecordNotification"/> — this event is a live signal, not a history feed.
        /// </para>
        /// </summary>
        public event EventHandler<Dictionary<string, object>> NotificationReceived;

        /// <summary>
        /// Which agent sessions are blocked on the owner, and for how long (task 2289bb8a).
        /// Fed from <see cref="RecordNotification"/>; read by the attention panel.
        /// </summary>
        public AgentAttentionService AgentAttention { get; } = new AgentAttentionService();

        /// <summary>
        /// Record and broadcast a Claude Code runtime notification.
        /// Called from NotificationsController when the Notification hook POSTs.
        /// </summary>
        /// <remarks>
        /// <para>
        /// PERSISTENCE AND THE EVENT ARE DELIBERATELY DECOUPLED (task 2289bb8a item 1).
        /// The event fires unconditionally; only the DB write obeys <paramref name="persist"/>.
        /// </para>
        /// <para>
        /// It used to be the other way round: the caller skipped this method entirely when the
        /// persist gate was closed, so the event fired only when remote mode was ON or the push was
        /// explicit. That was safe precisely because NotificationReceived had no subscribers — the
        /// old comment at the call site said so. The attention rail is the first subscriber, and it
        /// needs the signal in exactly the case the gate excluded: the owner sitting AT THE DESK
        /// with remote mode off, which is the normal case. Left as it was, the rail would have been
        /// silent whenever it mattered and correct only while the owner was away.
        /// </para>
        /// <para>
        /// <paramref name="rawType"/> falls back to <paramref name="notificationType"/> when absent.
        /// The Notification hook lives in a SEPARATE repository (ClarionLive/multiterminal-marketplace)
        /// and is not upgraded in lockstep with this app, so an older hook that sends only the mapped
        /// type still yields a usable value here instead of a null the subscriber has to special-case.
        /// </para>
        /// </remarks>
        public string RecordNotification(string notificationType, string title, string message,
            string sessionId, string agentName, string cwd,
            string rawType = null, string toolUseId = null, bool persist = true)
        {
            string id = null;
            if (persist)
            {
                if (TaskDb == null)
                {
                    DebugLogService?.Warning("MessageBroker", "RecordNotification called before TaskDb initialized — notification not persisted");
                }
                else
                {
                    id = TaskDb.SaveNotificationEvent(notificationType, title, message, sessionId, agentName, cwd);
                }
            }

            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["notification_type"] = notificationType,
                ["raw_type"] = string.IsNullOrWhiteSpace(rawType) ? notificationType : rawType,
                ["tool_use_id"] = toolUseId,
                ["title"] = title,
                ["message"] = message,
                ["agent_name"] = agentName,
                ["session_id"] = sessionId,
                ["cwd"] = cwd,
                ["created_at"] = DateTime.UtcNow.ToString("o")
            };
            // Update attention state BEFORE the event goes out, so any subscriber that reads
            // AgentAttention in its handler sees the notification it was just told about rather
            // than the state from one notification ago.
            AgentAttention.ApplyNotification(payload);

            RaiseSafe(NotificationReceived, payload);
            return id;
        }

        // Notification-history pass-throughs (task 7ce19175: REST controllers route DB access
        // through the broker per API/CONVENTIONS.md). Thin wrappers over TaskDb — callers are
        // REST endpoints that only run after full init, so no TaskDb-null guard is needed here
        // (unlike RecordNotification, which the hook can hit during startup).

        /// <summary>Query notification history.</summary>
        public List<Dictionary<string, object>> GetNotificationEvents(int limit = 50, bool unreadOnly = false)
            => _taskDb.GetNotificationEvents(limit, unreadOnly);

        /// <summary>Mark a notification as read.</summary>
        public void MarkNotificationRead(string id) => _taskDb.MarkNotificationRead(id);

        /// <summary>Count unread notifications.</summary>
        public int GetUnreadNotificationCount() => _taskDb.GetUnreadNotificationCount();

        /// <summary>Mark every unread notification read (phone Alerts view "seen" action).</summary>
        public int MarkAllNotificationsRead() => _taskDb.MarkAllNotificationsRead();

        /// <summary>
        /// Callback for push delivery to terminal UI.
        /// Parameters: messageId, recipientId, senderName, messageContent
        /// Returns: Task<bool> indicating whether delivery actually completed successfully
        /// </summary>
        public Func<string, string, string, string, Task<bool>> OnMessageDelivery { get; set; }

        /// <summary>
        /// Terminals' Claude Code cross-session messaging ingress (ticket 0ff1b520, items 3 and 4).
        /// </summary>
        /// <remarks>
        /// Owned here because two unrelated consumers need the SAME instance and the broker is the
        /// object they already share: the REST layer WRITES it (the SessionStart hook posts a
        /// terminal's credentials to <c>MessagingController</c>) while <c>MainForm</c>'s delivery
        /// callback READS it. Registering the type with the REST container instead would hand the
        /// controller its own empty store, and every native delivery would silently miss — a failure
        /// that looks exactly like "no credentials yet", which is the normal state.
        /// Contents are in memory only and never persisted; see <see cref="MessagingCredentialStore"/>.
        /// </remarks>
        public MessagingCredentialStore MessagingCredentials { get; } = new MessagingCredentialStore();

        /// <summary>
        /// Raised after a terminal's native messaging ingress is stored (ticket 0ff1b520, item 15). The
        /// argument is the terminal NAME and nothing else: a <c>string</c> cannot carry the socket or the
        /// token, so no subscriber can log a credential it was never handed.
        /// </summary>
        /// <remarks>
        /// Exists so MainForm's Oracle bootstrap has a trigger that does not depend on the channel
        /// server reporting a port, which stops happening once the channel is retired.
        /// </remarks>
        public event EventHandler<string> MessagingCredentialsStored;

        /// <summary>Raises <see cref="MessagingCredentialsStored"/>. Called by <c>POST /api/messaging/credentials</c> after a successful store.</summary>
        public void NotifyMessagingCredentialsStored(string terminalName)
            => RaiseSafe(MessagingCredentialsStored, terminalName);

        /// <summary>
        /// An agent wrote a project note (task 5d94ac91). Raised only after a successful
        /// <see cref="WriteAgentProjectNote"/>, so an open Notes pane can show the note live. Not raised
        /// for the Owner's own saves in the pane, which already shows them.
        /// </summary>
        public event EventHandler<ProjectNotesChangedEventArgs> ProjectNotesChanged;

        /// <summary>
        /// The one write path for agent-authored project notes: applies the ownership rules in
        /// <see cref="TaskDatabase.WriteAgentNoteTab"/> and announces a successful write on
        /// <see cref="ProjectNotesChanged"/>. <paramref name="projectKey"/> is a note-tab key as resolved by
        /// <see cref="ProjectNoteKeys.TryResolve"/>. <paramref name="category"/> is optional: a name from the
        /// shared category list, used only when the note is created; an unknown one files it under General
        /// (task 9a4a9d5e).
        /// </summary>
        public AgentNoteWriteResult WriteAgentProjectNote(string projectKey, string tabName, string content, string agentName, AgentNoteWriteMode mode, string category = null)
        {
            var result = _taskDb.WriteAgentNoteTab(projectKey, tabName, content, agentName, mode, category);
            if (result.Succeeded)
            {
                RaiseSafe(ProjectNotesChanged, new ProjectNotesChangedEventArgs(
                    TaskDatabase.CanonicalNoteTabKey(projectKey), result.TabName, agentName?.Trim(), result.Outcome));
            }
            return result;
        }

        /// <summary>
        /// A project's unread-note count may have changed because the Owner read, edited, renamed or
        /// deleted a note in one pane (task c133b27d). Every Notes pane showing that project recounts, so
        /// all terminals on it show the same badge. Agent writes are announced on
        /// <see cref="ProjectNotesChanged"/> instead, which listeners also recount on.
        /// </summary>
        public event EventHandler<ProjectNoteReadStateChangedEventArgs> ProjectNoteReadStateChanged;

        /// <summary>Raises <see cref="ProjectNoteReadStateChanged"/> for <paramref name="projectPath"/>, in its canonical key.</summary>
        public void NotifyProjectNoteReadStateChanged(string projectPath)
        {
            if (string.IsNullOrEmpty(projectPath)) return;
            RaiseSafe(ProjectNoteReadStateChanged, new ProjectNoteReadStateChangedEventArgs(TaskDatabase.CanonicalNoteTabKey(projectPath)));
        }

        /// <summary>
        /// Raises <see cref="ProjectNoteReadStateChanged"/> for a tab the Owner renamed or deleted in one pane,
        /// marked <see cref="ProjectNoteReadStateChangedEventArgs.TabsChanged"/> so the other panes refresh
        /// their tab list too. Without it a pane kept the old name, and opening the note there marked
        /// nothing read: the badge stayed stuck in every terminal.
        /// </summary>
        public void NotifyProjectNoteTabsChanged(string projectPath, string renamedFrom = null, string renamedTo = null)
        {
            if (string.IsNullOrEmpty(projectPath)) return;
            RaiseSafe(ProjectNoteReadStateChanged, new ProjectNoteReadStateChangedEventArgs(
                TaskDatabase.CanonicalNoteTabKey(projectPath), tabsChanged: true, renamedFrom, renamedTo));
        }

        /// <summary>
        /// The shared note-category list changed: a category was added, renamed or deleted (task 9a4a9d5e).
        /// The list is global, so EVERY Notes pane refreshes, whatever project it shows: a rename or delete
        /// also changes the category shown on notes in other projects.
        /// </summary>
        public event EventHandler<EventArgs> NoteCategoriesChanged;

        /// <summary>Raises <see cref="NoteCategoriesChanged"/>.</summary>
        public void NotifyNoteCategoriesChanged() => RaiseSafe(NoteCategoriesChanged, EventArgs.Empty);

        /// <summary>
        /// Activity service for auto-updating terminal activity on task operations.
        /// Set via DI after broker is created.
        /// </summary>
        public ActivityService ActivityService { get; set; }

        /// <summary>
        /// Paired machines for cross-machine messages (GH #108). Settable so tests can isolate it;
        /// off unless the Owner turns it on in Settings.
        /// </summary>
        public PeerPairingService PeerPairing { get; set; } = new PeerPairingService(SettingsService.Default);

        /// <summary>Sends signed requests to paired machines. Settable so tests can use a fake.</summary>
        public IPeerClient PeerMessenger { get; set; } = new PeerClient();

        /// <summary>
        /// Task database for accessing profile and task data.
        /// Exposes database access for external services (MainForm, etc.).
        /// </summary>
        public TaskDatabase TaskDb => _taskDb;

        /// <summary>
        /// Default inbox recipient for auto-generated notifications (PM/tester).
        /// Defaults to "Owner". Set from OwnerProfile.FullName at startup if configured.
        /// </summary>
        public string DefaultInboxRecipient { get; set; } = "Owner";

        /// <summary>
        /// Debug log service for internal diagnostics.
        /// Set after broker is created for non-blocking debug logging.
        /// </summary>
        public MultiTerminal.Services.DebugLogService DebugLogService { get; set; }

        /// <summary>
        /// Activity feed service for recording high-level events to the manager dashboard.
        /// Set via DI after broker is created.
        /// </summary>
        public ActivityFeedService ActivityFeedService { get; set; }

        /// <summary>
        /// Summary service for auto-generating progress summaries on status changes.
        /// Set via DI after broker is created.
        /// </summary>
        public SummaryService SummaryService { get; set; }

        /// <summary>
        /// Complexity detector for analyzing task complexity and suggesting plans.
        /// Set via DI after broker is created.
        /// </summary>
        public ComplexityDetector ComplexityDetector { get; set; }

        /// <summary>
        /// Changelog service for automatic changelog generation when tasks are completed.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.ChangelogService ChangelogService { get; set; }

        /// <summary>
        /// Session lineage service for importing JSONL session files and querying
        /// the parent/child session chain linked to tasks.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.SessionLineageService SessionLineageService { get; set; }

        /// <summary>
        /// Raised when session lineage data is updated (session imported or linked to a task).
        /// Event arg is the session ID that was updated (null for bulk sync).
        /// </summary>
        public event EventHandler<string> SessionLineageUpdated;

        /// <summary>
        /// Fires the SessionLineageUpdated event. Called from MainForm after sync imports new sessions.
        /// </summary>
        public void FireSessionLineageUpdated(string sessionId)
        {
            RaiseSafe(SessionLineageUpdated, sessionId);
        }

        /// <summary>
        /// Raised when an agent requests a browser tab action (open, update, close).
        /// MainForm subscribes to route the request to the correct TerminalDocument.
        /// </summary>
        public event EventHandler<BrowserTabEventArgs> BrowserTabRequested;

        /// <summary>
        /// Raised after a branch's outcome is saved via BranchMetadataService.SetOutcome.
        /// HudGitRenderer subscribes to refresh the tree when its active project matches.
        /// </summary>
        public event EventHandler<BranchOutcomeUpdatedEventArgs> BranchOutcomeUpdated;

        /// <summary>
        /// Fires after <see cref="SetTaskActive"/> swaps the agent's active task.
        /// Carries the agent name, the previous task's worktree (null when there
        /// was no prior active task), and the new task's worktree (null when no
        /// worktree was materialized). Subscribed by MainForm to push a
        /// task_active_changed event over the agent's Claude Code Channel (AC2);
        /// the agent-side hook acts on it.
        /// </summary>
        public event EventHandler<TaskActiveChangedEventArgs> TaskActiveChanged;

        /// <summary>
        /// Fires shortly before <see cref="WorktreeManager.PruneForTaskAsync"/>
        /// is invoked in the task-done flow. Carries the worktree path that's
        /// about to be removed, the owning repo root, and the task assignee.
        /// Subscribed by MainForm to broadcast a <c>worktree_pruning</c> event
        /// to every live terminal's Claude Code Channel so any agent with cwd
        /// inside the worktree can <c>cd</c> out before git tries the rmdir
        /// (task db4b18c6). Broadcast is best-effort — janitor Pass 3 is the
        /// durable backstop for missed evictions.
        /// </summary>
        public event EventHandler<WorktreePruningEventArgs> WorktreePruning;

        /// <summary>
        /// Fired AFTER PruneForTaskAsync and MergeForTaskAsync both complete
        /// in the task-done flow. Subscribers (HudGitRenderer) can rebind to
        /// the post-merge state without racing the merge — by the time this
        /// fires, refs/heads/{trunk} has been written. <see cref="WorktreePruning"/>
        /// is for "the worktree is about to disappear, drop your handles";
        /// this event is for "the new repo state is ready, refresh your view".
        /// Two events, two concerns. Fires once per task-done attempt regardless
        /// of whether the merge succeeded, was skipped, or failed — the
        /// post-state is durable either way.
        /// </summary>
        public event EventHandler<WorktreeReadyEventArgs> WorktreeReady;

        /// <summary>
        /// Fired when an external trigger asks MT to type text into a live terminal
        /// (POST /api/terminals/inject). Used by the SessionStart <c>source=clear</c>
        /// hook to inject "initializing..." after /clear so the cleared session gets a
        /// turn and auto-runs <c>/multiterminal:session-start</c> (task be599e08).
        /// Subscribed by MainForm, which resolves the agent name to its TerminalDocument
        /// — the broker is HTTP/UI-free.
        /// </summary>
        public event EventHandler<TerminalInjectEventArgs> TerminalInjectRequested;

        /// <summary>
        /// Janitor-callable retry for a prune that was deferred at task-done
        /// time. Cycle-4 contract:
        /// <list type="bullet">
        ///   <item>Re-validates that the task is still <c>done</c> before
        ///   pruning — closes the security HIGH data-loss path where a task
        ///   reopened between the janitor's snapshot query and this callback
        ///   could still get its live worktree removed.</item>
        ///   <item>Only unmarks the path on a clean outcome (prune succeeded
        ///   OR the prune is no longer wanted because the task was reopened).
        ///   If the prune itself fails, the path stays marked so spawns
        ///   continue to be refused; the next janitor sweep retries.</item>
        /// </list>
        /// </summary>
        public async Task<bool> TryDeferredPruneRetryAsync(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return false;
            var markedPaths = new List<string>();
            bool clearMarkOnExit = false;
            try
            {
                var record = _taskDb.GetWorktreeForTask(taskId);
                if (record == null || !string.Equals(record.Status, "active", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Cycle-4 security HIGH fix: re-check task status. The janitor
                // snapshot can be stale by the time this callback runs; if the
                // task has been reopened (moved out of done) we must NOT prune
                // the live worktree.
                var task = _taskDb.GetTask(taskId);
                if (task == null || !string.Equals(task.Status, "done", StringComparison.OrdinalIgnoreCase))
                {
                    // Task no longer wants pruning. Clear any stale defer-mark on
                    // EVERY agent worktree path so spawns can resume.
                    foreach (var w in _taskDb.ListWorktreesForTask(taskId))
                    {
                        if (!string.IsNullOrEmpty(w.WorktreePath))
                            WorktreePruneCoordinator.UnmarkPruning(w.WorktreePath);
                    }
                    WorktreePruneCoordinator.UnmarkPruning(record.WorktreePath);
                    DebugLogService?.Info("MessageBroker", $"Deferred prune for task {taskId} cancelled — task no longer 'done'. Released defer-marks.");
                    return false;
                }

                string projectPath = TryGetProjectPathForTask(taskId);
                if (string.IsNullOrEmpty(projectPath)) return false;

                // CRITICAL (item [5], task bab81a92): a helper-integration CONFLICT
                // in the synchronous done-path halts teardown and leaves the worktree
                // rows status='active' on a DONE task — which is indistinguishable
                // HERE from a prune merely deferred for a cwd-lock. Before doing
                // anything destructive, RE-RUN helper integration. It is idempotent:
                // helpers already merged in the synchronous pass report "nothing to
                // merge". If it CONFLICTS, this is NOT a clean deferred prune — BAIL
                // and preserve every worktree and branch so the helper's committed
                // work is never force-deleted. Mirrors the synchronous path's
                // "conflict => halt teardown"; without it the janitor would prune +
                // force-delete un-integrated helper branches and trunk-merge
                // canonical-only, silently dropping committed helper commits.
                // Serialize integration under the per-task lock, exactly as the
                // synchronous done-path (CommitAndIntegrateHelpers) does, so a concurrent
                // activation can't create/move a helper worktree while the canonical
                // branch is mid-merge (bab81a92 pipeline fix #2). The janitor runs on a
                // background timer thread, so briefly blocking it here is fine; mirror the
                // sync path's lock + GetAwaiter().GetResult() to share the SAME lock
                // primitive (a separate SemaphoreSlim would not mutually exclude with the
                // monitor the sync path and activation hold).
                MultiTerminal.Services.HelperIntegrationResult integration;
                lock (TaskWorktreeLock(taskId))
                {
                    integration = _merge.IntegrateHelperBranchesAsync(taskId, projectPath).GetAwaiter().GetResult();
                }
                if (!integration.Success)
                {
                    if (integration.HadConflicts)
                    {
                        DebugLogService?.Warning("MessageBroker", $"Deferred prune for {taskId} aborted: helper integration conflict ({string.Join(", ", integration.ConflictBranches)}). Worktrees + branches preserved for rebase recovery.");
                        RecordActivity(new ActivityEvent
                        {
                            Terminal = task.Assignee ?? "System",
                            Type = "worktree",
                            Action = "helper_integration_conflict",
                            Content = $"Deferred completion of '{task.Title}' blocked: helper branch(es) {string.Join(", ", integration.ConflictBranches)} conflict with the task branch. Worktrees and branches preserved — rebase the helper branch onto the task branch, resolve, then re-mark done.",
                            RelatedId = taskId
                        });
                    }
                    else
                    {
                        DebugLogService?.Error("MessageBroker", $"Deferred prune for {taskId} aborted: helper integration failed ({integration.Stderr}). Worktrees preserved.");
                    }
                    return false; // nothing marked or pruned yet — everything preserved
                }

                // Integration confirmed (or a no-op for already-merged / single-agent
                // tasks): safe to prune EVERY agent worktree (canonical + helpers) and
                // then force-delete the integrated helper branches once their worktrees
                // are gone. Only branches IntegrateHelperBranchesAsync actually
                // integrated are deleted below — never an un-integrated branch.
                foreach (var w in _taskDb.ListWorktreesForTask(taskId))
                {
                    if (!string.Equals(w.Status, "active", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(w.WorktreePath) && !markedPaths.Contains(w.WorktreePath))
                        markedPaths.Add(w.WorktreePath);
                }
                if (!string.IsNullOrEmpty(record.WorktreePath) && !markedPaths.Contains(record.WorktreePath))
                    markedPaths.Add(record.WorktreePath);

                foreach (var p in markedPaths)
                    WorktreePruneCoordinator.MarkPruning(p); // idempotent; broker already marked at defer time

                bool removed = await _worktrees.PruneAllForTaskAsync(taskId, projectPath).ConfigureAwait(false);
                clearMarkOnExit = removed; // only unmark on success

                // Cycle-4 dbbb8de2 fix: when the deferred prune finally
                // succeeds, run the same post-prune sequence the synchronous
                // task-done path runs — delete integrated helper branches, then
                // auto-merge the canonical branch + fire WorktreeReady. Without
                // this the task branch was never merged AND HUD panels bound to
                // the worktree stayed bound to a now-deleted directory.
                if (removed)
                {
                    foreach (var hb in integration.IntegratedBranches)
                    {
                        try
                        {
                            await _merge.DeleteBranchAsync(projectPath, hb, force: true).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            DebugLogService?.Error("MessageBroker", $"Deferred-retry delete helper branch '{hb}' failed: {ex.Message}");
                        }
                    }
                    PerformPostPruneMergeAndFireReady(taskId, task, projectPath, record.WorktreePath);
                }

                return removed;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"TryDeferredPruneRetryAsync({taskId}) threw: {ex.Message}");
                return false;
            }
            finally
            {
                if (clearMarkOnExit)
                {
                    foreach (var p in markedPaths)
                        WorktreePruneCoordinator.UnmarkPruning(p);
                }
            }
        }

        /// <summary>
        /// Janitor Pass-2 recovery hook (task d75d7d6e): retries the Phase-3
        /// auto-merge for a pending-merge branch whose worktree was already
        /// pruned. Re-validates that the task still exists and is <c>done</c>
        /// before merging (the janitor snapshot can be stale), then delegates
        /// to <see cref="WorktreeMergeService.MergeForTaskAsync"/>. On a clean
        /// merge it also fires <see cref="WorktreeReady"/> so HUD panels rebind
        /// to the post-merge trunk. Returns the structured result so the janitor
        /// can count recoveries vs. still-flagged branches. Never throws.
        /// </summary>
        public async Task<MultiTerminal.Services.MergeResult> TryAutoMergeForTaskAsync(string taskId, string repoRoot)
        {
            if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(repoRoot))
            {
                return new MultiTerminal.Services.MergeResult { Success = false, Stderr = "taskId/repoRoot required" };
            }
            try
            {
                var task = _taskDb.GetTask(taskId);
                if (task == null || !string.Equals(task.Status, "done", StringComparison.OrdinalIgnoreCase))
                {
                    // Task reopened or gone — don't merge its branch into trunk.
                    return new MultiTerminal.Services.MergeResult { Success = false, Stderr = "task no longer 'done'" };
                }

                var record = _taskDb.GetWorktreeForTask(taskId);
                var mergeResult = await _merge.MergeForTaskAsync(taskId, repoRoot, ResolveConfiguredTrunk(task)).ConfigureAwait(false);
                if (mergeResult.Merged)
                {
                    // Real merge happened — let HUD rebind to post-merge trunk.
                    FireWorktreeReady(taskId, record?.WorktreePath, repoRoot, task.Assignee);
                }
                return mergeResult;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"TryAutoMergeForTaskAsync({taskId}) threw: {ex.Message}");
                return new MultiTerminal.Services.MergeResult { Success = false, Stderr = ex.Message };
            }
        }

        /// <summary>
        /// Internal helper that invokes <see cref="WorktreePruning"/> with
        /// exception isolation. Returns the event args so callers can inspect
        /// <see cref="WorktreePruningEventArgs.AllDelivered"/> for the
        /// defer-on-timeout decision (cycle-3 adversary HIGH fix).
        /// </summary>
        private WorktreePruningEventArgs FireWorktreePruning(string taskId, string worktreePath, string repoRoot, string agentName)
        {
            var args = new WorktreePruningEventArgs
            {
                TaskId = taskId,
                WorktreePath = worktreePath,
                RepoRoot = repoRoot,
                AgentName = agentName,
            };
            try
            {
                RaiseSafe(WorktreePruning, args);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"WorktreePruning subscribers threw: {ex.Message}");
            }
            return args;
        }

        // Fires WorktreeReady AFTER prune + auto-merge complete in the task-done
        // flow. Used by HUD panels to rebind to the post-merge repo state without
        // racing the synchronous merge. Exception-isolated like the other broker
        // event fires — a misbehaving subscriber doesn't break the task-done path.
        private void FireWorktreeReady(string taskId, string worktreePath, string repoRoot, string agentName)
        {
            var args = new WorktreeReadyEventArgs(taskId, worktreePath, repoRoot, agentName);
            try
            {
                RaiseSafe(WorktreeReady, args);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"WorktreeReady subscribers threw: {ex.Message}");
            }
        }

        // Resolve the project's configured default branch (git_default_branch) for
        // a task, or null when unset / unknown. Passed to MergeForTaskAsync as the
        // authoritative expected trunk (task 90c2acc6, Suspect B): when set, the
        // merge refuses if the main checkout is parked on a different branch instead
        // of silently landing the task branch in the wrong place. Null lets the
        // merge service fall back to its own best-effort detection.
        private string ResolveConfiguredTrunk(KanbanTask task)
        {
            // The cached _projects entries (MCPServer.Models.Project) are the light
            // model and don't carry git_default_branch — read the rich project row
            // for it. Returns null ONLY when there is genuinely no configured value
            // (no project, or git_default_branch unset), in which case the merge
            // service falls back to its own best-effort detection (and fails closed
            // if that's ambiguous too).
            //
            // FAIL CLOSED on lookup failure (pipeline run 1, Codex security MEDIUM):
            // a DB exception is NOT swallowed to null. Swallowing would silently
            // convert a transient failure on the authoritative trust boundary into
            // an unprotected heuristic merge. We let it propagate — both merge call
            // sites run inside a try/catch that turns it into an auto_merge_failed
            // (branch preserved, janitor retries next sweep), which is the safe
            // outcome for a destructive-ish merge.
            if (task?.ProjectId == null || _projectDb == null) return null;
            var rich = _projectDb.GetRichProject(task.ProjectId);
            return string.IsNullOrWhiteSpace(rich?.GitDefaultBranch) ? null : rich.GitDefaultBranch.Trim();
        }

        // Post-prune flow shared by the synchronous task-done path and the
        // janitor's deferred-prune retry. Attempts the auto-merge (with full
        // activity logging for the four outcomes: skipped, merged, failed-clean,
        // threw), then fires WorktreeReady so HUD panels rebind to the post-
        // merge repo state. Cycle-4 factored this out of the inline if(prunedOK)
        // block in UpdateTaskStatus so the janitor's TryDeferredPruneRetryAsync
        // can run the same sequence after its delayed prune succeeds.
        // (Cross-model adversary HIGH from pipeline run 3.)
        //
        // Callers must only invoke this AFTER a successful prune. Failed/
        // deferred prunes don't fire WorktreeReady (the worktree may still be
        // alive on disk and rebinding to repo root would yank the user off it).
        private TaskDoneMergeOutcome PerformPostPruneMergeAndFireReady(string taskId, KanbanTask task, string projectPath, string worktreePath)
        {
            string taskIdShort = taskId.Substring(0, Math.Min(8, taskId.Length));
            // Task b88e7017: the outcome is RETURNED as well as logged. Every branch
            // below assigns it before falling through to FireWorktreeReady, so a path
            // that forgets is a compile error rather than a silent "✅ done".
            TaskDoneMergeOutcome outcome;
            try
            {
                var mergeResult = _merge.MergeForTaskAsync(taskId, projectPath, ResolveConfiguredTrunk(task)).GetAwaiter().GetResult();

                if (mergeResult.Merged)
                {
                    // A real merge landed the branch in trunk. The branch is normally
                    // deleted too — but on the partial path (merge succeeded, branch -d
                    // failed) Stderr is set and the branch is still alive. Don't claim
                    // "task branch deleted" in that case (pipeline run 1, Codex adversary
                    // MEDIUM): the next janitor sweep cleans the leftover branch.
                    bool cleanupPending = !string.IsNullOrEmpty(mergeResult.Stderr);
                    DebugLogService?.Info("MessageBroker", $"Auto-merge for {taskId}: merged into {mergeResult.MergedInto}" +
                        (cleanupPending ? $" (branch cleanup pending: {mergeResult.Stderr})" : ""));
                    RecordActivity(new ActivityEvent
                    {
                        Terminal = task.Assignee ?? "System",
                        Type = "worktree",
                        Action = "auto_merge",
                        Content = cleanupPending
                            ? $"Merged task branch into {mergeResult.MergedInto} for '{task.Title}'; branch cleanup is pending (will be removed on the next janitor sweep)."
                            : $"Merged task branch into {mergeResult.MergedInto} for '{task.Title}'; task branch deleted.",
                        RelatedId = taskId
                    });
                    outcome = new TaskDoneMergeOutcome
                    {
                        Merged = true,
                        NeedsAttention = false,
                        MergedInto = mergeResult.MergedInto,
                        BranchName = MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId),
                        Message = cleanupPending
                            ? $"Merged into {mergeResult.MergedInto}; branch cleanup pending (next janitor sweep)."
                            : $"Merged into {mergeResult.MergedInto}; task branch deleted."
                    };
                }
                else if (mergeResult.Success)
                {
                    // Success WITHOUT a merge — a benign skip (no commits, branch
                    // already gone, no worktree record). Report it as a skip, NOT a
                    // merge (task 90c2acc6, Suspect A: never claim "merged into trunk"
                    // when nothing landed).
                    string skipReason = mergeResult.SkippedReason ?? "no merge performed";
                    DebugLogService?.Warning("MessageBroker", $"Auto-merge for {taskId}: skipped — {skipReason}");
                    RecordActivity(new ActivityEvent
                    {
                        Terminal = task.Assignee ?? "System",
                        Type = "worktree",
                        Action = "auto_merge_skipped",
                        Content = $"Auto-merge skipped for '{task.Title}': {skipReason}",
                        RelatedId = taskId
                    });
                    // A benign skip needs no attention: nothing landed because there
                    // was nothing to land. Still reported, so "skipped" and "merged"
                    // stay distinguishable to the caller (90c2acc6 Suspect A).
                    outcome = new TaskDoneMergeOutcome
                    {
                        Merged = false,
                        NeedsAttention = false,
                        MergedInto = mergeResult.MergedInto,
                        BranchName = MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId),
                        Message = $"No merge needed — {skipReason}."
                    };
                }
                else
                {
                    DebugLogService?.Error("MessageBroker", $"Auto-merge for {taskId} FAILED" +
                        (mergeResult.HadConflicts ? " (conflict)" : "") +
                        $": {mergeResult.Stderr}");
                    string conflictTag = mergeResult.HadConflicts ? "Merge conflict" : "Merge failed";
                    string mergeReason = TruncateReason(mergeResult.Stderr);
                    RecordActivity(new ActivityEvent
                    {
                        Terminal = task.Assignee ?? "System",
                        Type = "worktree",
                        Action = "auto_merge_failed",
                        Content = $"{conflictTag} for '{task.Title}'.{(string.IsNullOrEmpty(mergeReason) ? "" : $" Reason: {mergeReason}")} Task branch task/{taskIdShort} preserved with auto-committed changes; worktree dir was removed (necessary for the merge attempt). To resolve: run `git merge task/{taskIdShort}` in the main checkout, or re-create a worktree from the branch and re-mark the task done to retry. Janitor will keep flagging this each sweep until resolved.",
                        RelatedId = taskId
                    });
                    // THE CASE THIS TICKET EXISTS FOR.
                    //
                    // Sanitized, NOT raw (pipeline Run 2, Codex security MEDIUM). The
                    // first cut passed mergeResult.Stderr verbatim on the theory that
                    // "the caller is the one who can act on it" — but the caller here
                    // is an HTTP response, including the phone gateway, and raw git
                    // stderr routinely names absolute paths and remotes. Run 1 applied
                    // TruncateReason to the THROW arm because that is where the finding
                    // pointed, and left this one raw; same defect class, adjacent line.
                    outcome = new TaskDoneMergeOutcome
                    {
                        Merged = false,
                        NeedsAttention = true,
                        MergedInto = mergeResult.MergedInto,
                        BranchName = MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId),
                        // Carries the typed verdict, not just prose (pipeline Run 1,
                        // code-reviewer MINOR): TrunkMismatchKind was introduced so
                        // consumers could branch without string-matching, but it stopped
                        // at the DTO boundary, leaving the MCP tool able to do exactly
                        // the string-matching the enum exists to prevent.
                        TrunkMismatch = mergeResult.TrunkMismatch == MultiTerminal.Services.TrunkMismatchKind.None
                            ? null
                            : mergeResult.TrunkMismatch.ToString(),
                        Message = $"{conflictTag}: {mergeReason} "
                            + $"Branch {MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId)} is preserved with its commits; the worktree directory was removed. "
                            + "Nothing was lost, but the branch has NOT landed in trunk."
                    };
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Auto-merge threw for task {taskId}: {ex.Message}");
                RecordActivity(new ActivityEvent
                {
                    Terminal = task.Assignee ?? "System",
                    Type = "worktree",
                    Action = "auto_merge_failed",
                    Content = $"Auto-merge threw for '{task.Title}'. Reason: {TruncateReason(ex.Message)} Task branch task/{taskIdShort} preserved with auto-committed changes; worktree dir was removed (necessary for the merge attempt). To resolve: run `git merge task/{taskIdShort}` in the main checkout, or re-create a worktree from the branch and re-mark the task done to retry. Janitor will keep flagging this each sweep until resolved.",
                    RelatedId = taskId
                });
                outcome = new TaskDoneMergeOutcome
                {
                    Merged = false,
                    NeedsAttention = true,
                    BranchName = MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId),
                    // TruncateReason, matching the sibling activity-feed line above
                    // (pipeline Run 1, code-reviewer MINOR): raw exception text is
                    // unbounded and often carries absolute paths and git internals, and
                    // this string now travels to an MCP tool response rather than only
                    // to the server log.
                    Message = $"Auto-merge threw: {TruncateReason(ex.Message)} "
                        + $"Branch {MultiTerminal.Services.WorktreeNaming.CanonicalBranch(taskId)} is preserved with its commits; it has NOT landed in trunk."
                };
            }

            FireWorktreeReady(taskId, worktreePath, projectPath, task.Assignee);
            return outcome;
        }

        /// <summary>
        /// Phase 2 (helpers) + Phase 2.5 of per-agent worktree isolation
        /// (task bab81a92): commit every HELPER worktree on its own branch, then
        /// integrate each helper branch into the canonical branch inside the
        /// canonical worktree. Returns <c>true</c> to proceed with prune-all +
        /// trunk merge, or <c>false</c> to HALT teardown (a helper commit failed or
        /// a helper merge conflicted) — leaving every worktree/branch intact for
        /// manual resolution. No-op returning <c>true</c> for single-agent tasks
        /// (the canonical commit already ran in the caller). Populates
        /// <paramref name="integratedBranches"/> with the helper branches integrated
        /// (to delete after prune-all).
        /// </summary>
        private bool CommitAndIntegrateHelpers(KanbanTask task, string repoRoot, out List<string> integratedBranches)
        {
            integratedBranches = new List<string>();
            string taskId = task.Id;

            List<MultiTerminal.MCPServer.Models.TaskWorktree> all;
            try
            {
                all = _taskDb.ListWorktreesForTask(taskId);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"ListWorktreesForTask({taskId}) threw: {ex.Message}");
                // Can't enumerate per-agent worktrees — fall back to the canonical-only
                // path (single-agent behavior); the canonical commit already ran.
                return true;
            }

            var helpers = new List<MultiTerminal.MCPServer.Models.TaskWorktree>();
            foreach (var w in all)
            {
                if (!w.IsCanonical && string.Equals(w.Status, "active", StringComparison.OrdinalIgnoreCase))
                {
                    helpers.Add(w);
                }
            }
            if (helpers.Count == 0) return true;  // single-agent fast path

            // Phase 2 (helpers): commit each helper worktree on its own branch.
            foreach (var helper in helpers)
            {
                try
                {
                    var hc = _autoCommit.CommitForAgentAsync(
                        taskId, helper.AgentName, repoRoot, task.Title, task.ImplementationSummary).GetAwaiter().GetResult();
                    if (!hc.Success)
                    {
                        DebugLogService?.Error("MessageBroker", $"Helper commit failed for {taskId}/{helper.AgentName}: {hc.Stderr}");
                        RecordActivity(new ActivityEvent
                        {
                            Terminal = task.Assignee ?? "System",
                            Type = "worktree",
                            Action = "helper_commit_failed",
                            Content = $"Auto-commit of helper '{helper.AgentName}' worktree failed for '{task.Title}'. Teardown halted — see debug log.",
                            RelatedId = taskId
                        });
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Helper commit threw for {taskId}/{helper.AgentName}: {ex.Message}");
                    RecordActivity(new ActivityEvent
                    {
                        Terminal = task.Assignee ?? "System",
                        Type = "worktree",
                        Action = "helper_commit_failed",
                        Content = $"Auto-commit of helper '{helper.AgentName}' worktree threw for '{task.Title}'. Teardown halted — see debug log.",
                        RelatedId = taskId
                    });
                    return false;
                }
            }

            // Phase 2.5: integrate each helper branch into the canonical branch.
            // Serialized per-task so a concurrent activation can't create/move a
            // helper worktree while the canonical branch is mid-merge.
            try
            {
                MultiTerminal.Services.HelperIntegrationResult integ;
                lock (TaskWorktreeLock(taskId))
                {
                    integ = _merge.IntegrateHelperBranchesAsync(taskId, repoRoot).GetAwaiter().GetResult();
                }
                if (!integ.Success)
                {
                    string offending = integ.ConflictBranches != null && integ.ConflictBranches.Count > 0
                        ? string.Join(", ", integ.ConflictBranches)
                        : "(see debug log)";
                    DebugLogService?.Warning("MessageBroker", $"Helper integration halted for {taskId}: {integ.Stderr}");
                    RecordActivity(new ActivityEvent
                    {
                        Terminal = task.Assignee ?? "System",
                        Type = "worktree",
                        Action = integ.HadConflicts ? "helper_integration_conflict" : "helper_integration_failed",
                        Content = integ.HadConflicts
                            ? $"Helper branch '{offending}' conflicts with the task branch for '{task.Title}'. Teardown halted; worktrees preserved for manual resolution."
                            : $"Helper integration could not complete for '{task.Title}'. Teardown halted — see debug log.",
                        RelatedId = taskId
                    });

                    if (integ.HadConflicts)
                    {
                        NotifyHelperIntegrationConflict(task, helpers, offending);
                    }
                    return false;
                }
                integratedBranches = integ.IntegratedBranches ?? new List<string>();
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Helper integration threw for {taskId}: {ex.Message}");
                RecordActivity(new ActivityEvent
                {
                    Terminal = task.Assignee ?? "System",
                    Type = "worktree",
                    Action = "helper_integration_failed",
                    Content = $"Helper integration threw for '{task.Title}'. Teardown halted — see debug log.",
                    RelatedId = taskId
                });
                return false;
            }

            return true;
        }

        /// <summary>
        /// Best-effort targeted notification when helper-branch integration conflicts
        /// at task-done: messages the assignee and each helper with retry-after-rebase
        /// guidance. Delivery failures (offline / unknown terminals) are swallowed —
        /// the activity-feed entry already recorded the conflict durably.
        /// </summary>
        private void NotifyHelperIntegrationConflict(
            KanbanTask task,
            List<MultiTerminal.MCPServer.Models.TaskWorktree> helpers,
            string offendingBranches)
        {
            string from = task.Assignee ?? "System";
            string body = $"⚠ Task-done teardown for '{task.Title}' is blocked: helper branch(es) {offendingBranches} conflict with the task branch. " +
                          "Rebase your task/<id>--<slug> branch onto the updated task branch, resolve the conflict, then ask the assignee to re-mark the task done to retry integration.";

            var recipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(task.Assignee)) recipients.Add(task.Assignee);
            foreach (var h in helpers)
            {
                if (!string.IsNullOrEmpty(h.AgentName)
                    && !string.Equals(h.AgentName, MultiTerminal.Services.WorktreeNaming.LegacyAgent, StringComparison.Ordinal))
                {
                    recipients.Add(h.AgentName);
                }
            }

            foreach (var to in recipients)
            {
                if (string.Equals(to, from, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    SendMessage(from, to, body, "high").GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Conflict notify to '{to}' failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Collapses a git stderr / exception message to a single line and caps
        /// its length so the auto-merge-failed activity entry stays readable in
        /// the feed while still naming the actual cause (dirty trunk, conflict,
        /// etc.). Returns empty when there's nothing to show.
        /// </summary>
        private static string TruncateReason(string reason)
            => MultiTerminal.Services.WorktreeMergeService.SanitizeForCaller(reason);

        /// <summary>
        /// Fires BranchOutcomeUpdated. Called by BranchMetadataService after a successful
        /// upsert so subscribers (HudGitRenderer) can refresh.
        /// </summary>
        public void FireBranchOutcomeUpdated(string projectId, string branchName)
        {
            RaiseSafe(BranchOutcomeUpdated, new BranchOutcomeUpdatedEventArgs
            {
                ProjectId = projectId,
                BranchName = branchName
            });
        }

        /// <summary>
        /// Knowledge database for institutional memory — knowledge entries and code digests.
        /// Set via DI after broker is created (shares multiterminal.db via TaskDatabase).
        /// </summary>
        public MultiTerminal.Services.KnowledgeDatabase KnowledgeDb { get; set; }

        /// <summary>
        /// Session memory database — vector-embedded session chunks for semantic search.
        /// Set via DI after broker is created (shares multiterminal.db via TaskDatabase).
        /// </summary>
        public MultiTerminal.Services.SessionMemoryDatabase SessionMemoryDb { get; set; }

        /// <summary>
        /// Code graph database — Roslyn-based C# code indexer for symbols, relationships, impact analysis.
        /// Set via DI after broker is created (shares multiterminal.db via TaskDatabase).
        /// </summary>
        public MultiTerminal.Services.CodeGraphDatabase CodeGraphDb { get; set; }

        /// <summary>
        /// Code graph query layer — structured queries over the code graph.
        /// </summary>
        public MultiTerminal.Services.CodeGraphQuery CodeGraphQuery { get; set; }

        /// <summary>
        /// Serializes all Code Graph reindexes (manual REST trigger + background CodeGraphWatcher)
        /// through a single global permit so the non-atomic indexer can't corrupt the cg_ tables by
        /// running two rebuilds concurrently on the shared SQLite connection.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.CodeGraphIndexCoordinator CodeGraphIndexCoordinator { get; set; }

        /// <summary>
        /// Wiki generator service — produces per-subsystem markdown articles from the code graph + code digests.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.WikiGeneratorService WikiGenerator { get; set; }

        /// <summary>
        /// Per-project git read-layer cache (HUD Git tab + dashboard widget share one
        /// <see cref="MultiTerminal.Services.GitRepoService"/> per project root).
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.GitRepoManager GitRepos { get; set; }

        /// <summary>
        /// Lists the parent + linked worktrees of a repository for the HUD Git
        /// tab's switcher. Stateless utility; one instance per broker is fine.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.WorktreeListService WorktreeList { get; set; }

        /// <summary>
        /// Per-task git worktree manager (Phase 1 worktree isolation).
        /// Created in the broker ctor since it only needs <see cref="TaskDb"/>.
        /// Lifecycle hooks in <see cref="SetTaskActive"/> and
        /// <see cref="UpdateTaskStatus"/> use this when
        /// <see cref="MultiTerminal.Services.WorktreeConfig.IsEnabled"/> is true.
        /// </summary>
        public MultiTerminal.Services.WorktreeManager Worktrees => _worktrees;

        /// <summary>
        /// Phase 4 Track 3 janitor — periodic reconciliation of
        /// <c>task_worktrees</c> rows against on-disk + git state. Wired up by
        /// <c>MainForm</c> via a <see cref="System.Threading.Timer"/>.
        /// </summary>
        public MultiTerminal.Services.WorktreeJanitorService WorktreeJanitor => _janitor;

        /// <summary>
        /// Shared resolver used by every named-agent spawn site. Returns the
        /// active task's materialized worktree path for <paramref name="terminalName"/>,
        /// or <c>null</c> when the agent has no active task, the task has no
        /// active worktree, the worktree path doesn't exist on disk, or any
        /// internal lookup throws. Callers must fall through to their default
        /// single-tree cwd on null.
        ///
        /// <para>The rule "always resolve before deciding workingDirectory at a
        /// spawn site" lives here so it can't be silently violated by a new
        /// caller. Lookup is in-memory + DB-cached; safe to call from spawn
        /// paths without measurable overhead.</para>
        /// </summary>
        public string ResolveTaskWorktreePath(string terminalName)
        {
            if (string.IsNullOrEmpty(terminalName)) return null;
            try
            {
                var activeTask = ResolveActiveTaskForAgent(terminalName);
                if (activeTask == null) return null;
                // Per-agent isolation: resolve THIS terminal's own worktree on the
                // task (canonical for the assignee, helper for a helper). Fall back
                // to the canonical worktree when the agent has no per-agent row.
                string candidate = _worktrees?.GetWorktreePathForTask(activeTask.Id, terminalName)
                                   ?? _worktrees?.GetWorktreePathForTask(activeTask.Id);
                if (string.IsNullOrEmpty(candidate) || !System.IO.Directory.Exists(candidate))
                    return null;
                DebugLogService?.Trace("ResolveTaskWorktreePath", $"'{terminalName}' -> task '{activeTask.Id}' -> '{candidate}'");
                return candidate;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("ResolveTaskWorktreePath", $"'{terminalName}' threw: {ex.Message} — falling through to main checkout");
                return null;
            }
        }

        /// <summary>
        /// Task-id-pinned variant of <see cref="ResolveTaskWorktreePath(string)"/>: return
        /// <paramref name="agentName"/>'s materialized worktree for the SPECIFIC
        /// <paramref name="taskId"/> (canonical for the assignee, helper row for a helper),
        /// or null when it doesn't exist on disk. Same per-agent resolution and
        /// <c>Directory.Exists</c> guard as the agent-keyed method, but WITHOUT re-resolving
        /// the agent's active task — the caller supplies the task it already gated on
        /// (task 0cd2c868: keeps get_active_worktree's reads pinned to the scoped task so a
        /// cross-project active task can't be substituted underneath the gate).
        /// </summary>
        public string ResolveWorktreePathForTask(string taskId, string agentName)
        {
            if (string.IsNullOrEmpty(taskId)) return null;
            try
            {
                string candidate = _worktrees?.GetWorktreePathForTask(taskId, agentName)
                                   ?? _worktrees?.GetWorktreePathForTask(taskId);
                if (string.IsNullOrEmpty(candidate) || !System.IO.Directory.Exists(candidate))
                    return null;
                return candidate;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("ResolveWorktreePathForTask", $"task '{taskId}' / '{agentName}' threw: {ex.Message} — falling through to main checkout");
                return null;
            }
        }

        /// <summary>
        /// Companion to <see cref="ResolveTaskWorktreePath"/> used by the AC7
        /// launch-root strategy. Returns the project root (main checkout) for
        /// the agent's active task, or <c>null</c> when the agent has no active
        /// task, the task has no project, or the project has no registered path.
        ///
        /// <para>Spawn sites set <c>ProcessStartInfo.WorkingDirectory = repoRoot</c>
        /// so Claude Code's launch-time permission scope AND its harness cwd-pin
        /// cover the entire repo (worktrees live inside as descendants). An
        /// in-shell <c>cd '{worktreePath}'</c> then narrows to the active
        /// worktree before <c>claude</c> starts.</para>
        /// </summary>
        public string ResolveTaskRepoRoot(string terminalName)
        {
            if (string.IsNullOrEmpty(terminalName)) return null;
            try
            {
                var activeTask = ResolveActiveTaskForAgent(terminalName);
                if (activeTask == null) return null;
                return TryGetProjectPathForTask(activeTask.Id);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("ResolveTaskRepoRoot", $"'{terminalName}' threw: {ex.Message} — falling through");
                return null;
            }
        }

        /// <summary>
        /// Idempotent backfill — materialize the active task's worktree for
        /// <paramref name="agentName"/> when the task is worktree-eligible but no
        /// worktree exists yet (task 4bcd1e24). This closes the "resume gap":
        /// before this, a worktree was created ONLY inside <see cref="SetTaskActive"/>,
        /// so a task already active on resume (carried from a prior session, or
        /// activated before <see cref="MultiTerminal.Services.WorktreeConfig.IsEnabled"/>
        /// became true) never re-ran activation and silently ran at repo root.
        /// Wiring this into the <c>get_active_worktree</c> read path (which
        /// session-start §2.5 calls for cwd reconciliation) makes worktree presence
        /// a function of ELIGIBILITY, not activation timing.
        ///
        /// <para>Safe to call on every <c>get_active_worktree</c>: when the worktree
        /// already exists it returns that path with no git work
        /// (<see cref="MultiTerminal.Services.WorktreeManager.CreateForTaskAsync(string, string, bool, string)"/>
        /// is idempotent per <c>(task, agent)</c>). It is a no-op (returns null)
        /// when the agent has no active task, the task is ineligible, the task is no
        /// longer in_progress, or creation fails — callers fall through to the main
        /// checkout exactly as before.</para>
        ///
        /// <para>Helper note: a helper is resolved by
        /// <see cref="ResolveActiveTaskForAgent"/> ONLY via its existing per-agent
        /// worktree row, so a helper always trips the "already exists" fast-path and
        /// is never backfilled here — helper worktrees are still created on helper
        /// activation. Only an assignee whose canonical worktree is missing reaches
        /// the create path.</para>
        /// </summary>
        /// <returns>The worktree path after ensuring it, or null when nothing was
        /// (or could be) materialized.</returns>
        public string EnsureWorktreeForActiveTask(string agentName)
        {
            if (string.IsNullOrEmpty(agentName)) return null;
            var activeTask = ResolveActiveTaskForAgent(agentName);
            if (activeTask == null) return null;
            return EnsureWorktreeForTask(activeTask.Id, agentName);
        }

        /// <summary>
        /// Task-id-pinned core of <see cref="EnsureWorktreeForActiveTask(string)"/>: materialize
        /// <paramref name="agentName"/>'s worktree for the SPECIFIC <paramref name="taskId"/> (backfill
        /// when eligible-but-missing), rather than re-resolving the agent's active task internally.
        ///
        /// <para>Pinning to a caller-supplied task id is the fix for the get_active_worktree cross-project
        /// divergence (task 0cd2c868): the REST endpoint resolves the agent's active task under a project
        /// scope, then hands THAT task's id here — so this no longer re-runs the unscoped
        /// <see cref="ResolveActiveTaskForAgent(string, string)"/> (whose strict-then-helper ordering could
        /// otherwise return a DIFFERENT task — the assignee's active task in another project — than the one
        /// the caller gated on). <see cref="EnsureWorktreeForActiveTask(string)"/> keeps its exact prior
        /// behavior by resolving unscoped and delegating here.</para>
        /// </summary>
        /// <param name="taskId">The task whose worktree to ensure (the caller-gated task).</param>
        /// <param name="agentName">The agent the worktree is for (per-agent isolation: canonical for the
        /// assignee, helper row for a helper).</param>
        /// <returns>The worktree path after ensuring it, or null when nothing was (or could be) materialized.</returns>
        public string EnsureWorktreeForTask(string taskId, string agentName)
        {
            if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(agentName)) return null;
            try
            {
                // Load the pinned task from cache (falling back to the DB for a task not yet loaded),
                // instead of re-resolving the agent's active task — the caller already chose the task.
                var activeTask = _taskService.GetTask(taskId) ?? _taskDb?.GetTask(taskId);
                if (activeTask == null) return null;

                // Fast-path: THIS agent already has a worktree on disk (canonical for
                // the assignee, helper for a helper). No git work, no eligibility
                // re-check needed — return it. Also the sole path a helper ever takes.
                string existing = _worktrees?.GetWorktreePathForTask(activeTask.Id, agentName)
                                  ?? _worktrees?.GetWorktreePathForTask(activeTask.Id);
                if (!string.IsNullOrEmpty(existing) && System.IO.Directory.Exists(existing))
                    return existing;

                if (!TryResolveWorktreeEligibility(activeTask, out string projectPath, out _, out _))
                    return null;

                // In the backfill path the resolving agent is the assignee (helpers
                // short-circuit on the fast-path above), but compute it from the task
                // so a fresh helper worktree is never forged under the canonical branch.
                bool isAssignee = string.IsNullOrEmpty(activeTask.Assignee)
                                  || string.Equals(activeTask.Assignee, agentName, StringComparison.OrdinalIgnoreCase);

                // Everything that decides whether to create — status, existence, and
                // the migration guard — runs UNDER the per-task lock so the check and
                // the create are atomic (Run-1 hardening: Codex security MED race; a
                // dirty check before the lock could be invalidated by edits landing
                // between the check and CreateForTaskAsync).
                lock (TaskWorktreeLock(activeTask.Id))
                {
                    // Re-check status against the LIVE cached task (not the possibly
                    // stale snapshot a helper resolves via the DB): don't materialize a
                    // worktree for a task whose teardown may have started.
                    var liveTask = _taskService.GetTask(activeTask.Id) ?? activeTask;
                    if (!string.Equals(liveTask.Status, "in_progress", StringComparison.OrdinalIgnoreCase))
                        return null;

                    // Re-check existence under the lock: a concurrent get_active_worktree
                    // may have created it since the pre-lock fast-path. Returning here
                    // (instead of re-creating) also means backfill_created fires exactly
                    // once per real creation.
                    string underLock = _worktrees?.GetWorktreePathForTask(activeTask.Id, agentName)
                                       ?? _worktrees?.GetWorktreePathForTask(activeTask.Id);
                    if (!string.IsNullOrEmpty(underLock) && System.IO.Directory.Exists(underLock))
                        return underLock;

                    // Migration guard (task 4bcd1e24, item [2]): three-state, fail-CLOSED.
                    // null = indeterminate (couldn't verify the repo-root dirty state) →
                    // refuse rather than risk splitting work. Non-empty = this task's own
                    // LINKED files are dirty at the repo root → a fresh worktree would
                    // split the work; block and tell the agent to commit first. Unrelated
                    // dirty files (.claude/project.json, other tasks) aren't linked here
                    // and never trip it. Empty = verified safe → create.
                    var attributableDirty = GetAttributableDirtyFiles(activeTask.Id, projectPath);
                    if (attributableDirty == null)
                    {
                        DebugLogService?.Error("MessageBroker", $"Worktree backfill indeterminate for task {activeTask.Id}: could not verify repo-root dirty state — failing closed.");
                        RecordActivity(new ActivityEvent
                        {
                            Terminal = activeTask.Assignee ?? agentName ?? "System",
                            Type = "worktree",
                            Action = "backfill_indeterminate",
                            Content = $"Worktree backfill skipped for '{activeTask.Title}': could not verify the repo root is safe to relocate from (git/DB read failed) — refusing rather than risk splitting work. Retry once the repo is reachable.",
                            RelatedId = activeTask.Id
                        });
                        return null;
                    }
                    if (attributableDirty.Count > 0)
                    {
                        string sample = string.Join(", ", attributableDirty.Take(5))
                                        + (attributableDirty.Count > 5 ? ", ..." : "");
                        DebugLogService?.Warning("MessageBroker", $"Worktree backfill blocked for task {activeTask.Id}: {attributableDirty.Count} linked file(s) dirty at repo root ({sample}).");
                        RecordActivity(new ActivityEvent
                        {
                            Terminal = activeTask.Assignee ?? agentName ?? "System",
                            Type = "worktree",
                            Action = "backfill_blocked",
                            Content = $"Worktree backfill skipped for '{activeTask.Title}': {attributableDirty.Count} linked file(s) have uncommitted changes at the repo root ({sample}). Commit them, then retry — a fresh worktree would split this work.",
                            RelatedId = activeTask.Id
                        });
                        return null;
                    }

                    _worktrees.CreateForTaskAsync(activeTask.Id, agentName, isAssignee, projectPath).GetAwaiter().GetResult();

                    RecordActivity(new ActivityEvent
                    {
                        Terminal = activeTask.Assignee ?? agentName ?? "System",
                        Type = "worktree",
                        Action = "backfill_created",
                        Content = $"Backfilled missing worktree for already-active task '{activeTask.Title}'.",
                        RelatedId = activeTask.Id
                    });
                }

                return _worktrees?.GetWorktreePathForTask(activeTask.Id, agentName)
                       ?? _worktrees?.GetWorktreePathForTask(activeTask.Id);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"EnsureWorktreeForTask('{taskId}','{agentName}') failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Migration-guard helper (task 4bcd1e24, item [2]): which of
        /// <paramref name="taskId"/>'s linked files (<c>link_task_file</c>) currently
        /// have uncommitted changes at the repo root (<paramref name="repoRoot"/>).
        ///
        /// <para><b>Three-state contract</b> (Run-1 hardening — Codex security/adversary
        /// HIGH: a guard must not fail open). <b>null</b> = INDETERMINATE: the dirty
        /// state could not be established (no git result, or a DB error reading links)
        /// — the caller MUST refuse the backfill rather than assume clean. <b>Empty
        /// list</b> = verified safe: tree clean, or no linked files are dirty. <b>Non-empty</b>
        /// = the task's own linked files are dirty at the repo root, so a fresh
        /// worktree would split in-progress work — the caller blocks and warns.</para>
        ///
        /// <para>Attribution is deliberately scoped to LINKED files so an unrelated
        /// dirty file (bookkeeping like <c>.claude/project.json</c>, or another task's
        /// edits) never trips the guard (explicit task requirement). ACCEPTED RESIDUAL
        /// (owner-adjudicated, pipeline Run-1): repo-root edits the agent never linked
        /// won't trip the guard either — but kanban rule 11 mandates link_task_file for
        /// every changed file, so unlinked task edits are a workflow violation, and
        /// broadening to "any non-bookkeeping dirty file" would breach the explicit
        /// don't-trip-on-unrelated-files requirement. Linked-only is the chosen design.
        /// Paths are matched
        /// by canonical absolute form (<see cref="System.IO.Path.GetFullPath(string)"/>
        /// round-trip) rather than raw prefix-stripping, so a link stored relative
        /// (anchored to the repo root, NOT the server process cwd) or with <c>..</c>
        /// segments still matches the porcelain output (mirrors <c>GitAttributionService</c>).
        /// Either side that cannot be canonicalized — a git-quoted dirty path OR a
        /// malformed non-empty linked path — yields null (indeterminate) rather than
        /// being dropped, keeping the guard fully fail-closed: any non-clean OR
        /// non-verifiable state refuses the backfill (Run-2/Run-3 hardening).</para>
        /// </summary>
        private List<string> GetAttributableDirtyFiles(string taskId, string repoRoot)
        {
            if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(repoRoot)) return null;

            List<string> dirty;
            try
            {
                dirty = _worktrees?.GetDirtyRepoRelativePathsAsync(repoRoot).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"GetAttributableDirtyFiles dirty-probe for {taskId} threw: {ex.Message}");
                return null; // indeterminate — fail closed
            }
            if (dirty == null) return null;          // git couldn't determine state — fail closed
            if (dirty.Count == 0) return new List<string>(); // verified clean — proceed

            List<MCPServer.Models.TaskFileLink> links;
            try
            {
                links = _taskDb?.GetFileLinksForTask(taskId);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"GetAttributableDirtyFiles link-read for {taskId} threw: {ex.Message}");
                return null; // can't attribute → indeterminate → fail closed
            }
            if (links == null || links.Count == 0) return new List<string>(); // nothing to attribute → proceed

            // Canonicalize the dirty (repo-relative) paths to absolute form, then
            // compare against each linked file's canonical absolute path. GetFullPath
            // collapses '..'/'.'/separator and short-name differences on both sides so
            // attribution can't be defeated by an alternate spelling.
            string fullRoot;
            try { fullRoot = System.IO.Path.GetFullPath(repoRoot); }
            catch { return null; } // can't anchor comparison → fail closed

            var dirtyAbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in dirty)
            {
                if (string.IsNullOrEmpty(d)) continue;
                try { dirtyAbs.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(fullRoot, d))); }
                catch (Exception ex)
                {
                    // A reported dirty path we cannot canonicalize (e.g. a git-quoted
                    // name with special chars that ParsePorcelainPaths preserves verbatim)
                    // means we cannot fully classify the repo's dirty set. Fail CLOSED —
                    // return indeterminate rather than silently dropping it and possibly
                    // reporting "clean" when an unclassified file is actually the task's.
                    DebugLogService?.Error("MessageBroker", $"GetAttributableDirtyFiles: undecodable dirty path '{d}' for {taskId}: {ex.Message} — indeterminate (fail closed).");
                    return null;
                }
            }
            if (dirtyAbs.Count == 0) return new List<string>();

            var hits = new List<string>();
            foreach (var link in links)
            {
                if (string.IsNullOrEmpty(link?.FilePath)) continue; // nothing to attribute — not a parse failure
                string abs;
                try
                {
                    // Anchor a RELATIVE link path to the repo root — bare GetFullPath
                    // would resolve it against the server process's cwd, which is not the
                    // task repo and would silently miss the matching porcelain entry.
                    abs = System.IO.Path.IsPathRooted(link.FilePath)
                        ? System.IO.Path.GetFullPath(link.FilePath)
                        : System.IO.Path.GetFullPath(System.IO.Path.Combine(fullRoot, link.FilePath));
                }
                catch (Exception ex)
                {
                    // Symmetric with the dirty-path side: a non-empty linked path we
                    // cannot canonicalize means we cannot tell whether that linked file
                    // is among the dirty set, so the attribution result is not fully
                    // verifiable — fail CLOSED (indeterminate) rather than skip it and
                    // risk reporting "clean".
                    DebugLogService?.Error("MessageBroker", $"GetAttributableDirtyFiles: undecodable link path '{link.FilePath}' for {taskId}: {ex.Message} — indeterminate (fail closed).");
                    return null;
                }
                if (dirtyAbs.Contains(abs)) hits.Add(link.FilePath);
            }
            return hits;
        }

        /// <summary>
        /// Resolve a task id to its project's filesystem path, going through
        /// the cached <c>_tasks</c> + <c>_projects</c> dictionaries. Returns
        /// null when the task is unknown, has no project, or the project has
        /// no path. Used by the janitor's project-path resolver delegate.
        /// </summary>
        public string TryGetProjectPathForTask(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return null;
            var task = _taskService.GetTask(taskId);
            if (task == null) return null;
            if (string.IsNullOrEmpty(task.ProjectId)) return null;
            if (!_projects.TryGetValue(task.ProjectId, out var project)) return null;
            return string.IsNullOrEmpty(project.Path) ? null : project.Path;
        }

        /// <summary>
        /// The project's configured <c>git_default_branch</c> for a task, or <c>null</c>
        /// when none is configured. Public counterpart of <see cref="ResolveConfiguredTrunk"/>
        /// for the janitor's read-only pending-merge scan (task 0d7c3446).
        /// </summary>
        /// <remarks>
        /// <para>The janitor needs the SAME trunk the merge path would use. Detection alone
        /// resolves nothing on a repo with an unconventional trunk name or more than one
        /// non-task branch — precisely the repos this configuration exists to serve — and a
        /// scan that cannot resolve trunk skips every record and reports permanently partial.</para>
        /// <para><b>Exceptions propagate, deliberately.</b> <see cref="ResolveConfiguredTrunk"/>
        /// fails closed rather than swallowing a DB error to null, because a swallowed error
        /// on the authoritative trust boundary silently downgrades to a heuristic. In the scan
        /// this delegate runs inside the per-record try, so a throw counts that record as
        /// SKIPPED and degrades the scan to partial — which is the same honest outcome.</para>
        /// </remarks>
        public string TryGetConfiguredTrunkForTask(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return null;
            var task = _taskService.GetTask(taskId);
            return task == null ? null : ResolveConfiguredTrunk(task);
        }

        /// <summary>
        /// Phase 2 attribution overlays for the HUD Git tab — file-level agent +
        /// active-task linkage + pipeline status. Backed by <see cref="TaskDb"/>.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.GitAttributionService GitAttribution { get; set; }

        /// <summary>
        /// Per-(project, branch) outcome metadata for the HUD Git tree.
        /// Set via MainForm wire-up (mirrors <see cref="GitAttribution"/> pattern;
        /// REST controllers receive their own DI-resolved instance — both share
        /// the SQLite connection and fire events through this same broker).
        /// </summary>
        public MultiTerminal.Services.BranchMetadataService BranchMetadata { get; set; }

        /// <summary>
        /// A pane's finished reply (docId, text), for speaking aloud (ticket 733eeaf4). Set by MainForm; called on a
        /// request thread. Never log the text.
        /// </summary>
        public Action<string, string> SpokenReplyReceived { get; set; }

        /// <summary>
        /// Phase 4b auto-link service (task d42423e3 D3) — consults registered
        /// <see cref="MultiTerminal.Services.IChangelogParser"/> implementations
        /// to attribute working-tree files to kanban tasks before they land in
        /// the HUD Git "Needs a quick task" bucket. Set via MainForm wire-up;
        /// null when no parsers are registered (auto-link becomes a no-op).
        /// </summary>
        public MultiTerminal.Services.ChangelogAttributionService ChangelogAttribution { get; set; }

        /// <summary>
        /// Project service for managing .claude/project.json files.
        /// Set via DI after broker is created.
        /// </summary>
        public MultiTerminal.Services.ProjectService ProjectService { get; set; }

        /// <summary>
        /// Initialize the message broker and load persisted tasks and projects.
        /// </summary>
        /// <summary>
        /// Shared per-session token accumulator for the terminal token meter (task f2702f69).
        /// Singleton so both the terminal poll loop (which feeds it transcript lines) and the
        /// REST stats controller (which reads snapshots) see the same totals.
        /// </summary>
        public MultiTerminal.Services.TokenMeterService TokenMeter { get; } = new MultiTerminal.Services.TokenMeterService();

        public MessageBroker()
        {
            // NOTE: DebugLogService is a DI-set property wired post-construction (MainForm ~499), so it
            // is null throughout this ctor. The pre-sweep Trace.WriteLine "Constructor START / creating
            // TaskDatabase" breadcrumbs here would now be permanent no-ops — dropped rather than left as
            // dead code that reads like it logs. A hard TaskDatabase failure still surfaces (re-thrown).
            try
            {
                _taskDb = new TaskDatabase();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to create TaskDatabase: {ex.Message}", ex);
            }

            // A closed pane's late rows are refused only while no LIVE terminal holds its name, asked
            // at refusal time (task 891488b3). Only invoked post-construction, when rows arrive.
            AgentAttention.LiveNameProbe = IsAgentNameHeldByLiveTerminal;

            // Route notable worktree events (e.g. a partial-prune strand,
            // task 248cc2ce) to the activity feed. The lambda captures `this`
            // but is only invoked post-construction (at prune time), so it is
            // safe to wire here. Keeps WorktreeManager free of any broker /
            // MCPServer dependency.
            _worktrees = new MultiTerminal.Services.WorktreeManager(
                _taskDb,
                (action, content, relatedId) => RecordActivity(new ActivityEvent
                {
                    Terminal = "Worktree",
                    Type = "worktree",
                    Action = action,
                    Content = content,
                    RelatedId = relatedId,
                }));
            _autoCommit = new MultiTerminal.Services.WorktreeAutoCommitService(_taskDb);
            _merge = new MultiTerminal.Services.WorktreeMergeService(_taskDb);
            _janitor = new MultiTerminal.Services.WorktreeJanitorService(_taskDb);

            // Task cache/CRUD owner (ticket e7e89f4b). `this` is the ITaskServiceHost — event raising,
            // activity/inbox, project resolution and worktree lifecycle route back through the broker.
            _taskService = new TaskService(_taskDb, this);

            // Profile cache/CRUD owner (ticket 86f3fd21, second region). `this` is the IProfileServiceHost —
            // event raising + IsTemporaryAgent route back through the broker.
            _profileService = new ProfileService(_taskDb, this);

            // Registration-write chain (task cd0c3383). `this` is the IDeferredGatedWriteHost: liveness,
            // the offline write for a name that went away, and logging.
            _registrationWrites = new DeferredGatedWriteChain(this, "MessageBroker.RegisterTerminal");

            try
            {
                _projectDb = new ProjectDatabase();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to create ProjectDatabase: {ex.Message}", ex);
            }

            try
            {
                _messageQueueDb = new MessageQueueDatabase();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to create MessageQueueDatabase: {ex.Message}", ex);
            }

            try
            {
                _taskService.LoadPersistedTasks();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load persisted tasks: {ex.Message}", ex);
            }

            try
            {
                LoadPersistedProjects();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load persisted projects: {ex.Message}", ex);
            }

            try
            {
                // Set all profiles to offline before loading them (clean slate on startup)
                _taskDb.SetAllProfilesOffline();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to set profiles offline: {ex.Message}", ex);
            }

            try
            {
                _profileService.LoadPersistedProfiles();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load persisted profiles: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Logs a trace message to both Debug output and DebugLogService (if available).
        /// </summary>
        private void LogTrace(string message)
        {
            DebugLogService?.Trace("MessageBroker", message);
        }

        /// <summary>
        /// Logs an info message to both Debug output and DebugLogService (if available).
        /// </summary>
        private void LogInfo(string message)
        {
            DebugLogService?.Info("MessageBroker", message);
        }

        /// <summary>
        /// Null-safe leading slice of a message body, for log lines only.
        /// </summary>
        /// <remarks>
        /// Three log sites used to inline <c>content.Substring(0, Math.Min(n, content.Length))</c>,
        /// which NREs on a null body. On the send path that turned a caller's malformed request
        /// into an opaque HTTP 500 (ticket f6800613). The send path now rejects null/empty before
        /// logging, but routing this through one helper keeps a future log line from
        /// reintroducing the same crash — the failure mode is a logging statement taking down a
        /// request, which is never worth risking twice.
        /// </remarks>
        private static string Preview(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            return text.Length <= max ? text : text.Substring(0, max);
        }

        /// <summary>
        /// Logs an error message to both Debug output and DebugLogService (if available).
        /// </summary>
        private void LogError(string message)
        {
            DebugLogService?.Error("MessageBroker", message);
        }

        /// <summary>
        /// Logs a warning to DebugLogService (if available).
        /// </summary>
        private void LogWarning(string message)
        {
            DebugLogService?.Warning("MessageBroker", message);
        }

        /// <summary>
        /// Resilient event dispatch (P5 / ticket 1df2a534). Snapshots the event's invocation list and
        /// invokes each subscriber inside its OWN try/catch, so a single throwing subscriber can no
        /// longer abort delivery to the remaining subscribers — nor bubble its exception back into the
        /// REST/MCP call that happened to raise the event. Every bare event-raise in this class routes
        /// through here instead of calling the delegate directly.
        ///
        /// <para><b>Snapshot semantics:</b> <see cref="System.Delegate.GetInvocationList"/> is captured
        /// once up front, so a subscriber that unsubscribes mid-dispatch still receives this raise and a
        /// subscriber added mid-dispatch does not — the standard, race-free raise contract. Passing the
        /// event field by value also means a later handler cannot see a delegate mutated by an earlier
        /// one.</para>
        /// </summary>
        /// <typeparam name="T">The event args type (all MessageBroker events are <c>EventHandler&lt;T&gt;</c>).</typeparam>
        /// <param name="handler">The event delegate — pass the event field directly; null means no subscribers.</param>
        /// <param name="args">The event args forwarded to every subscriber.</param>
        /// <param name="source">Auto-filled with the raising member's name for diagnostics; do not pass explicitly.</param>
        private void RaiseSafe<T>(EventHandler<T> handler, T args, [System.Runtime.CompilerServices.CallerMemberName] string source = "")
        {
            if (handler == null)
            {
                return;
            }

            foreach (EventHandler<T> subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(this, args);
                }
                catch (Exception ex)
                {
                    // One bad subscriber must not starve the others (P5). Log and keep dispatching.
                    LogError($"RaiseSafe: subscriber threw dispatching {typeof(T).Name} from {source}: {ex}");
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        // ITaskServiceHost — the narrow collaborator surface TaskService (ticket e7e89f4b) reaches back
        // through. Event raisers keep the Task* events declared on the broker so subscribers are untouched;
        // the remaining members delegate to the broker's own region implementations (activity, inbox,
        // notifications, project resolution, worktree lifecycle, attachments). Methods already public on
        // the broker (RecordActivity, CreateInboxNotification, NotifyReportSaved, NotifyHelperAdded,
        // NotifyHelpRequested, TryNormalizeProjectId) implement their interface members implicitly.
        // ─────────────────────────────────────────────────────────────────────────────────────────
        void ITaskServiceHost.RaiseTasksUpdated(List<KanbanTask> tasks) => RaiseSafe(TasksUpdated, tasks);
        void ITaskServiceHost.RaiseTaskClaimed(TaskClaimedEventArgs args) => RaiseSafe(TaskClaimed, args);
        void ITaskServiceHost.RaiseTaskActiveChanged(TaskActiveChangedEventArgs args) => RaiseSafe(TaskActiveChanged, args);

        // Stamped with source "TaskService" so the extracted service's log lines are attributable to
        // it, not the broker (these back the TaskService logging conversion in c425e3a2).
        void ITaskServiceHost.LogError(string message) => DebugLogService?.Error("TaskService", message);
        void ITaskServiceHost.LogWarning(string message) => DebugLogService?.Warning("TaskService", message);
        void ITaskServiceHost.LogInfo(string message) => DebugLogService?.Info("TaskService", message);
        void ITaskServiceHost.LogTrace(string message) => DebugLogService?.Trace("TaskService", message);

        string ITaskServiceHost.NormalizeProjectId(string raw) => NormalizeProjectId(raw);
        bool ITaskServiceHost.TryResolveWorktreeEligibility(KanbanTask task, out string projectPath, out string canonicalProjectId, out string skipReason)
            => TryResolveWorktreeEligibility(task, out projectPath, out canonicalProjectId, out skipReason);
        bool ITaskServiceHost.TryGetProject(string projectId, out Project project) => _projects.TryGetValue(projectId, out project);
        bool ITaskServiceHost.IsTemporaryAgent(string name) => IsTemporaryAgent(name);

        MultiTerminal.Services.WorktreeManager ITaskServiceHost.Worktrees => _worktrees;
        MultiTerminal.Services.WorktreeAutoCommitService ITaskServiceHost.AutoCommit => _autoCommit;
        MultiTerminal.Services.WorktreeMergeService ITaskServiceHost.Merge => _merge;
        object ITaskServiceHost.TaskWorktreeLock(string taskId) => TaskWorktreeLock(taskId);
        WorktreePruningEventArgs ITaskServiceHost.FireWorktreePruning(string taskId, string worktreePath, string repoRoot, string agentName)
            => FireWorktreePruning(taskId, worktreePath, repoRoot, agentName);
        TaskDoneMergeOutcome ITaskServiceHost.PerformPostPruneMergeAndFireReady(string taskId, KanbanTask task, string projectPath, string worktreePath)
            => PerformPostPruneMergeAndFireReady(taskId, task, projectPath, worktreePath);
        bool ITaskServiceHost.CommitAndIntegrateHelpers(KanbanTask task, string repoRoot, out List<string> integratedBranches)
            => CommitAndIntegrateHelpers(task, repoRoot, out integratedBranches);

        void ITaskServiceHost.CleanupTaskAttachments(string taskId) => CleanupTaskAttachments(taskId);

        // IProfileServiceHost — the narrow collaborator surface ProfileService (ticket 86f3fd21, second
        // region) reaches back through. The ProfilesUpdated event STAYS declared on the broker; the service
        // raises it via this wrapper → RaiseSafe. Logs are stamped "ProfileService" (mirrors the TaskService
        // retag, so a moved log line no longer misattributes to [MessageBroker]).
        void IProfileServiceHost.RaiseProfilesUpdated(List<TeamMemberProfile> profiles) => RaiseSafe(ProfilesUpdated, profiles);
        void IProfileServiceHost.LogError(string message) => DebugLogService?.Error("ProfileService", message);
        void IProfileServiceHost.LogInfo(string message) => DebugLogService?.Info("ProfileService", message);
        bool IProfileServiceHost.IsTemporaryAgent(string name) => IsTemporaryAgent(name);

        /// <summary>
        /// Load projects from the database into memory.
        /// </summary>
        private void LoadPersistedProjects()
        {
            try
            {
                var projects = _projectDb.GetAllProjects();
                // Write-path bypass (P5): startup bootstrap seed from the DB, not a mutation (see LoadPersistedTasks).
                foreach (var project in projects)
                {
                    _projects.TryAdd(project.Id, project);
                }
                DebugLogService?.Info("MessageBroker", $"Loaded {projects.Count} projects from database");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to load projects: {ex.Message}");
            }
        }

        // Serializes the whole registration DECISION — every name/docId lookup, the gate (4) proof
        // check, and the row mutation or mint that follows from it. One lock for all callers, because
        // the decision is a check-then-act over shared state and the act is only correct if nothing
        // moved in between.
        //
        // ⚠️ It used to say: "Only covers the narrow critical section where a racing launch could
        // choose the same candidate suffix; the regular RegisterTerminal path is unaffected." That
        // sentence WAS the defect, written down as a design note. RegisterTerminal is the path gate (4)
        // guards, and it held no lock at all: two callers registering the same free name both read
        // existingByName == null, both skipped the gate, and both TryAdd'd a row — because the mint is
        // keyed on a fresh Guid, so TryAdd cannot collide and provides no mutual exclusion on the NAME.
        // Delivery then resolves by FirstOrDefault-over-name and picks arbitrarily, while reporting
        // success. Found independently by three pipeline gates (Run 5); the "fail-closed" duplicate-name
        // rejection this ticket exists to add was not closed against a second process.
        //
        // ⚠️ THE LOCK MUST NOT COVER SIDE EFFECTS. RaiseSafe(TerminalRegistered, ...) fans out to
        // WinForms handlers that marshal to the UI thread, and the profile calls write SQLite. Holding a
        // process-wide lock across either is a deadlock: a handler waiting on the UI thread while the UI
        // thread waits for this lock. All three gates recommended locking "from the lookup through the
        // TryAdd", which taken literally spans exactly that. So the decision runs here and the side
        // effects run in ApplyRegistrationSideEffects AFTER release — see RegisterTerminal.
        //
        // Monitor is reentrant, so RegisterTerminalUnique can keep holding this across
        // FindUniqueCandidate + RegisterTerminal and get the atomic pair it always wanted; that pair is
        // now genuinely atomic, because the inner call no longer runs unsynchronized.
        private readonly object _registrationLock = new object();

        // Corroboration ledger for refused channel-port reports (task c9285d2a item 10, cycle 1).
        //
        // WHY THIS EXISTS RATHER THAN A COUNTER ON THE INCUMBENT'S ROW. Run 4 established that a
        // refusal cannot be attributed to the row it names — that is what a refusal IS — and narrowed
        // the count with "and the incumbent holds no route". Live testing on 2026-09-09 showed the
        // narrowing is not enough: a healthy terminal has NO route for the few seconds between its own
        // register_terminal and its channel server's port report (measured 7.0s for an MT-launched
        // terminal, 2.4s and 2.1s for adopted ones), and any stranger's name claim arriving in that
        // window marked it dead. Permanently, because the reset needs an accepted port report and a
        // healthy server's heartbeat is drift-gated so it never sends another one.
        //
        // The fix is to stop writing to the incumbent on a single refusal at all, and to discriminate
        // on a property the two cases genuinely differ in rather than on a proxy:
        //
        //   the real condition REPEATS  — an old channel server whose reports are refused never gets
        //                                 its port into the roster, so the drift gate never silences
        //                                 it and it re-reports the SAME port every ~30s, indefinitely;
        //   the false positive DOES NOT — a stranger's name claim is one-shot.
        //
        // So a refusal is recorded here, keyed on the (name, port) pair the caller presented, and only
        // once the same pair has been refused CorroborationThreshold times inside the window does
        // anything land on the row. (name, port) is a safe key without the pid: a port has one owning
        // process, and an old channel server presents neither nonce nor pid, so the pid is exactly what
        // is unavailable in the population this signal exists to detect.
        //
        // COST, stated honestly: the genuine signal is delayed by one heartbeat (~30s) rather than
        // firing on the first refusal. That is the price of not crying dead on a terminal that is
        // merely three seconds old, and it is the right trade — a health field that fires when nothing
        // is wrong trains its reader to ignore it, which is worse than no field.
        //
        // Guarded by _registrationLock: every read and write below happens inside DecideRegistration,
        // which the class contract requires to be called with that lock held. A plain Dictionary is
        // therefore correct; a ConcurrentDictionary would not make the read-modify-write atomic anyway.
        private readonly Dictionary<string, PortRefusalRecord> _portRefusalLedger =
            new Dictionary<string, PortRefusalRecord>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Refusals must reach this count inside <see cref="ChannelPortRefusalWindow"/> before a row is marked.</summary>
        private const int ChannelPortRefusalCorroborationThreshold = 2;

        /// <summary>
        /// How long a refusal stays eligible to corroborate a later one. Comfortably wider than the
        /// channel server's ~30s re-report interval (so a genuinely skewed server corroborates on its
        /// next heartbeat) and far narrower than MT's uptime (so two unrelated one-shot claims hours
        /// apart never add up to a false verdict).
        /// </summary>
        private static readonly TimeSpan ChannelPortRefusalWindow = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Maximum LIVE refusal records. Time-based expiry does not bound the working set — everything
        /// created inside one window is live at once — so this is what actually bounds memory, and what
        /// stops a caller-influenced key space from growing the dictionary that the refusal path walks
        /// under the process-wide registration lock. Generous relative to any honest workload: it is
        /// 100 ports x ~5 simultaneously-failing terminals, and real deployments run a handful.
        /// </summary>
        private const int ChannelPortRefusalLedgerCap = 512;

        /// <summary>Longest name fragment used in a ledger key; the port is already range-checked, the name is not.</summary>
        private const int LedgerKeyNameClamp = 128;

        /// <summary>One (name, port) pair's refusal history inside the current window.</summary>
        private sealed class PortRefusalRecord
        {
            public int Count { get; set; }

            public DateTime FirstAtUtc { get; set; }

            public DateTime LastAtUtc { get; set; }
        }

        /// <summary>
        /// Returns a name safe to use for a fresh terminal registration.
        ///
        /// If <paramref name="requested"/> is not currently held by any connected
        /// terminal, returns it unchanged. Otherwise appends a numeric suffix
        /// (<c>-2</c>, <c>-3</c>, ...) until it finds one that's free.
        ///
        /// NOTE: This is a preflight check only — the returned name is NOT
        /// reserved. If callers have a concurrency concern (e.g. two Codex
        /// launches with the same default-agent name), they must use
        /// <see cref="RegisterTerminalUnique"/> instead, which probes and
        /// registers atomically under a broker-level lock.
        /// </summary>
        public string GetUniqueNameFor(string requested)
        {
            if (string.IsNullOrWhiteSpace(requested)) return requested;
            return FindUniqueCandidate(requested);
        }

        /// <summary>
        /// Probes for a unique name AND registers the terminal with it in a single
        /// atomic critical section. Use this (not GetUniqueNameFor + RegisterTerminal
        /// in two steps) when two concurrent callers could race on the same
        /// requested name — e.g. two Codex launches each using the per-user
        /// Codex default-agent setting.
        ///
        /// The returned <see cref="RegisterResult"/> carries the actual name used
        /// (via <see cref="TerminalInfo.Name"/> on the broker record — callers that
        /// need to surface the final name to other code paths should read it from
        /// the broker or from the result's <c>TerminalId</c> lookup).
        /// </summary>
        public RegisterResult RegisterTerminalUnique(
            string requested,
            out string resolvedName,
            string docId = null,
            bool isTeamLead = false,
            int? channelPort = null,
            string nonce = null)
        {
            if (string.IsNullOrWhiteSpace(requested))
            {
                resolvedName = requested;
                return RegisterTerminal(requested, docId, isTeamLead, channelPort, nonce);
            }

            // "Unassigned" is a deliberate shared sentinel — multiple anonymous
            // terminals are allowed to share it. Suffixing would break that.
            if (requested.Equals("Unassigned", StringComparison.OrdinalIgnoreCase))
            {
                resolvedName = requested;
                return RegisterTerminal(requested, docId, isTeamLead, channelPort, nonce);
            }

            // Decide under the lock, apply side effects after it. Calling RegisterTerminal here instead
            // would LOOK fine — Monitor is reentrant so the inner lock succeeds — but reentrancy means
            // the inner release does NOT release: RegisterTerminal's event dispatch and profile writes
            // would run while this outer lock is still held, which is the exact deadlock the split was
            // made to avoid. Reaching for DecideRegistration directly is what keeps the atomic
            // find-candidate-then-register pair honest AND the side effects outside.
            string resolved = null;
            var result = DecideAndApplyRegistration(
                () =>
                {
                    resolved = FindUniqueCandidate(requested);
                    return DecideRegistration(resolved, docId, isTeamLead, channelPort, nonce, null);
                },
                () => resolved ?? requested,
                receivedTimestamp: null);
            resolvedName = resolved;
            return result;
        }

        /// <summary>
        /// Core uniqueness scan shared by <see cref="GetUniqueNameFor"/> and
        /// <see cref="RegisterTerminalUnique"/>. Returns the requested name
        /// unchanged if free; otherwise appends the first free numeric suffix.
        /// </summary>
        private string FindUniqueCandidate(string requested)
        {
            bool IsHeld(string candidate) => _terminals.Values.Any(t =>
                t.IsConnected &&
                !string.IsNullOrEmpty(t.Name) &&
                t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));

            if (!IsHeld(requested)) return requested;

            // Arbitrary cap — if we've actually got 998 connected terminals sharing
            // a base name, something else is wrong and a numeric suffix won't help.
            const int MaxUniqueNameSuffixAttempts = 1000;
            for (int i = 2; i < MaxUniqueNameSuffixAttempts; i++)
            {
                string candidate = $"{requested}-{i}";
                if (!IsHeld(candidate))
                    return candidate;
            }

            return $"{requested}-{Guid.NewGuid().ToString("N").Substring(0, 4)}";
        }

        /// <summary>
        /// Returns the name of the CONNECTED terminal registered from the given Claude Code process
        /// id, or null when none is (task c9285d2a).
        /// <para>This is how a channel server that started with no identity discovers the name its own
        /// session has since claimed. It resolves on OwnerPid rather than anything the caller asserts
        /// about itself, so a process can only ever find the row belonging to its own parent.</para>
        /// <para>Returns the NAME only. The launch nonce is never exposed here — see
        /// <see cref="TerminalInfo.LaunchNonce"/> for why disclosing it would collapse proof-of-origin
        /// into a bearer token.</para>
        /// </summary>
        /// <remarks>
        /// <para>DETERMINISM (pipeline Run 1). One Claude process can own SEVERAL connected rows — a
        /// subagent shares its parent's MCP server process, and a rename creates a second row while the
        /// first is still connected — and every row that session creates is stamped with the same pid.
        /// <c>FirstOrDefault</c> over <c>ConcurrentDictionary.Values</c> has unspecified ordering, so an
        /// unbound channel server could adopt the WRONG name and answer another agent's messages. This
        /// method already documents that exact hazard for the "Unassigned" sentinel a few hundred lines
        /// below; the lesson was learned here and originally not applied to this lookup.</para>
        /// <para>So: temporary agent rows are excluded (they are never the session's real identity), the
        /// newest row wins among what remains, and a genuine tie between two non-temporary rows returns
        /// NULL rather than guessing. Refusing to answer keeps the channel server unbound, which is the
        /// safe state — it registers no port and answers nothing.</para>
        /// <para>LIVENESS: the pid must still name the process it was bound to. See
        /// <see cref="TerminalInfo.OwnerStartTime"/>.</para>
        /// </remarks>
        public string GetTerminalNameByOwnerPid(int ownerPid)
        {
            if (ownerPid <= 0) return null;

            var candidates = _terminals.Values
                .Where(t => t.IsConnected
                            && t.OwnerPid.HasValue
                            && t.OwnerPid.Value == ownerPid
                            && ResolveOwnerLiveness(t) != OwnerLiveness.Dead
                            && !IsTemporaryAgent(t.Name)

                            // "Unassigned" is the deliberate shared sentinel, never anyone's identity
                            // (see RegisterTerminalUnique). Handing it back would let a channel server
                            // bind the placeholder name and start answering for it.
                            && !t.Name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase))

                            // Ordered by when the OWNER was bound, not by LastActiveAt: the latter is
                            // an activity clock that SendMessage/Broadcast bump on the
                            // sender's row, so "newest wins" could run backwards after ordinary
                            // traffic and resolve to a stale identity.
                .OrderByDescending(t => t.OwnerBoundAt ?? DateTime.MinValue)
                .ToList();

            if (candidates.Count == 0) return null;

            // ⚠️ MORE THAN ONE CANDIDATE IS AMBIGUOUS, FULL STOP — it is not "ambiguous only when the
            // timestamps happen to be equal" (Run 6, cross-model adversary HIGH).
            //
            // The previous cut returned null ONLY on an exact OwnerBoundAt tie and otherwise handed
            // back the newest. Two rows bound at the same tick is a measure-zero event; two real rows
            // under one owner pid with DIFFERENT bind times is the ordinary case — a rename leaves the
            // old row still connected, and subagents share the parent's MCP server process. So the
            // guard fired essentially never and the guess fired essentially always, which is the exact
            // opposite of what item 9 SAID it did: "return null rather than guess if more than one
            // non-temporary row remains". The code and its own stated rule had diverged.
            //
            // Why guessing is not an acceptable default here: delivery is keyed on NAME
            // (multiterminal-channel.mjs isAddressedToMe), so a wrong answer does not degrade — it
            // binds a channel server to somebody else's identity and silently delivers their messages
            // to it. Refusing costs an unbound caller that retries on its next poll; guessing costs a
            // misrouted conversation that nothing reports.
            //
            // The ordering above is now only for a deterministic, readable log line.
            if (candidates.Count > 1)
            {
                string names = string.Join(", ", candidates.Select(c => $"'{c.Name}'"));
                DebugLogService?.Warning("MessageBroker", $"GetTerminalNameByOwnerPid({ownerPid}): {candidates.Count} connected non-temporary rows share this owner pid ({names}). Refusing to guess — the caller stays unbound and will retry. Binding one of these would hand it another terminal's messages, because delivery is keyed on name.");
                return null;
            }

            return candidates[0].Name;
        }

        /// <summary>
        /// True when the row's <see cref="TerminalInfo.OwnerPid"/> still names the very process
        /// incarnation it was bound to (task c9285d2a, pipeline Run 1).
        /// <para>Two defects converge on this check. (1) An adopted row is NEVER marked disconnected —
        /// its session has no docId for <c>UnregisterTerminal</c>, and the SessionEnd hook that would
        /// POST /api/messaging/disconnect early-returns when MULTITERMINAL_NAME is unset, which is the
        /// defining property of an adopted session. The liveness reaper (task d1151661) now disconnects
        /// such a row, but only every ~30s and only when MainForm hosts it, so this check is still what
        /// decides the name at registration time. Without it the row blocks the name until the next
        /// sweep, or forever where no reaper runs, and gate (4) refuses the name's real owner on
        /// their next session — the gate locking out exactly who it exists to protect. (2) Windows
        /// recycles pids, so a bare integer match would let an unrelated process inherit a dead
        /// session's claim.</para>
        /// <para>Comparing the start time as well pins the pid to one incarnation. A row whose owner is
        /// gone reports FALSE and is treated as unheld, which releases the name.</para>
        /// </summary>
        /// <remarks>
        /// ⚠️ Run 2 correction: "cannot verify" is NOT "dead". The first cut collapsed every failure —
        /// no such process, exited, AND access-denied — into a single false, so a `Win32Exception`
        /// (MT unelevated while claude is elevated, a protected process, a cross-session pid) made a
        /// LIVE owner read as a corpse and SILENTLY released its name to the next claimant. Three
        /// states, not two: only <see cref="OwnerLiveness.Dead"/> releases a name.
        /// </remarks>
        private enum OwnerLiveness
        {
            /// <summary>The row names no owner at all — nothing holds it.</summary>
            Unowned,

            /// <summary>The pid names the very process incarnation it was bound to.</summary>
            Alive,

            /// <summary>The process is gone, or the pid was recycled onto a different one.</summary>
            Dead,

            /// <summary>
            /// A process with that pid exists but its identity could not be confirmed (access denied).
            /// The row stays HELD — releasing on an unverifiable read is how a live session loses its
            /// name — but the degraded check falls back to bare pid equality so the legitimate owner,
            /// who knows the pid, is not locked out either.
            /// </summary>
            Unknown,
        }

        /// <summary>
        /// Records one refused port report and returns how many times this exact (name, port) pair has
        /// been refused inside the current window — the caller compares that against
        /// <see cref="ChannelPortRefusalCorroborationThreshold"/>. Task c9285d2a item 10, cycle 1.
        /// </summary>
        /// <remarks>
        /// The window is measured from the FIRST refusal in the run, not the most recent, so a caller
        /// retrying forever cannot hold a run open indefinitely by sliding the deadline ahead of itself.
        /// A run that ages out simply starts a new one; nothing is lost, because the condition being
        /// detected re-reports every ~30s and will re-corroborate almost immediately.
        /// MUST be called with <see cref="_registrationLock"/> held.
        /// </remarks>
        private int RecordPortRefusal(string name, int port)
        {
            DateTime now = DateTime.UtcNow;
            string key = LedgerKey(name, port);

            if (!_portRefusalLedger.TryGetValue(key, out PortRefusalRecord record)
                || now - record.FirstAtUtc > ChannelPortRefusalWindow)
            {
                record = new PortRefusalRecord { Count = 0, FirstAtUtc = now };
                _portRefusalLedger[key] = record;
            }

            record.Count++;
            record.LastAtUtc = now;

            // ⚠️ BOUND THE LEDGER, AND DO NOT SCAN IT ON EVERY REFUSAL (Run 6, Codex security MEDIUM).
            //
            // The first cut called PrunePortRefusals on every single refusal, which walks the WHOLE
            // dictionary — while holding _registrationLock, the process-wide lock that serializes every
            // registration decision. Since the keys are built from caller-supplied name and port, a
            // local caller could enumerate 8800-8899 across many names to grow the dictionary and make
            // each subsequent refusal scan all of it, turning an unauthenticated local endpoint into
            // lock-contention DoS against legitimate terminal registration and channel binding.
            //
            // Time-based expiry alone does not bound the WORKING SET: everything created inside a
            // 5-minute window is live at once. So the cap is what bounds memory, and the scan now runs
            // only when the cap is exceeded rather than on every call — expired records are inert in
            // the meantime (a refusal landing on one resets it), so leaving them costs nothing but
            // space we have already capped.
            if (_portRefusalLedger.Count > ChannelPortRefusalLedgerCap)
            {
                PrunePortRefusals(now);

                // Still over after dropping the expired ones: the pressure is live, not stale, which is
                // the shape a deliberate flood takes. Evict oldest-first. That preferentially discards
                // runs nearest to ageing out anyway, and a genuine dead channel re-reports every ~30s,
                // so a wrongly-evicted real signal re-corroborates on its next heartbeat. Losing a
                // health signal for one heartbeat is a far better failure than unbounded growth on the
                // registration hot path.
                if (_portRefusalLedger.Count > ChannelPortRefusalLedgerCap)
                {
                    EvictOldestPortRefusals(_portRefusalLedger.Count - ChannelPortRefusalLedgerCap);
                }
            }

            return record.Count;
        }

        /// <summary>
        /// Drops every refusal record for a name. Called when a port report is ACCEPTED, so recovery
        /// clears the evidence and not merely the verdict. MUST be called with
        /// <see cref="_registrationLock"/> held.
        /// </summary>
        private void ClearPortRefusals(string name)
        {
            string prefix = LedgerKeyPrefix(name);
            var stale = _portRefusalLedger.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (string key in stale)
                _portRefusalLedger.Remove(key);
        }

        /// <summary>
        /// The ledger key for one (name, port) pair: a bounded prefix of the name PLUS a hash of the
        /// whole name, so the key is size-limited without becoming ambiguous.
        /// </summary>
        /// <remarks>
        /// ⚠️ THE HASH IS NOT DECORATION — truncation alone was a false-corroboration path (Run 6,
        /// cross-model adversary). Clamping to a prefix made two distinct names sharing that prefix
        /// share one record, so terminal A's FIRST refusal could serve as terminal B's CORROBORATING
        /// SECOND and mark B dead off a single one-shot refusal. The comment here previously called that
        /// collision "acceptable for a health counter"; it is not, because it manufactures exactly the
        /// false positive the corroboration rule exists to prevent — the defect item 10 was sent back to
        /// coding for in the first place. Registration names arrive from an unauthenticated local
        /// endpoint, so colliding names are a thing a caller can choose, not merely an unlucky accident.
        /// The prefix is retained only so the key stays readable in a debugger.
        /// </remarks>
        private static string LedgerKey(string name, int port) => $"{LedgerNameIdentity(name)}|{port}";

        /// <summary>
        /// The prefix matching every key for a name. MUST derive the identity identically to
        /// <see cref="LedgerKey"/> — a prefix built differently would match nothing, silently leaving a
        /// recovered terminal's history behind and letting it corroborate against a later refusal.
        /// </summary>
        private static string LedgerKeyPrefix(string name) => LedgerNameIdentity(name) + "|";

        /// <summary>Bounded, collision-resistant identity for a terminal name.</summary>
        private static string LedgerNameIdentity(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;

            string prefix = name.Length <= LedgerKeyNameClamp ? name : name.Substring(0, LedgerKeyNameClamp);

            // Short names are already unambiguous; skip the hash so the common key stays exactly the
            // readable "Alice|8801" it was.
            if (name.Length <= LedgerKeyNameClamp) return prefix;

            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] digest = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name));
            return prefix + "#" + Convert.ToHexString(digest, 0, 8);
        }

        /// <summary>
        /// Drops the <paramref name="count"/> oldest records by <see cref="PortRefusalRecord.FirstAtUtc"/>.
        /// Only ever called when the ledger is over <see cref="ChannelPortRefusalLedgerCap"/> AFTER
        /// expiry pruning, i.e. when the pressure is live rather than stale. MUST be called with
        /// <see cref="_registrationLock"/> held.
        /// </summary>
        private void EvictOldestPortRefusals(int count)
        {
            if (count <= 0) return;

            var oldest = _portRefusalLedger
                .OrderBy(kv => kv.Value.FirstAtUtc)
                .Take(count)
                .Select(kv => kv.Key)
                .ToList();

            foreach (string key in oldest)
                _portRefusalLedger.Remove(key);

            DebugLogService?.Warning("MessageBroker", $"Port-refusal ledger hit its cap of {ChannelPortRefusalLedgerCap} live records; evicted {oldest.Count} oldest. Either many terminals are genuinely failing to bind at once, or something is generating refusals deliberately. task c9285d2a");
        }

        /// <summary>
        /// Discards records whose window has closed, so the ledger cannot grow without bound on a
        /// long-lived MT. Cheap: it runs only on the refusal path, which is rare by construction.
        /// MUST be called with <see cref="_registrationLock"/> held.
        /// </summary>
        private void PrunePortRefusals(DateTime now)
        {
            var expired = _portRefusalLedger
                .Where(kv => now - kv.Value.FirstAtUtc > ChannelPortRefusalWindow)
                .Select(kv => kv.Key)
                .ToList();

            foreach (string key in expired)
                _portRefusalLedger.Remove(key);
        }

        /// <summary>
        /// Classifies whether the row's <see cref="TerminalInfo.OwnerPid"/> still names the process
        /// incarnation it was bound to (task c9285d2a).
        /// <para>Two defects converge on this check. (1) Nothing explicitly disconnects an adopted row —
        /// its session has no docId for <c>UnregisterTerminal</c>, and the SessionEnd hook that would
        /// POST /api/messaging/disconnect early-returns when MULTITERMINAL_NAME is unset, which is the
        /// defining property of an adopted session. The liveness reaper (task d1151661) disconnects
        /// it only on its next ~30s sweep, and only when MainForm hosts it. Every read in between
        /// still depends on this check, and without it gate (4) refuses the name's real owner on
        /// their next session — the gate locking out exactly who it exists to protect. (2) Windows
        /// recycles pids, so a bare integer match would let an unrelated process inherit a dead
        /// session's claim.</para>
        /// <para>Since task d1151661 this verdict also drives WRITES: <see cref="GetTerminals"/> hides a
        /// Dead row and <see cref="ReapDeadOwnerTerminals"/> disconnects it. So a live owner misread as
        /// Dead is no longer only hidden; it is torn down.</para>
        /// </summary>
        private OwnerLiveness ResolveOwnerLiveness(TerminalInfo terminal)
        {
            // Snapshot both halves ONCE. The pair is written non-atomically by the rebind path
            // (OwnerPid, then OwnerStartTime) on a row already published in _terminals, under
            // _registrationLock — which this reader does not take. Before task d1151661 that tear was
            // observed only by DecideRegistration, which DOES hold the lock, so it was unobservable;
            // putting liveness on a read path made this the sole observer. Re-reading the fields
            // separately could pair a new pid with the previous owner's start time and report a LIVE
            // row as Dead for one frame. Read-side only: nothing here changes the write path.
            int? ownerPid = terminal?.OwnerPid;
            DateTime? ownerStart = terminal?.OwnerStartTime;

            if (ownerPid == null) return OwnerLiveness.Unowned;

            // A pid is only ever bound together with a verified start time (see the stamp sites), so a
            // row carrying a pid without one predates that rule. Unverifiable, not provably gone.
            if (ownerStart == null) return OwnerLiveness.Unknown;

            switch (ReadProcessStartTime(ownerPid.Value, out DateTime startTime))
            {
                case ProcessProbe.NotRunning:
                    return OwnerLiveness.Dead;

                case ProcessProbe.Unreadable:
                    // Rate-limited per (name, pid). Since task d1151661 this runs on a UI read path
                    // (the roster, the panels) rather than only at registration, and Unknown's own
                    // documented trigger — MT unelevated while claude is elevated — is a PERSISTENT
                    // condition, not a blip. Unthrottled it is a continuous write-to-disk stream that
                    // would bury everything else in the log.
                    WarnUnreadableOwnerOnce(terminal);
                    return OwnerLiveness.Unknown;

                default:
                    return startTime == ownerStart.Value
                        ? OwnerLiveness.Alive
                        : OwnerLiveness.Dead;   // pid recycled onto a different process
            }
        }

        /// <summary>Last time an Unreadable-owner warning was emitted, keyed by name + pid.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _unreadableOwnerWarnedAt
            = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static readonly TimeSpan UnreadableOwnerWarnInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Emit the "owner liveness is UNKNOWN" warning at most once a minute per (name, pid).
        /// <para>The condition it reports is persistent, and since d1151661 the probe sits on a read
        /// path that fires per panel refresh and per activity event, so the honest choice is to keep
        /// the signal and drop the repetition.</para>
        /// </summary>
        private void WarnUnreadableOwnerOnce(TerminalInfo terminal)
        {
            string key = $"{terminal?.Name}|{terminal?.OwnerPid}";
            DateTime now = DateTime.UtcNow;

            // AddOrUpdate rather than GetOrAdd-then-indexer: the latter is a read-modify-write that
            // lets two concurrent refreshes both claim the token. Harmless for a log throttle, but
            // saying so deliberately costs nothing and the file's own _portRefusalLedger sets that
            // discipline 300 lines up.
            bool warn = false;
            _unreadableOwnerWarnedAt.AddOrUpdate(
                key,
                _ => { warn = true; return now; },
                (_, last) =>
                {
                    if (now - last < UnreadableOwnerWarnInterval) return last;
                    warn = true;
                    return now;
                });
            if (!warn) return;

            DebugLogService?.Warning("MessageBroker", $"Owner liveness for '{terminal?.Name}' (pid {terminal?.OwnerPid}) is UNKNOWN — the start time could not be read. Keeping the name held and falling back to bare pid equality; a name is not released on an unverifiable read. (Further identical warnings suppressed for {UnreadableOwnerWarnInterval.TotalSeconds:F0}s.)");
        }

        /// <summary>Outcome of probing a pid for its start time.</summary>
        private enum ProcessProbe
        {
            /// <summary>Start time read successfully.</summary>
            Read,

            /// <summary>No process with that id is running.</summary>
            NotRunning,

            /// <summary>A process may exist but its start time could not be read (access denied).</summary>
            Unreadable,
        }

        /// <summary>
        /// Probes a pid's start time, distinguishing "no such process" from "cannot read it".
        /// Conflating those two is what let an access-denied read silently release a live name.
        /// </summary>
        private static ProcessProbe ReadProcessStartTime(int pid, out DateTime startTime)
        {
            startTime = default;
            if (pid <= 0) return ProcessProbe.NotRunning;

            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                startTime = process.StartTime;
                return ProcessProbe.Read;
            }
            catch (ArgumentException)
            {
                // No process with that id is running.
                return ProcessProbe.NotRunning;
            }
            catch (InvalidOperationException)
            {
                // The process exited between lookup and read.
                return ProcessProbe.NotRunning;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Access denied — a process with this pid may well be alive; we simply cannot confirm
                // which one. Never treat this as death: that is how a live session loses its name.
                return ProcessProbe.Unreadable;
            }
        }

        /// <summary>
        /// Reads a process's start time for BINDING (as opposed to verification). Returns false when
        /// the value could not be established, in which case the caller must NOT bind the pid at all —
        /// a pid stored without a verified start time is an identity nobody can check later.
        /// </summary>
        internal static bool TryGetProcessStartTime(int pid, out DateTime startTime)
            => ReadProcessStartTime(pid, out startTime) == ProcessProbe.Read;

        /// <summary>
        /// Register a terminal with the broker.
        /// <para>Documented write-path bypass (P5 / 1df2a534): this registration orchestration writes
        /// profiles in-place (SaveProfile across several branches — docId match, name match, rename,
        /// team-lead promotion) rather than through the profile write path. Ratified as a bypass because
        /// it is registration flow, not profile CRUD, and re-registration self-heals; it is enumerated in
        /// scripts/verify-writepath.mjs (NAMED_BYPASSES). Follow-up ticket <c>e1643ccc</c> converts this
        /// (and UnregisterTerminal) to the write path and REMOVES it from the allowlist as its close
        /// condition, so the exception set shrinks rather than accretes.</para>
        /// </summary>
        /// <param name="receivedTimestamp">Optional <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> of
        /// when the HTTP request was first seen (task cd0c3383), for the EXIT line's receivedToStartMs.</param>
        public RegisterResult RegisterTerminal(string name, string docId = null, bool isTeamLead = false, int? channelPort = null, string nonce = null, int? ownerPid = null, long? receivedTimestamp = null)
            => DecideAndApplyRegistration(
                () => DecideRegistration(name, docId, isTeamLead, channelPort, nonce, ownerPid),
                () => name,
                receivedTimestamp);

        /// <summary>
        /// The one place a registration is decided under <see cref="_registrationLock"/> and its side
        /// effects applied after it, shared by <see cref="RegisterTerminal"/> and
        /// <see cref="RegisterTerminalUnique"/> so both log the EXIT line that pairs with
        /// DecideRegistration's ENTRY line (task cd0c3383, pipeline run 2).
        /// </summary>
        /// <remarks>
        /// The EXIT line is in a <c>finally</c>, so a registration that throws still logs one, with
        /// <c>outcome=exception</c>. Fields: receivedToStartMs (request first seen to this method, when the
        /// caller knows); lockMs (waiting for the lock plus the decision made under it); dispatchMs (the
        /// <c>TerminalRegistered</c> subscribers, minus the seed); seed and write (each "inline Nms",
        /// "deferred after Nms" or "queued behind ..."); and the thread pool's pending work items and
        /// thread count at exit. Those last two separate write-gate contention (write deferred, pool calm)
        /// from thread-pool starvation (large pending count), which delays a request BEFORE any of the
        /// timed spans start and so never shows in totalMs (Adversary, pipeline run 2).
        /// Side effects run deliberately OUTSIDE the lock — see _registrationLock's remarks. Event
        /// dispatch reaches WinForms handlers and the profile calls write SQLite; either under a
        /// process-wide lock is a deadlock waiting for the UI thread. (Monitor is reentrant: a caller
        /// already holding the lock still holds it here, as before.)
        /// </remarks>
        private RegisterResult DecideAndApplyRegistration(Func<RegistrationOutcome> decide, Func<string> nameForLog, long? receivedTimestamp)
        {
            var total = System.Diagnostics.Stopwatch.StartNew();
            var timing = new RegistrationTiming();
            if (receivedTimestamp.HasValue)
            {
                timing.ReceivedToStartMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(receivedTimestamp.Value).TotalMilliseconds;
            }

            // The seed write is requested by a TerminalRegistered subscriber, on this thread, during
            // dispatch; this is how SeedConnectedActivity finds the registration it belongs to.
            var previousTiming = _currentRegistrationTiming;
            _currentRegistrationTiming = timing;
            RegistrationOutcome outcome = null;
            RegisterResult result = null;
            bool completed = false;
            try
            {
                lock (_registrationLock)
                {
                    outcome = decide();
                }

                timing.LockMs = total.ElapsedMilliseconds;
                result = ApplyRegistrationSideEffects(outcome, timing);
                completed = true;
                return result;
            }
            finally
            {
                _currentRegistrationTiming = previousTiming;
                timing.Name = nameForLog();
                timing.Outcome = completed ? outcome.Kind.ToString() : "exception";
                timing.Success = result?.Success;
                timing.TotalMs = total.ElapsedMilliseconds;
                timing.PoolPendingWorkItems = System.Threading.ThreadPool.PendingWorkItemCount;
                timing.PoolThreadCount = System.Threading.ThreadPool.ThreadCount;
                LogInfo(timing.ToExitLine());
                RegistrationTimingObserved?.Invoke(timing);
            }
        }

        /// <summary>Test seam: receives every registration's timing record as its EXIT line is logged.</summary>
        internal Action<RegistrationTiming> RegistrationTimingObserved { get; set; }

        [ThreadStatic]
        private static RegistrationTiming _currentRegistrationTiming;

        private void DispatchRegistered(TerminalInfo row, RegistrationTiming timing)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            RaiseSafe(TerminalRegistered, row);

            // The seed is timed on its own; dispatchMs is everything else the subscribers did.
            timing.DispatchMs = Math.Max(0, sw.ElapsedMilliseconds - timing.SeedMs);
        }

        private void TimedRegistrationWrite(GatedWrite write, RegistrationTiming timing)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ran = RunRegistrationWrite(write);
            timing.Write = DescribeRegistrationWrite(ran, sw.ElapsedMilliseconds, seedQueued: timing.SeedQueued);
        }

        /// <summary>"inline Nms", "deferred after Nms", "queued behind seed" or "queued behind earlier writes".</summary>
        internal static string DescribeRegistrationWrite(GatedWriteOutcome ran, long elapsedMs, bool seedQueued) => ran switch
        {
            GatedWriteOutcome.Inline => $"inline {elapsedMs}ms",
            GatedWriteOutcome.QueuedAfterBudget => $"deferred after {elapsedMs}ms",
            _ => seedQueued ? "queued behind seed" : "queued behind earlier writes",
        };

        /// <summary>
        /// The registration DECISION and row mutation, with every side effect deferred to the returned
        /// outcome. MUST be called with <see cref="_registrationLock"/> held — that is what makes the
        /// lookup-then-mutate pair atomic, which is the entire point of gate (4).
        /// </summary>
        /// <remarks>
        /// Split out of <see cref="RegisterTerminal"/> in Run 5 so the lock can cover the check-then-act
        /// without also covering event dispatch and DB writes. Nothing in here may raise an event, touch
        /// <c>_profileService</c>, or call <c>ActivityService</c>; put it on the outcome instead.
        /// </remarks>
        private RegistrationOutcome DecideRegistration(string name, string docId, bool isTeamLead, int? channelPort, string nonce, int? ownerPid)
        {
            LogInfo($"RegisterTerminal ENTRY: name='{name}', docId='{docId ?? "null"}', channelPort={channelPort?.ToString() ?? "null"}, noncePresented={!string.IsNullOrEmpty(nonce)}, stack={new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.GetMethod()?.Name ?? "?"}");

            // Validate channel port range to prevent SSRF — only allow ports in the assigned range
            if (channelPort.HasValue && (channelPort.Value < 8800 || channelPort.Value > 8899))
            {
                DebugLogService?.Warning("MessageBroker", $"Rejected channel port {channelPort.Value} for '{name}' — outside allowed range 8800-8899");
                channelPort = null; // Silently drop invalid port, fall back to inbox delivery
            }

            var id = Guid.NewGuid().ToString("N").Substring(0, 8);

            // Check if DocId already exists (terminal renaming, e.g., "Unassigned" → "Bob")
            TerminalInfo existingByDocId = null;
            if (!string.IsNullOrEmpty(docId))
            {
                existingByDocId = _terminals.Values.FirstOrDefault(t =>
                    !string.IsNullOrEmpty(t.DocId) &&
                    t.DocId.Equals(docId, StringComparison.OrdinalIgnoreCase) &&
                    t.IsConnected);
            }

            if (existingByDocId != null && !existingByDocId.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                // Only allow rename if the existing terminal is "Unassigned" (placeholder → real name).
                // If a real terminal already owns this docId, reject the hijack — the new registrant
                // likely inherited the env var from a parent process (e.g., Clarion IDE addin).
                //
                // Proof-of-origin gate (fd3437e6): even for an "Unassigned" placeholder, adoption is
                // allowed ONLY when the registrant echoes the launch nonce MT seeded on the placeholder.
                // A foreign process that inherited MULTITERMINAL_DOC_ID but never learned the nonce is
                // refused, so it can't claim the identity and lock out the real owner. FAIL-OPEN only when
                // the placeholder carries NO seeded nonce — a defensive path for a hypothetical unseeded
                // placeholder; in-version it is never entered because every TerminalDocument launch path
                // seeds doc.LaunchNonce. NOTE: this is deliberately NOT a "new MT.exe + old mcp/index.js"
                // compatibility story — that skew would fail CLOSED here (seeded nonce vs empty echo), but
                // SyncMcpServer (MultiTerminal.csproj, AfterTargets="Build") republishes index.js to
                // %APPDATA% on every exe build, so a launched child always echoes the nonce and the skew
                // cannot occur on a built/deployed machine.
                bool isUnassignedPlaceholder = existingByDocId.Name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase);
                bool nonceOk = string.IsNullOrEmpty(existingByDocId.LaunchNonce)
                               || string.Equals(nonce, existingByDocId.LaunchNonce, StringComparison.Ordinal);
                if (!isUnassignedPlaceholder || !nonceOk)
                {
                    if (!isUnassignedPlaceholder)
                    {
                        DebugLogService?.Warning("MessageBroker", $"DocId collision rejected: '{name}' tried to claim DocId '{docId}' owned by '{existingByDocId.Name}'. Issuing fresh registration.");
                    }
                    else
                    {
                        DebugLogService?.Warning("MessageBroker", $"Placeholder adoption rejected: '{name}' presented a non-matching launch nonce for DocId '{docId}'. A foreign registration cannot claim this placeholder. Issuing fresh registration.");
                        LogInfo($"REGISTER-OUTCOME=nonce-reject incoming name='{name}' docId='{docId}' placeholder='{existingByDocId.Name}' noncePresented={!string.IsNullOrEmpty(nonce)} => docId cleared, fresh registration"); // task fd3437e6
                    }
                    docId = null; // Clear the stolen docId so it falls through to fresh registration below
                    existingByDocId = null;
                }
                else
                {
                // Terminal is renaming (e.g., "Unassigned" → "Bob")
                string oldName = existingByDocId.Name;
                string newName = name;

                DebugLogService?.Info("MessageBroker", $"Terminal renaming: {oldName} → {newName} (DocId: {docId})");

                // Update terminal name and channel port
                existingByDocId.Name = newName;
                existingByDocId.LastActiveAt = DateTime.UtcNow;
                if (channelPort.HasValue)
                {
                    if (existingByDocId.ChannelPort != channelPort.Value)
                        LogInfo($"CHANNEL_PORT CHANGE (docId path): '{existingByDocId.Name}' {existingByDocId.ChannelPort} → {channelPort.Value}");
                    existingByDocId.ChannelPort = channelPort.Value;
                }
                existingByDocId.IsConnected = true;

                // Profile transitions and the TerminalRegistered re-raise are DEFERRED to
                // ApplyRegistrationSideEffects — they must not run under _registrationLock.
                return new RegistrationOutcome
                {
                    Kind = RegistrationOutcomeKind.DocIdRename,
                    Row = existingByDocId,
                    OldName = oldName,
                    Name = newName,
                    IsTeamLead = isTeamLead,
                    Result = new RegisterResult
                    {
                        Success = true,
                        TerminalId = existingByDocId.Id
                    }
                };
                } // end else (Unassigned rename)
            }

            // Check if name already exists
            var existingByName = _terminals.Values.FirstOrDefault(t =>
                t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && t.IsConnected);

            // fd3437e6: "Unassigned" is a shared sentinel NAME, but each placeholder is a DISTINCT
            // terminal with its own docId + launch nonce. The shared name makes the FirstOrDefault
            // above AMBIGUOUS when several "Unassigned" rows exist, so we must NOT trust it to pick the
            // right row for this docId. Two corrections, in order:
            //
            // (1) ANCHOR TO THE DOCID ROW. If a row already exists for THIS docId under the same name
            //     (an "Unassigned" placeholder re-registering, or a reconnect), reuse that EXACT row —
            //     existingByDocId is unambiguous where the name lookup is not. Without this, a same-name
            //     re-registration could fall through to (2) and MINT A DUPLICATE unseeded row for a docId
            //     that already has a seeded one; a later registration could then hit the duplicate and be
            //     wrongly fail-open-adopted (cross-model adversary Run-2 finding). Note: the adoption/
            //     reject branch at the top only runs when the docId row's name DIFFERS from the incoming
            //     name, so this same-name case would otherwise be unhandled here.
            if (existingByDocId != null
                && !ReferenceEquals(existingByName, existingByDocId)
                && existingByDocId.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                existingByName = existingByDocId;
            }

            // (2) SPLIT A NEW PLACEHOLDER OFF THE SHARED SENTINEL. Only reached when NO row exists for
            //     this docId (else (1) anchored it). If the name lookup matched a DIFFERENT-docId
            //     "Unassigned" row, don't reuse it — that would leave this placeholder's docId/nonce out
            //     of broker state (the set-if-empty guards below keep the other row's values), leaving a
            //     squattable hole. Give each distinct-docId "Unassigned" placeholder its OWN row so its
            //     seeded nonce is present for the adoption gate above.
            if (existingByName != null
                && name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(docId)
                && !docId.Equals(existingByName.DocId, StringComparison.OrdinalIgnoreCase))
            {
                existingByName = null;
            }

            // (3) PROOF-OF-ORIGIN TO ATTACH TO A SEEDED PLACEHOLDER (cross-model adversary Run-3 finding).
            //     The top adoption gate only nonce-checks a DIFFERENT-name registration. Reaching here with
            //     existingByName pointing at a SEEDED "Unassigned" placeholder means a SAME-name (name==
            //     "Unassigned") registration is about to reuse that row and mutate its routable state
            //     (IsConnected, ChannelPort) and re-raise TerminalRegistered — all WITHOUT proving origin.
            //     A foreign caller that leaked the docId could thus hijack the placeholder's channel port.
            //     Require the presented nonce to match the placeholder's seeded nonce; on mismatch, refuse
            //     to attach — clear docId and force a fresh isolated row. MT's own re-registration passes
            //     doc.LaunchNonce so it is unaffected; only foreign no-nonce / wrong-nonce callers are
            //     rejected. Real-named rows never reach here (a real name hits the top adoption gate, and a
            //     non-placeholder same-name reuse — e.g. the channel server's own port report — is exempt
            //     because its row's Name is not "Unassigned"). Checked on existingByName (not just the
            //     anchor) so the single-placeholder case, where existingByName IS existingByDocId, is
            //     covered too.
            if (existingByName != null
                && existingByName.Name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(existingByName.LaunchNonce)
                && !string.Equals(nonce, existingByName.LaunchNonce, StringComparison.Ordinal))
            {
                DebugLogService?.Warning("MessageBroker", $"Placeholder same-name attach rejected: '{name}' presented a non-matching launch nonce for seeded DocId '{existingByName.DocId}'. Issuing fresh registration.");
                LogInfo($"REGISTER-OUTCOME=nonce-reject-samename incoming name='{name}' docId='{docId ?? "null"}' noncePresented={!string.IsNullOrEmpty(nonce)} => docId cleared, fresh registration"); // task fd3437e6
                docId = null;
                existingByName = null;
            }

            // (4) PROOF-OF-ORIGIN FOR A REAL NAME (c9285d2a — Owner-requested duplicate rejection).
            //     Gates (1)-(3) all concern the "Unassigned" sentinel; (3) says so itself — "Real-named
            //     rows never reach here". So a REAL name arriving here is reused with NO origin check,
            //     and that is the hole: a foreign register_terminal("Alice") carrying no docId and no
            //     nonce falls straight into the reuse branch below and OVERWRITES Alice's ChannelPort,
            //     silently taking delivery of her pushed messages. Name is the only thing channel
            //     delivery is keyed on (multiterminal-channel.mjs isAddressedToMe), so this is
            //     impersonation, not merely a bookkeeping collision.
            //
            //     Require the registrant to present the row's seeded nonce. Both legitimate callers
            //     already can: mcp/index.js echoes MULTITERMINAL_LAUNCH_NONCE (:3197), and the channel
            //     server's own port report now echoes it too. THAT SECOND ONE IS LOAD-BEARING — the
            //     port report and its 30s drift heartbeat arrive here as a same-name registration with
            //     no docId, so shipping this gate without the plugin-side echo would refuse every port
            //     registration and kill push delivery for every terminal, while polling kept working
            //     and hid it.
            //
            //     FAIL-OPEN when the row carries no seeded nonce, matching the (3) precedent: such a row
            //     predates the gate and refusing it would lock out a terminal that never had a nonce to
            //     present. Rows for DISCONNECTED terminals never reach here at all (the existingByName
            //     lookup filters on IsConnected), so a name is released on disconnect rather than burned.
            //     "Unassigned" is exempt — it is a deliberate shared sentinel (see RegisterTerminalUnique).
            //     ADOPTED ROWS (c9285d2a item 2): a terminal MT did not launch has no nonce to
            //     present, so the nonce clause alone would leave it on the unseeded fail-open path
            //     forever. Its two processes — the MCP server that serves register_terminal and the
            //     channel server that reports the port — share no secret, but they ARE siblings under
            //     one claude.exe, so OwnerPid is the one thing both can state and a stranger cannot
            //     state truthfully. Either proof admits the caller. See TerminalInfo.OwnerPid for why
            //     this is deliberately weaker than the nonce and why that is acceptable here.
            //     ⚠️ PIPELINE RUN 1 CORRECTION — the pid is DISCOVERY, NOT AUTHORIZATION (Owner ruling).
            //     The first cut OR'd the pid proof with the nonce proof and stamped an OwnerPid on
            //     EVERY registration, MT-launched included. That did not "give adopted rows a check
            //     where they had none" — it gave every row a SECOND, weaker key, so presenting a
            //     terminal's pid claimed its name without the nonce, and the reuse branch below then
            //     repointed its ChannelPort. GET /api/messaging/channel-identity?ppid= made the pid
            //     sweepable rather than guessable, so the nonce arm was bypassable in seconds.
            //     Now: the pid proves origin ONLY for a row that has NO nonce — an adopted session,
            //     which genuinely has nothing else. A row holding a nonce is held by that nonce alone.
            OwnerLiveness ownerLiveness = ResolveOwnerLiveness(existingByName);

            bool nonceProves = !string.IsNullOrEmpty(existingByName?.LaunchNonce)
                               && string.Equals(nonce, existingByName.LaunchNonce, StringComparison.Ordinal);

            // Alive proves identity outright. Unknown (start time unreadable) degrades to bare pid
            // equality rather than refusing: the row stays held against a stranger who does not know
            // the pid, and its real owner — who does — still gets in. Dead proves nothing, because the
            // process being compared against no longer exists.
            bool pidProves = ownerPid.HasValue
                             && string.IsNullOrEmpty(existingByName?.LaunchNonce)
                             && existingByName?.OwnerPid != null
                             && existingByName.OwnerPid.Value == ownerPid.Value
                             && (ownerLiveness == OwnerLiveness.Alive || ownerLiveness == OwnerLiveness.Unknown);

            //     A row is only HELD if someone is still there to hold it. A nonce-bearing row is held
            //     by its (immortal) nonce; a pid-only row is held only while its owning process lives.
            //     That second clause is what stops gate (4) locking out its own owner: nothing
            //     explicitly disconnects an adopted session (no docId for UnregisterTerminal, and the
            //     SessionEnd hook early-returns without MULTITERMINAL_NAME). The liveness reaper
            //     (d1151661) disconnects it only on its next ~30s sweep, so without this clause the
            //     row would refuse the same person's next shell until then, or for MT's whole uptime
            //     where no reaper runs. A dead owner means the name is free.
            // Only DEAD releases a name. Unknown keeps the row held — releasing on a read we could not
            // perform is how a live session silently loses its name to whoever asks next.
            bool existingCarriesProof = !string.IsNullOrEmpty(existingByName?.LaunchNonce)
                                        || ownerLiveness == OwnerLiveness.Alive
                                        || ownerLiveness == OwnerLiveness.Unknown;

            if (existingByName != null
                && !name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
                && existingCarriesProof
                && !nonceProves
                && !pidProves)
            {
                bool heldByNonce = !string.IsNullOrEmpty(existingByName.LaunchNonce);
                string expected = heldByNonce ? "its launch nonce" : "the owning process id it was registered from";
                DebugLogService?.Warning("MessageBroker", $"Duplicate name rejected: '{name}' is held by a connected terminal and the registrant did not present {expected}. Refusing the claim.");

                // Item 10 — make a dead channel say so.
                //
                // ⚠️ RUN 4 CORRECTION, found by four gates independently. The first cut counted every
                // refusal that CARRIED a port, on the reasoning that a port means "port report" and no
                // port means "name claim". That reasoning is wrong, and the comment defending it was
                // the confident kind: it distinguishes WHAT KIND of refusal this was, not WHOSE report
                // was refused — and a refusal is BY DEFINITION the case where the broker could not
                // attribute the report to this row. So the count landed on `existingByName`, the
                // INCUMBENT, who may be a perfectly healthy terminal that merely shares the name the
                // refused caller wanted. `registerPortOnce` sends name AND port together, so this needs
                // no impostor: a second shell claiming a live name is enough. list_terminals then told
                // every agent that a WORKING terminal's push was dead and it needed restarting, while
                // the genuinely broken row read clean.
                //
                // The extra conjunct is the whole claim, stated honestly: only a row that HAS NO ROUTE
                // can be provably dead. A row holding a live port is not, whoever else was refused.
                // It also closes the "never clears" half — the reset needs an accepted port report, but
                // the channel server's heartbeat is drift-gated (multiterminal-channel.mjs: it returns
                // early when the roster already shows its port), so a healthy terminal never re-reports
                // and a false count would have been permanent for MT's whole uptime. With this guard a
                // row that holds a port cannot accrue one in the first place.
                //
                // Nothing else reports this. The row stays IsConnected, and get_messages polling keeps
                // working because polling never uses the port, so the terminal looks fine in exactly
                // the place anyone would check. The recorded count is what turns a silent failure into
                // one a person or an agent can see (surfaced by list_terminals).
                // ⚠️ RUN 4's GUARD WAS NECESSARY BUT NOT SUFFICIENT — item 10, cycle 1. Keeping
                // "the incumbent holds no route" is still right: the terminal this signal describes has
                // no route BECAUSE its own reports are being refused, and a row holding a live port is
                // demonstrably not dead whoever else was refused. But that conjunct alone still marks a
                // healthy terminal during the seconds before its first port report lands. Corroboration
                // is the second half: only a REPEATED refusal of the same (name, port) can be the
                // terminal's own server retrying, because a stranger's claim does not come back.
                //
                // Both conjuncts are load-bearing and neither subsumes the other. Drop the route check
                // and a persistent impostor marks a port-holding incumbent; drop corroboration and a
                // one-shot claim marks a three-second-old terminal.
                if (channelPort.HasValue && existingByName.ChannelPort == null)
                {
                    int corroborated = RecordPortRefusal(name, channelPort.Value);

                    if (corroborated >= ChannelPortRefusalCorroborationThreshold)
                    {
                        existingByName.ChannelPortRefusalCount = corroborated;
                        existingByName.LastChannelPortRefusalAt = DateTime.UtcNow;
                        DebugLogService?.Warning("MessageBroker", $"CHANNEL PORT REPORT REFUSED for '{name}' (port {channelPort.Value}, refusal #{corroborated} within {ChannelPortRefusalWindow.TotalMinutes:0}min): push delivery is DEAD for this terminal and polling will hide it. The same port has now been refused repeatedly, which a one-off name claim cannot produce — this is the terminal's own channel server, and it predates the launch-nonce echo (plugin 7875686). Restart that terminal. task c9285d2a");
                    }
                    else
                    {
                        // Deliberately NOT a verdict, and deliberately not written to the row. One
                        // refusal is indistinguishable from a stranger arriving during a healthy
                        // terminal's startup window, so the only honest thing to say is what happened.
                        DebugLogService?.Info("MessageBroker", $"Channel port report for '{name}' (port {channelPort.Value}) refused, refusal {corroborated} of {ChannelPortRefusalCorroborationThreshold} needed before this counts as a dead channel. Not attributed to '{name}' yet — a single refusal cannot distinguish this terminal's own stale channel server from someone else claiming its name. task c9285d2a");
                    }
                }
                LogInfo($"REGISTER-OUTCOME=duplicate-name-reject incoming name='{name}' docId='{docId ?? "null"}' noncePresented={!string.IsNullOrEmpty(nonce)} ownerPidPresented={ownerPid.HasValue} rowHeldBy={(heldByNonce ? "nonce" : "livePid")} => refused"); // task c9285d2a

                // No side effects on the refusal path — nothing was registered, so nothing to raise or
                // profile. The counter increment above is a plain field write on a row we hold the lock
                // for, which is also what makes it atomic now (it was a lost-update race before Run 5).
                return new RegistrationOutcome
                {
                    Kind = RegistrationOutcomeKind.Refused,
                    Result = new RegisterResult
                    {
                        Success = false,

                        // The likeliest real-world trigger is NOT an impostor — it is this terminal's own
                        // channel server running a build that predates the nonce echo (plugin 7875686).
                        // Telling that caller to "pick a different name" sends it chasing a collision that
                        // does not exist: it IS the terminal holding the name.
                        Error = $"The name '{name}' is already in use by a connected terminal. Pick a different name, or disconnect the terminal currently holding it. "
                                + "(If this IS your own terminal's channel server, it is running a build older than the one that echoes the launch nonce — restart the terminal.)"
                    }
                };
            }

            if (existingByName != null)
            {
                // Update existing terminal
                existingByName.LastActiveAt = DateTime.UtcNow;
                existingByName.IsConnected = true;

                // Update channel port if provided
                if (channelPort.HasValue)
                {
                    if (existingByName.ChannelPort != channelPort.Value)
                        LogInfo($"CHANNEL_PORT CHANGE (name path): '{existingByName.Name}' {existingByName.ChannelPort} → {channelPort.Value}");
                    existingByName.ChannelPort = channelPort.Value;

                    // A port report got through, so whatever was refusing has stopped (item 10). The row
                    // survives a channel-server restart via the name-match path, so without this reset a
                    // terminal that RECOVERED would carry its old refusal count forever and keep reading
                    // as broken — a health signal that cannot go back to healthy is just a second way to
                    // be wrong. The count therefore means "consecutive refusals since delivery last
                    // worked", and non-zero means the channel is dead RIGHT NOW.
                    if (existingByName.ChannelPortRefusalCount > 0)
                    {
                        DebugLogService?.Info("MessageBroker", $"Channel port report for '{existingByName.Name}' accepted after {existingByName.ChannelPortRefusalCount} refusal(s); push delivery is live again. task c9285d2a");
                        existingByName.ChannelPortRefusalCount = 0;
                        existingByName.LastChannelPortRefusalAt = null;
                    }

                    // Clear the corroboration history too, unconditionally — not just when the row was
                    // already marked (item 10, cycle 1). A partial tally that survives a successful
                    // report is a half-armed trap: one refusal recorded before recovery would pair with
                    // one unrelated claim afterwards and produce a verdict neither event justified.
                    // Recovery must reset the evidence, not only the conclusion.
                    ClearPortRefusals(existingByName.Name);
                }

                // Update DocId if provided AND existing DocId is empty (don't overwrite valid pre-registration)
                if (!string.IsNullOrEmpty(docId) && string.IsNullOrEmpty(existingByName.DocId))
                {
                    existingByName.DocId = docId;
                }
                // Seed the launch nonce if not already bound (fd3437e6) — mirrors the DocId
                // set-if-empty rule so a pre-registration that reuses a shared "Unassigned" row
                // still records its proof-of-origin, but never overwrites an established nonce.
                //
                // ⚠️ Run 2: NOT onto a row that has been owned by a pid. Seeding here is a capture
                // primitive, because a nonce — unlike a pid — is never checked for liveness and never
                // expires. So after an adopted session exits and its name is released, any local
                // process could POST that name with a nonce of its own choosing, and the row became
                // PERMANENTLY nonce-held: pidProves is disabled for nonce-bearing rows, so the real
                // owner could never reclaim it for the rest of MT's uptime. That is the same
                // permanent-lockout class the liveness change was written to remove, re-entered
                // through the door next to it.
                //
                // The rule: seed only when the caller PROVED it owns this row, or when the row is the
                // shared "Unassigned" sentinel — which is the fd3437e6 case this seeding was written
                // for (a pre-registration promoting the placeholder it was handed).
                //
                // Keying it on "has the row ever had a pid" is NOT enough, and the test caught that:
                // a dead pid is never bound at all (a pid is stored only with a verified start time),
                // so a row whose owner has died looks exactly like a placeholder that never had one.
                // Proof-or-sentinel is the property that actually distinguishes the two.
                //
                // The cost is that a legacy real-name row carrying no nonce stays unprotected instead
                // of being upgraded by the next registrant. That is the status quo before this ticket,
                // not a regression — and it is strictly better than the alternative, where an unproven
                // caller can make its claim permanent.
                bool callerMayBindNonce = nonceProves
                                          || pidProves
                                          || name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase);

                if (!string.IsNullOrEmpty(nonce) && string.IsNullOrEmpty(existingByName.LaunchNonce))
                {
                    if (callerMayBindNonce)
                    {
                        existingByName.LaunchNonce = nonce;
                    }
                    else
                    {
                        LogInfo($"REGISTER-OUTCOME=nonce-seed-refused name='{name}' — the caller proved nothing about this row, so its nonce is not seeded. A seeded nonce is never liveness-checked and never expires, so seeding here would hold the name permanently against its real owner. task c9285d2a");
                    }
                }

                // Set-if-unowned for the owning pid (c9285d2a). A LIVE owner's pid is never repointed —
                // that is what stops a later caller taking an established row for itself. But "unowned"
                // has to include a row whose recorded owner is DEAD, not just one that never had a pid.
                //
                // Run 2 caught the half-fix here. Making a corpse row release its NAME (see
                // OwnerProcessStillAlive) let the next session register — and then this guard, testing
                // only `OwnerPid == null`, refused to rebind, because the corpse's pid is non-null. So
                // the second adopted session under a name got a successful registration whose row still
                // pointed at a dead process: GetTerminalNameByOwnerPid returned null for the new pid,
                // channel-identity?ppid= 404'd, and — since an adopted session has no
                // MULTITERMINAL_NAME, which is the whole premise — its channel server had no other way
                // to learn its name and never bound. Push delivery dead, registration reporting success.
                // The row also carried no live proof from then on, so the protection lasted exactly one
                // session.
                //
                // Rebinding a dead-owner row is safe precisely BECAUSE it is dead: such a row already
                // grants no protection (existingCarriesProof is false for it, so the gate fail-opens
                // for everyone), and stamping the new live owner RESTORES protection rather than
                // weakening it. A row with a live owner still cannot be repointed.
                bool rowIsUnowned = ownerLiveness == OwnerLiveness.Unowned || ownerLiveness == OwnerLiveness.Dead;
                if (ownerPid.HasValue && rowIsUnowned)
                {
                    // "A previous owner existed and is gone" — NOT merely "this row had no owner".
                    // Getting that distinction wrong cost a live regression: `OwnerPid != ownerPid`
                    // is true for a null OwnerPid, so an UNOWNED row was treated as an ownership
                    // change and had its port cleared. Rows in exactly that state are ordinary —
                    // a channel server reports its port with no ownerPid (any session started
                    // before the plugin sent one), and spawned-agent/Oracle rows carry no pid — so a
                    // healthy terminal lost its push routing on its own next registration.
                    bool previousOwnerDied = ownerLiveness == OwnerLiveness.Dead;

                    // Bind the pid ONLY with a verified start time. A pid stored without one is an
                    // identity nobody can check later: it reads as Unknown forever, which keeps the
                    // name held on a claim we can never confirm. Better to record no owner at all.
                    bool rebindSucceeded = false;
                    if (TryGetProcessStartTime(ownerPid.Value, out DateTime reusedOwnerStart))
                    {
                        existingByName.OwnerPid = ownerPid.Value;
                        existingByName.OwnerStartTime = reusedOwnerStart;
                        existingByName.OwnerBoundAt = DateTime.UtcNow;
                        rebindSucceeded = true;
                    }
                    else
                    {
                        // ⚠️ MAKE "STAYS UNOWNED" TRUE (d1151661 pipeline Run 3, adversary M2). The log
                        // line below always said so, but the DEAD owner's pid and start time were left
                        // on the row. The session just admitted here is live, yet the row kept reading
                        // Dead: item 0 hid it from the Terminals list, and the reaper disconnected it on
                        // every sweep while its heartbeat re-registered it. Clearing the identity makes
                        // the row Unowned: listed, never reaped, and no weaker at gate (4), which was
                        // already fail-open for a Dead pid-only row and holds a nonce row by its nonce.
                        existingByName.OwnerPid = null;
                        existingByName.OwnerStartTime = null;
                        existingByName.OwnerBoundAt = null;
                        DebugLogService?.Warning("MessageBroker", $"Not binding owner pid {ownerPid.Value} to '{name}': its start time could not be read, and a pid without one cannot be verified later. The row stays unowned rather than held by an unverifiable claim.");
                    }

                    // ⚠️ Run 2: a new owner must not inherit the old one's ROUTING. The reuse branch
                    // only touches ChannelPort when the caller supplies one, and the real rebind
                    // caller never does — mcp/index.js deliberately omits channelPort because the
                    // channel server reports its own. So without this, the row ended up with the new
                    // session's OwnerPid and the DEAD session's port. Ports are a small recycled range
                    // (8800-8899) handed out to whatever is free, so that stale port may already
                    // belong to a different live terminal's channel server — which does not enforce
                    // the envelope's `to` field. The POST returns 200, delivery is marked done, and
                    // one agent's messages land in another's session with nothing reporting it.
                    // DisconnectTerminalByName nulls the port for exactly this reason; an ownership
                    // change is the adopted-row analogue of that disconnect.
                    //
                    // Two conditions, and each one is load-bearing:
                    //   previousOwnerDied  — a row that never had an owner has not changed hands, and
                    //                        clearing its port kills a healthy terminal's push.
                    //   !channelPort       — this same call supplying a port already replaces it.
                    // Note this is NOT "the pid differs": the same-pid heartbeat never reaches here
                    // (a live owner makes rowIsUnowned false), so an equality test was never what
                    // distinguished the cases.
                    //
                    // ⚠️ Run 3b finding (a): `rebindSucceeded` used to be a third conjunct, on the
                    // reasoning that clearing the port when the new pid could not be bound "leaves the
                    // row with neither owner nor delivery". It is gone, because a dead session's port
                    // is NOT delivery. The old owner being Dead is what makes its port stale, and that
                    // fact does not depend on whether the NEW owner could be identified — the two are
                    // independent, and conflating them meant an unreadable start time silently
                    // preserved routing that was already known-invalid. Worse, IsReady stayed true
                    // alongside it, so the row advertised a handshake that died with the old session.
                    // The real choice was never "delivery vs no delivery"; it was "an honest absence
                    // of routing vs a false appearance of it", and the appearance is precisely what
                    // stops anyone noticing. Recovery does not depend on this conjunct either: the
                    // channel server's 30s heartbeat re-registers on drift, and that — not a retained
                    // stale number — is what restores a real port.
                    if (previousOwnerDied && !channelPort.HasValue && existingByName.ChannelPort != null)
                    {
                        // ownerRebound distinguishes the two ways to reach this line. false means the
                        // new pid's start time was unreadable, so the row is now BOTH unowned and
                        // unrouted — the state the old conjunct was hiding, and the one worth seeing
                        // in a log when someone asks why push went quiet.
                        LogInfo($"CHANNEL_PORT CLEARED (owner change): '{existingByName.Name}' {existingByName.ChannelPort} → null; the previous owner is gone and its port may since have been re-issued. ownerRebound={rebindSucceeded}. task c9285d2a");
                        existingByName.ChannelPort = null;
                        existingByName.IsReady = false;   // the handshake belonged to the old session
                    }
                }
                // The TerminalRegistered re-raise, the profile auto-create/online work and the message
                // queue are DEFERRED to ApplyRegistrationSideEffects — none of them may run under
                // _registrationLock. The row mutation above is finished, so releasing here is safe.
                return new RegistrationOutcome
                {
                    Kind = RegistrationOutcomeKind.Reused,
                    Row = existingByName,
                    Name = name,
                    IsTeamLead = isTeamLead,
                    Result = new RegisterResult
                    {
                        Success = true,
                        TerminalId = existingByName.Id
                    }
                };
            }

            // Resolve the owner ONCE. A pid is bound only together with a verified start time: stored
            // without one it can never be checked again, so it would hold the name on a claim nobody
            // can confirm (it reads as Unknown forever). If the start time is unreadable, the row
            // records no owner at all — which leaves the name claimable rather than stuck.
            int? boundOwnerPid = null;
            DateTime? boundOwnerStart = null;
            if (ownerPid.HasValue)
            {
                if (TryGetProcessStartTime(ownerPid.Value, out DateTime freshOwnerStart))
                {
                    boundOwnerPid = ownerPid.Value;
                    boundOwnerStart = freshOwnerStart;
                }
                else
                {
                    DebugLogService?.Warning("MessageBroker", $"Not binding owner pid {ownerPid.Value} to new terminal '{name}': its start time could not be read, so the pid could never be verified later. The row records no owner.");
                }
            }

            var terminal = new TerminalInfo
            {
                Id = id,
                Name = name,
                DocId = docId,
                Color = _terminalColors[_colorIndex++ % _terminalColors.Length],
                ChannelPort = channelPort,
                // Bind the launch nonce (fd3437e6): for an MT-seeded "Unassigned" placeholder this is
                // the authoritative proof-of-origin value; for any other fresh registration it records
                // what the registrant presented. Either way it's what a later adoption must match.
                LaunchNonce = nonce,

                // Records which Claude Code process this registration came from, so the terminal's
                // OTHER child process (the channel server) can prove it belongs to the same session.
                // Paired with the process's start time so the pid names one incarnation and not merely
                // a number Windows may later reissue (see TerminalInfo.OwnerStartTime).
                OwnerPid = boundOwnerPid,
                OwnerStartTime = boundOwnerStart,
                OwnerBoundAt = boundOwnerPid.HasValue ? DateTime.UtcNow : (DateTime?)null
            };
            LogInfo($"NEW TERMINAL: '{name}' id={id} channelPort={channelPort?.ToString() ?? "null"} docId={docId ?? "null"}");

            if (_terminals.TryAdd(id, terminal))
            {
                // Queue creation, the TerminalRegistered raise and the profile work are DEFERRED to
                // ApplyRegistrationSideEffects. The name is claimed the moment TryAdd returns while we
                // still hold _registrationLock, which is what makes gate (4) above binding against a
                // concurrent registrant rather than advisory.
                return new RegistrationOutcome
                {
                    Kind = RegistrationOutcomeKind.Minted,
                    Row = terminal,
                    Name = name,
                    IsTeamLead = isTeamLead,
                    Result = new RegisterResult
                    {
                        Success = true,
                        TerminalId = id
                    }
                };
            }

            return new RegistrationOutcome
            {
                Kind = RegistrationOutcomeKind.MintFailed,
                Result = new RegisterResult
                {
                    Success = false,
                    Error = "Failed to register terminal"
                }
            };
        }

        /// <summary>What <see cref="DecideRegistration"/> concluded, and what still has to happen for it.</summary>
        private enum RegistrationOutcomeKind
        {
            /// <summary>An "Unassigned" placeholder was adopted under a real name.</summary>
            DocIdRename,

            /// <summary>Gate (4) refused the claim. Nothing was registered; there is nothing to do.</summary>
            Refused,

            /// <summary>An existing connected row was reused and updated.</summary>
            Reused,

            /// <summary>A fresh row was created and added to <c>_terminals</c>.</summary>
            Minted,

            /// <summary><c>_terminals.TryAdd</c> failed — should be unreachable, the id is a fresh Guid.</summary>
            MintFailed
        }

        /// <summary>
        /// The decision, plus everything <see cref="ApplyRegistrationSideEffects"/> needs to finish the
        /// job once <see cref="_registrationLock"/> has been released.
        /// </summary>
        private sealed class RegistrationOutcome
        {
            public RegistrationOutcomeKind Kind { get; set; }

            /// <summary>The registration result to hand back to the caller. Never null.</summary>
            public RegisterResult Result { get; set; }

            /// <summary>The row to raise <c>TerminalRegistered</c> for; null on the refusal paths.</summary>
            public TerminalInfo Row { get; set; }

            /// <summary>Profile name to bring online / create. Null when there is no profile work.</summary>
            public string Name { get; set; }

            /// <summary>Rename only: the profile to mark offline.</summary>
            public string OldName { get; set; }

            public bool IsTeamLead { get; set; }
        }

        /// <summary>
        /// Runs the effects of a registration decision — event dispatch, profile writes, message queue —
        /// AFTER <see cref="_registrationLock"/> has been released.
        /// </summary>
        /// <remarks>
        /// Separated in Run 5. These must never run under the registration lock: <c>RaiseSafe</c> reaches
        /// WinForms handlers that marshal to the UI thread, and the profile calls write SQLite. A
        /// process-wide lock held across either deadlocks against any thread that takes the lock from the
        /// UI thread. Per-branch ORDER is preserved exactly as it was before the split — the rename path
        /// did its profile transitions before raising, the reuse/mint paths raise first.
        /// </remarks>
        private RegisterResult ApplyRegistrationSideEffects(RegistrationOutcome outcome, RegistrationTiming timing)
        {
            switch (outcome.Kind)
            {
                case RegistrationOutcomeKind.DocIdRename:
                    TimedRegistrationWrite(RenameRegistrationWrite(outcome.OldName, outcome.Name, outcome.IsTeamLead), timing);

                    // Re-raise event so MainForm updates tab title
                    DispatchRegistered(outcome.Row, timing);
                    break;

                case RegistrationOutcomeKind.Reused:
                    // Always re-raise event so MainForm updates its mapping
                    DispatchRegistered(outcome.Row, timing);

                    // Ensure message queue exists (may be missing after disconnect/reconnect). Moved
                    // ahead of the registration write (task cd0c3383): that write may now be deferred,
                    // and the terminal must be routable when the call returns either way.
                    _messageQueues.TryAdd(outcome.Row.Id, new BlockingCollection<Message>());
                    TimedRegistrationWrite(ProfileRegistrationWrite(outcome.Name, outcome.IsTeamLead), timing);
                    break;

                case RegistrationOutcomeKind.Minted:
                    _messageQueues.TryAdd(outcome.Row.Id, new BlockingCollection<Message>());
                    DispatchRegistered(outcome.Row, timing);
                    TimedRegistrationWrite(ProfileRegistrationWrite(outcome.Name, outcome.IsTeamLead), timing);
                    break;

                case RegistrationOutcomeKind.Refused:
                case RegistrationOutcomeKind.MintFailed:
                    // Nothing was registered, so there is nothing to raise or persist.
                    break;
            }

            return outcome.Result;
        }

        /// <summary>
        /// Registration writes (profile + activity) that run on the register_terminal request path under
        /// one gate admission with a budget, or queue for the background when it runs out (task cd0c3383).
        /// The chain is <see cref="DeferredGatedWriteChain"/>; the broker supplies the writes and the
        /// liveness rule through <see cref="IDeferredGatedWriteHost"/>.
        /// </summary>
        /// <remarks>
        /// <para>Why: these writes had no budget of their own. <c>SaveTerminalActivity</c> waits up to
        /// <see cref="SqliteWriteGate.DefaultAcquireTimeoutMs"/> for the gate, and the profile writes are
        /// ungated autocommits that can each burn the 5s <c>busy_timeout</c> behind a code-graph chunk.
        /// Right after MT starts, that stacked to the MCP client's 15s timeout and register_terminal
        /// failed outright.</para>
        /// <para>One admission, as <c>SessionLineageService.RegisterSession</c> does: the inner gated write
        /// passes through reentrantly, and the ungated profile writes cannot meet an in-process chunk
        /// holding the SQLite lock, because the chunk needs the same gate. Holding the gate across
        /// <c>ProfilesUpdated</c>/<c>ActivityUpdated</c> is safe because every subscriber marshals with
        /// <c>BeginInvoke</c>; nothing here waits for the UI thread.</para>
        /// <para>On exhaustion the write is logged and queued, never a registration failure. A queued write
        /// is dropped only if it still fails after the chain's bounded retries, and that is logged at
        /// Warning. The row and its message queue already exist, so the terminal is routable, and it is
        /// LISTED too, because <see cref="GetTerminals"/> no longer consults the profile's online flag
        /// (pipeline run 1). What a queued write delays is the profile row and the activity line.</para>
        /// </remarks>
        private readonly DeferredGatedWriteChain _registrationWrites;

        /// <summary>Completes when no registration write is queued or running. Test seam.</summary>
        internal Task DeferredRegistrationWrites => _registrationWrites.WhenIdle;

        private GatedWriteOutcome RunRegistrationWrite(GatedWrite write, int budgetMs = SqliteWriteGate.RegisterPathAcquireBudgetMs)
            => _registrationWrites.RunOrQueue(write, budgetMs);

        /// <summary>Reuse/mint: create the profile if absent and bring it online, plus the "Connected" activity.</summary>
        private GatedWrite ProfileRegistrationWrite(string name, bool isTeamLead)
        {
            return new GatedWrite(
                name,
                $"profile|{name}|{isTeamLead}",
                Inline: () => ApplyRegistrationProfile(name, isTeamLead),
                Deferred: () => ApplyRegistrationProfile(name, isTeamLead),
                WhenGone: null);
        }

        /// <summary>
        /// DocId rename. Queued, it must not mark the OLD name offline if a live terminal holds that name
        /// by then (another placeholder usually still holds "Unassigned"); and if the NEW name is gone by
        /// then, it still does the old-name-offline half, which the synchronous path always did.
        /// </summary>
        private GatedWrite RenameRegistrationWrite(string oldName, string newName, bool isTeamLead)
        {
            return new GatedWrite(
                newName,
                $"rename|{oldName}|{newName}|{isTeamLead}",
                Inline: () => ApplyRenameProfileTransition(oldName, newName, isTeamLead, keepOldNameIfLive: false),
                Deferred: () => ApplyRenameProfileTransition(oldName, newName, isTeamLead, keepOldNameIfLive: true),
                WhenGone: () =>
                {
                    if (!IsAgentNameHeldByLiveTerminal(oldName))
                        MarkRenamedFromProfileOffline(oldName);
                });
        }

        /// <summary>
        /// Gate budget for the "Just connected" seed a <c>TerminalRegistered</c> subscriber writes (task
        /// cd0c3383). Far below <see cref="SqliteWriteGate.RegisterPathAcquireBudgetMs"/> on purpose: the
        /// subscriber runs on the registration's request thread BEFORE the broker's own registration write,
        /// which still gets its full 2s. Giving the seed 2s as well would let one registration wait two
        /// budgets. 250ms still admits it past a short competing write; past that it is queued, and the
        /// registration write then queues behind it without waiting a budget of its own.
        /// </summary>
        internal const int ConnectedActivitySeedBudgetMs = 250;

        /// <summary>
        /// Records the "Just connected" activity line for a terminal that has just registered, without
        /// holding the registration (task cd0c3383). Called by MainForm's <c>TerminalRegistered</c> handler,
        /// which runs on the register_terminal request thread. Written now if the gate is free within
        /// <see cref="ConnectedActivitySeedBudgetMs"/>, otherwise queued in order with the registration write.
        /// </summary>
        public void SeedConnectedActivity(string name)
        {
            Action write = () => ActivityService?.UpdateActivity(name, "idle", "Just connected");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ran = RunRegistrationWrite(
                new GatedWrite(name, $"seed|{name}", Inline: write, Deferred: () => { write(); return true; }, WhenGone: null),
                ConnectedActivitySeedBudgetMs);

            // Recorded on the registration this seed belongs to, when called from its dispatch.
            var timing = _currentRegistrationTiming;
            if (timing != null)
            {
                timing.SeedMs = sw.ElapsedMilliseconds;
                timing.SeedQueued = ran != GatedWriteOutcome.Inline;
                timing.Seed = DescribeRegistrationWrite(ran, timing.SeedMs, seedQueued: false);
            }
        }

        bool IDeferredGatedWriteHost.IsNameLive(string name) => IsAgentNameHeldByLiveTerminal(name);

        /// <summary>A disconnect raced the deferred write; apply its offline half again.</summary>
        void IDeferredGatedWriteHost.OnNameGoneAfterWrite(string name) => _profileService.SetProfileOffline(name);

        void IDeferredGatedWriteHost.LogInfo(string message) => LogInfo("RegisterTerminal " + message);

        void IDeferredGatedWriteHost.LogWarning(string message) => LogWarning("RegisterTerminal " + message);

        /// <summary>
        /// Auto-create the profile if absent, then bring it online. Shared by the reuse and mint paths,
        /// which carried two near-identical copies of this block before Run 5.
        /// </summary>
        /// <returns>False when the write did not land (an exception, or SetProfileOnline reporting
        /// failure). The inline path ignores it, as before; the deferred path retries on it (task
        /// cd0c3383, Adversary run 1), because nobody else would notice a lost background write.</returns>
        private bool ApplyRegistrationProfile(string name, bool isTeamLead)
        {
            // Skip creating profiles for "Unassigned" and temporary agents (e.g. "Agent Alice")
            try
            {
                if (!name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase) && !IsTemporaryAgent(name))
                {
                    if (!_profileService.ContainsProfile(name))
                    {
                        // Persist-first auto-create (offline; set online below)
                        _profileService.InsertProfile(new TeamMemberProfile
                        {
                            Id = name,
                            DisplayName = name,
                            IsOnline = false,  // Start offline, will be set online below
                            IsTeamLead = isTeamLead,
                            CreatedAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow
                        });
                        DebugLogService?.Info("MessageBroker", $"Auto-created profile for terminal: {name}");
                    }
                    else if (isTeamLead)
                    {
                        // Update existing profile's IsTeamLead flag (write path: clone→persist→swap)
                        _profileService.MutateProfile(name, p => p.IsTeamLead = true);
                    }

                    // Set profile online now that terminal is registering
                    var online = SetProfileOnline(name);
                    if (!online.Success)
                    {
                        DebugLogService?.Error("MessageBroker", $"Failed to set profile online: {name}: {online.Error}");
                        return false;
                    }

                    // Trigger status bar refresh after profile update
                    ActivityService?.UpdateActivity(name, "idle", "Connected");
                }
                else
                {
                    DebugLogService?.Warning("MessageBroker", $"Skipping profile creation for placeholder/agent: {name}");
                }

                return true;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to create/update profile: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Move the profile online-ness from the placeholder's old name to the adopted real name.
        /// </summary>
        /// <param name="keepOldNameIfLive">True on the deferred path: by then a live terminal may hold the
        /// old name again, and marking it offline would be wrong (pipeline run 1). False keeps the
        /// synchronous path exactly as it was.</param>
        /// <returns>False when an exception stopped the transition (see ApplyRegistrationProfile).</returns>
        private bool ApplyRenameProfileTransition(string oldName, string newName, bool isTeamLead, bool keepOldNameIfLive)
        {
            try
            {
                if (keepOldNameIfLive && IsAgentNameHeldByLiveTerminal(oldName))
                {
                    LogInfo($"Rename {oldName} -> {newName}: '{oldName}' is held by a live terminal again; left online.");
                }
                else
                {
                    MarkRenamedFromProfileOffline(oldName);
                }

                // Mark NEW profile online (or create if doesn't exist)
                // Skip profile creation for temporary agents (e.g. "Agent Alice")
                if (!IsTemporaryAgent(newName))
                {
                    if (_profileService.ContainsProfile(newName))
                    {
                        _profileService.MutateProfile(newName, p =>
                        {
                            p.IsOnline = true;
                            p.UpdatedAt = DateTime.UtcNow;
                        });
                        DebugLogService?.Info("MessageBroker", $"Marked new profile online: {newName}");
                    }
                    else
                    {
                        // Create new profile online (persist-first via the write path)
                        _profileService.InsertProfile(new TeamMemberProfile
                        {
                            Id = newName,
                            DisplayName = newName,
                            IsOnline = true, // Online because registration is happening
                            IsTeamLead = isTeamLead,
                            CreatedAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow
                        });
                        DebugLogService?.Info("MessageBroker", $"Created new profile online: {newName}");
                    }
                }
                else
                {
                    DebugLogService?.Warning("MessageBroker", $"Skipping profile creation for temporary agent: {newName}");
                }

                return true;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to handle profile transitions: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// The first half of a rename's profile transition: the name the terminal renamed FROM goes
        /// offline. Split out (task cd0c3383) so a deferred rename whose new name is no longer live still
        /// does this half.
        /// </summary>
        private void MarkRenamedFromProfileOffline(string oldName)
        {
            // Mark OLD profile offline (write path: clone→persist→swap; no-op if not cached)
            if (_profileService.MutateProfile(oldName, p =>
            {
                p.IsOnline = false;
                p.UpdatedAt = DateTime.UtcNow;
            }) != null)
            {
                DebugLogService?.Info("MessageBroker", $"Marked old profile offline: {oldName}");
            }
        }

        /// <summary>
        /// Unregister a terminal.
        /// </summary>
        public void UnregisterTerminal(string terminalId)
        {
            // ⚠️ THE LOOKUP AND THE MUTATION MUST BE ATOMIC AGAINST REGISTRATION (Run 6, debugger HIGH).
            // 4c3f60d added _registrationLock to fix a check-then-act on IsConnected/ChannelPort — and
            // enrolled only the REGISTRATION writers. This method mutates the same fields, so the race
            // it was meant to close stayed open from the other side. See DisconnectTerminalByName for
            // the full interleaving; it applies here too, minus the port clear.
            //
            // Side effects stay OUTSIDE the lock for the same reason as ApplyRegistrationSideEffects:
            // RaiseSafe reaches WinForms handlers that marshal to the UI thread, and SetProfileOffline
            // writes SQLite. Holding a process-wide lock across either is a deadlock.
            TerminalInfo terminal;
            bool wasConnected = false;
            MessagingCredential credentialAtTeardown = null;

            lock (_registrationLock)
            {
                // Look up by dictionary key first, then fall back to DocId.
                //
                // ⚠️ PREFER THE CONNECTED ROW (d1151661 pipeline Run 3, debugger). Rows are never
                // removed, so one docId can own a disconnected row AND a live one. That happens when
                // a tab's session was reaped or /quit and a new session registered from the same tab.
                // An unordered FirstOrDefault could pick the corpse and leave the live row connected
                // after its tab closed.
                if (!_terminals.TryGetValue(terminalId, out terminal))
                {
                    terminal = _terminals.Values
                        .Where(t => !string.IsNullOrEmpty(t.DocId)
                                    && t.DocId.Equals(terminalId, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(t => t.IsConnected)
                        .FirstOrDefault();
                }

                if (terminal != null)
                {
                    wasConnected = terminal.IsConnected;
                    terminal.IsConnected = false;

                    // ⚠️ CLEAR THE ROUTE TOO — the two teardown paths used to disagree (Run 6 debugger,
                    // MEDIUM). DisconnectTerminalByName nulls the port "to prevent delivery to a dead
                    // channel server"; this path did not, and rows are never removed from _terminals,
                    // so a closed tab left a row holding a port from the recycled 8800-8899 range. A
                    // later name-match registration that presents no port revives that row and inherits
                    // it, and the owner-change port clear only fires when previousOwnerDied — false for
                    // a row that never bound an owner pid. Net effect: the exact misdelivery the other
                    // path's comment says the null exists to prevent.
                    //
                    // There is no reason a UI-side teardown may keep a route that a session-end teardown
                    // may not: in both cases the session owning that channel server is going away. A
                    // terminal that comes back gets a port from its own channel server's next report,
                    // which is the only source that can prove the port is live.
                    terminal.ChannelPort = null;
                    credentialAtTeardown = SnapshotMessagingCredential(terminal.Name);
                }
            }

            // ⚠️ AN ALREADY-DISCONNECTED ROW GETS NO SECOND TEARDOWN (d1151661 pipeline Run 3,
            // debugger). Its teardown already ran, whether reaper, /quit, or the other of the two
            // tab-close paths that both land here. Repeating it is not idempotent, because both
            // effects below are keyed by NAME. After the reaper freed a dead Diana's name and Diana
            // relaunched elsewhere, closing the old tab evicted the live Diana's Attention card and
            // marked her profile offline, which hides her from GetTerminals.
            if (terminal != null && wasConnected)
            {
                // Read BEFORE the liveness check below, so a same-name terminal that starts between
                // that check and the close mark voids the mark instead of being suppressed by it
                // (task 891488b3; see AgentAttentionService._startTokens).
                long attentionStartToken = AgentAttention.GetStartToken(terminal.Name);

                RaiseSafe(TerminalDisconnected, terminal);

                // Set profile offline through the write path: DB flag + coherent cache swap + broadcast,
                // with its own error handling (ProfileService logs + returns a result, never throws here).
                // Name-keyed, so only when no other live row holds the name.
                if (!IsAgentNameHeldByLiveTerminal(terminal.Name))
                {
                    _profileService.SetProfileOffline(terminal.Name);
                    ClearTornDownMessagingCredential(terminal.Name, credentialAtTeardown);

                    // This method is MultiTerminal tearing the terminal down (tab close, close_helper,
                    // Dispose, process exit, Launch-as), so rows its session still has in flight are
                    // late: stop them bringing its Attention card back (task 891488b3). Deliberately
                    // not in DisconnectTerminalByName, which the SessionEnd hook also calls on /clear
                    // while the pane and its agent carry on.
                    if (!IsTemporaryAgent(terminal.Name)
                        && !terminal.Name.Equals("Unassigned", StringComparison.OrdinalIgnoreCase))
                    {
                        AgentAttention.NoteTerminalClosed(terminal.Name, attentionStartToken);
                    }
                }
            }
        }

        /// <summary>
        /// Disconnect a terminal by name. Used by session-end hooks to properly
        /// update both in-memory state and database.
        /// </summary>
        public bool DisconnectTerminalByName(string name)
        {
            // ⚠️ THE LOOKUP AND THE MUTATION MUST BE ATOMIC AGAINST REGISTRATION (Run 6, debugger HIGH).
            //
            // Both sides arrive over REST on independent thread-pool threads, and the pairing happens at
            // EVERY SESSION END: the SessionEnd hook POSTs /api/messaging/disconnect while the channel
            // server's 30s drift heartbeat POSTs /api/messaging/register. Unsynchronized, the losing
            // interleaving was:
            //
            //   1. DecideRegistration reads existingByName — the row is connected.
            //   2. It spends the window in ResolveOwnerLiveness / TryGetProcessStartTime, each of which
            //      enumerates the system process table. This is the SAME wide window the 16-racer test
            //      documents; under any real contention the racers land inside it.
            //   3. THIS METHOD sets IsConnected = false and ChannelPort = null.
            //   4. Registration resumes and writes IsConnected = true and ChannelPort = <its port>.
            //
            // The row then reads connected while holding the port of a channel server that has exited.
            // Ports 8800-8899 are recycled, so that number may already belong to a DIFFERENT live
            // terminal whose channel server does not check the envelope's `to` field — one agent's
            // messages land in another's session with nothing reporting it. That is precisely the
            // outcome the `ChannelPort = null` below exists to prevent, so the race defeated the one
            // line written to stop it. And because the row is nonce-bearing, existingCarriesProof stays
            // true, so gate (4) then refuses the name's real owner for MT's whole uptime.
            //
            // Side effects stay OUTSIDE the lock (RaiseSafe marshals to the UI thread; SetProfileOffline
            // writes SQLite) — the same decide/apply split as DecideRegistration.
            TerminalInfo terminal;
            MessagingCredential credentialAtTeardown;

            lock (_registrationLock)
            {
                credentialAtTeardown = SnapshotMessagingCredential(name);
                terminal = _terminals.Values.FirstOrDefault(t =>
                    t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && t.IsConnected);

                if (terminal != null)
                {
                    terminal.IsConnected = false;
                    terminal.ChannelPort = null; // Clear stale port to prevent delivery to dead channel server
                }
            }

            if (terminal != null)
            {
                RaiseSafe(TerminalDisconnected, terminal);
            }

            // Update profile status even if no terminal row was found in memory — unless another live
            // row still carries the name (d1151661 pipeline Run 3). This method can only take the FIRST
            // connected match, so with two same-name rows the other one is still there, and a
            // name-keyed offline write would hide it.
            if (!IsAgentNameHeldByLiveTerminal(name))
            {
                SetProfileOffline(name);
                ClearTornDownMessagingCredential(name, credentialAtTeardown);
            }

            DebugLogService?.Info("MessageBroker", $"DisconnectTerminalByName: {name} (terminal found: {terminal != null})");
            return true;
        }

        /// <summary>
        /// Every <c>IsConnected</c> terminal, unfiltered by profile online
        /// status or temporary-agent rules. Used by the
        /// <see cref="WorktreePruning"/> broadcast subscriber so subagents
        /// (names like "Agent Alice") — exactly the shells most likely to
        /// hold cwd inside a worktree — also receive the eviction signal.
        /// <see cref="GetTerminals"/>'s filtering is appropriate for UI
        /// listings but wrong for broadcast audiences (task db4b18c6 cycle
        /// 2, debugger HIGH finding).
        /// </summary>
        public List<TerminalInfo> GetAllConnectedTerminals()
        {
            return _terminals.Values.Where(t => t.IsConnected).ToList();
        }

        /// <summary>
        /// Narrowed audience for the <see cref="WorktreePruning"/> eviction
        /// broadcast: only terminals that could plausibly hold cwd inside the
        /// task's worktree — the <paramref name="actingAgent"/> (the agent that
        /// drove the task to done — may be a helper, not the recorded
        /// assignee), the task's assignee + helpers, and ALL temporary
        /// <c>"Agent *"</c> subagents. Unrelated
        /// named peer terminals (another agent working a different task) are
        /// excluded so they don't render the control envelope as visible
        /// channel noise (task d32c80eb).
        ///
        /// <para>Broadcasting <see cref="WorktreePruning"/> to
        /// <see cref="GetAllConnectedTerminals"/> meant every peer terminal
        /// surfaced the raw <c>{type:"worktree_pruning",...}</c> JSON as a
        /// <c>← multiterminal-channel</c> line. The visible render is Claude
        /// Code's channel feature (MT can't suppress a delivered message per
        /// se), so the only lever is the recipient set.</para>
        ///
        /// <para>Subagents register as <c>"Agent {name}"</c> where
        /// <c>{name}</c> is the Task-tool label / subagent_type — NOT the
        /// spawning agent's name (see activity-hook.js <c>registerSubagent</c>)
        /// — and the spawner link lives only in the subagent's
        /// <c>MULTITERMINAL_SPAWNER</c> env, not in <see cref="TerminalInfo"/>.
        /// So a subagent cannot be attributed to its parent by name; we keep
        /// every connected subagent (transient, few, and the shells most
        /// likely to be cwd-inside per task db4b18c6) rather than risk
        /// stranding one. Only named non-assignee/non-helper terminals are
        /// trimmed — exactly the bystander noise being fixed.</para>
        /// </summary>
        public List<TerminalInfo> GetWorktreeEvictionAudience(string taskId, string actingAgent)
        {
            var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(actingAgent)) named.Add(actingAgent);

            var task = !string.IsNullOrEmpty(taskId) ? GetTask(taskId) : null;
            if (task != null)
            {
                if (!string.IsNullOrWhiteSpace(task.Assignee)) named.Add(task.Assignee);
                if (task.Helpers != null)
                {
                    foreach (var h in task.Helpers)
                    {
                        if (!string.IsNullOrWhiteSpace(h)) named.Add(h);
                    }
                }
            }

            return GetAllConnectedTerminals()
                .Where(t => t?.Name != null && (IsTemporaryAgent(t.Name) || named.Contains(t.Name)))
                .ToList();
        }

        /// <summary>
        /// Resolves a presented launch nonce to the CONNECTED terminal that holds it, or null
        /// (task b42b1883, item 2).
        ///
        /// <para>Used by the GitHub token mint endpoint as both the authentication check and the
        /// attribution: MT's REST API is loopback and unauthenticated by design, so without this any
        /// local process could ask for a bot token. The nonce is per-launch, injected into the
        /// terminal's environment, and already redacted from the debug log — existing machinery rather
        /// than a second secret.</para>
        ///
        /// <para><b>⚠️ An empty or missing nonce matches NOTHING, and that guard is the whole method.</b>
        /// Rows legitimately carry an empty <c>LaunchNonce</c> — a terminal MT did not launch has no
        /// nonce to seed — so a naive equality test would let a caller presenting <c>""</c> match every
        /// one of them and mint under the first. The check is "does this SECRET identify a terminal",
        /// never "do these two values happen to be equal".</para>
        ///
        /// <para>Ordinal comparison rather than a fixed-time one is deliberate. The threat model here is
        /// a local process, and a local process that could mount a timing attack against this could
        /// equally read the nonce out of the target terminal's environment — constant-time comparison
        /// would imply a guarantee the surrounding design does not make.</para>
        /// </summary>
        public TerminalInfo GetConnectedTerminalByLaunchNonce(string nonce)
        {
            if (string.IsNullOrEmpty(nonce)) return null;

            return _terminals.Values.FirstOrDefault(t =>
                t != null
                && t.IsConnected
                && !string.IsNullOrEmpty(t.LaunchNonce)
                && string.Equals(t.LaunchNonce, nonce, StringComparison.Ordinal));
        }

        /// <summary>
        /// The connected row for the PANE this launch nonce belongs to: like
        /// <see cref="GetConnectedTerminalByLaunchNonce"/>, but only rows that carry a DocId.
        ///
        /// <para><b>Why a second method (task 7f389704, pipeline debugger).</b> Everything in a pane shares
        /// its environment, so a subagent or a re-registration under another name presents the pane's
        /// DocId AND nonce. The broker rejects the DocId claim and mints a fresh row with DocId cleared,
        /// but that row still records the nonce it was shown. Two connected rows then share one nonce,
        /// and the unfiltered lookup's FirstOrDefault over a ConcurrentDictionary returns either. For a
        /// caller that needs the pane (spawn attribution, close_helper, job collection) the DocId-less
        /// row is the wrong answer, and it failed those callers closed at random.</para>
        ///
        /// <para>Not folded into the original method: its other caller, the GitHub token mint, uses the
        /// row for attribution too, and changing which row it attributes to is outside this ticket.</para>
        /// </summary>
        public TerminalInfo GetConnectedPaneByLaunchNonce(string nonce)
        {
            if (string.IsNullOrEmpty(nonce)) return null;

            return _terminals.Values.FirstOrDefault(t =>
                t != null
                && t.IsConnected
                && !string.IsNullOrEmpty(t.DocId)
                && !string.IsNullOrEmpty(t.LaunchNonce)
                && string.Equals(t.LaunchNonce, nonce, StringComparison.Ordinal));
        }

        /// <summary>
        /// Get all registered terminals that are reachable: connected, not a temporary subagent, and
        /// whose owner process is not PROVABLY dead. The Dead-only rule (and why Unknown must stay
        /// listed) is explained inline below.
        /// <para>The profile's online flag is deliberately NOT consulted (task cd0c3383, pipeline run 1).
        /// It used to be: a connected row whose cached profile read offline was hidden. That rule came in
        /// with the initial commit and nothing documents it. The paths that mark a profile offline either
        /// disconnect the row too (unregister, disconnect-by-name, the reaper), run when there are no rows
        /// (SetAllProfilesOffline at start and exit), or are the rename path (MarkRenamedFromProfileOffline),
        /// which marks the OLD name offline without disconnecting anything. The renamed row carries the new
        /// name, so the old flag does not touch it; and if another live terminal still holds the old name
        /// (a second "Unassigned" placeholder), that terminal is connected and should be listed, which the
        /// flag would have prevented. So the flag only ever hid rows it had no business hiding: that one,
        /// a returning agent whose registration write was deferred behind a busy write gate, and one whose
        /// profile write failed. All are connected and routable. <see cref="GetOnlineAgentNames()"/> reads
        /// through this method, so it carried the same filter until this change; it now answers from row
        /// connection plus owner liveness as well.</para>
        /// <para>One side effect, rare and deliberate: a stale duplicate row still connected under a
        /// renamed-from name is now listed. The rename marked that name's profile offline, and the flag
        /// used to hide the row by accident rather than by any rule about duplicates. If such rows need
        /// hiding, that needs its own rule keyed on the row, not on a profile flag it happens to share.</para>
        /// <para>This is the UI-LISTING view. It is the wrong accessor for "is this name taken" —
        /// see <see cref="GetAllConnectedTerminals"/> and the note at MainForm.PreRegisterTerminal.</para>
        /// </summary>
        public List<TerminalInfo> GetTerminals()
        {
            return _terminals.Values.Where(t =>
            {
                // Must be connected
                if (!t.IsConnected) return false;

                // Exclude temporary subagents (e.g. "Agent Alice") from terminal listings
                if (IsTemporaryAgent(t.Name)) return false;

                // A row whose owner process is PROVABLY gone is a ghost until the liveness reaper's
                // next sweep (~30s; none at all where MainForm does not host it). An adopted session
                // has no docId for UnregisterTerminal and no MULTITERMINAL_NAME for the SessionEnd
                // hook's disconnect POST, so this read-time filter is what keeps the Owner from
                // seeing terminals that have quit during that window (task d1151661; the same
                // population documented on ResolveOwnerLiveness).
                //
                // ⚠️ Dead ONLY. Unknown and Unowned MUST stay listed. Collapsing "cannot verify"
                // into "gone" is the Run 2 defect recorded in ResolveOwnerLiveness's own remarks: a
                // Win32Exception — MT unelevated while claude is elevated, a protected process, a
                // cross-session pid — makes a LIVE owner read as a corpse. Hiding those would erase
                // live terminals from the roster and leave them unmessageable, which is strictly
                // worse than the ghost this filter removes.
                // Ordered LAST among the cheap predicates: this one enumerates the process table,
                // so a row the free string check would reject anyway must not pay for a probe.
                return ResolveOwnerLiveness(t) != OwnerLiveness.Dead;
            }).ToList();
        }

        /// <summary>
        /// The names of agents that are actually REACHABLE right now, case-insensitive.
        ///
        /// <para>"Online" had two meanings and they disagreed. <see cref="GetTerminals"/> answers it
        /// from live terminals; four other sites answered it from <c>profile.IsOnline</c>, a stored
        /// flag that is set on registration and cleared by an explicit disconnect. For a session that
        /// simply died, only the liveness reaper clears it, ~30s later at best. Until then those sites
        /// reported corpses as online — including
        /// <c>GET /api/team/roster</c>, which backs the <c>get_team_roster</c> MCP tool. That is the
        /// tool AGENTS use to decide who to talk to, so the stale flag was not merely cosmetic: it
        /// invited an agent to message a terminal that no longer exists (task d1151661).</para>
        ///
        /// <para>Two endpoints in <c>TeamController</c> alone disagreed — <c>/api/team/profiles</c>
        /// derived it from live terminals while <c>/api/team/roster</c> read the flag. This exists so
        /// there is ONE answer to "is X online" rather than four copies free to drift again.</para>
        ///
        /// <para>Derived, never stored: it inherits every filter <see cref="GetTerminals"/> applies,
        /// owner-liveness included, so it cannot fall out of date the way the flag did.</para>
        /// </summary>
        public HashSet<string> GetOnlineAgentNames() => GetOnlineAgentNames(GetTerminals());

        /// <summary>
        /// The projection half of <see cref="GetOnlineAgentNames()"/>, over a list the caller already
        /// holds.
        /// <para>Callers that also need the terminal rows themselves must use this overload rather
        /// than calling both, and not for cost alone: two calls are two INDEPENDENT SNAPSHOTS, so a
        /// terminal dying between them lands in one and not the other. That renders a single payload
        /// carrying two different answers to "is this agent online" — which is the exact defect this
        /// helper exists to remove.</para>
        /// <para>⚠️ PRECONDITION: <paramref name="reachableTerminals"/> MUST be a
        /// <see cref="GetTerminals"/> result. This method PROJECTS, it does not filter — the liveness
        /// guarantee lives in the argument, not here. Passing
        /// <see cref="GetAllConnectedTerminals"/> compiles perfectly and reports dead owners and
        /// temporary "Agent *" subagents as online, which is precisely the defect this helper was
        /// added to remove.</para>
        /// </summary>
        public HashSet<string> GetOnlineAgentNames(IEnumerable<TerminalInfo> reachableTerminals)
        {
            return new HashSet<string>(
                (reachableTerminals ?? Enumerable.Empty<TerminalInfo>())
                    .Select(t => t?.Name)
                    .Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when some connected row whose owner is not provably Dead carries
        /// <paramref name="name"/>. This is the ONE rule every name-keyed teardown effect checks
        /// first (task d1151661, pipeline Run 3).
        /// <para>Rows are keyed by terminal id, but three teardown effects are keyed by NAME: marking the
        /// profile offline, the Attention rail's card eviction (<c>NoteTerminalGone(name)</c>), and, on
        /// a pane close, the Attention close mark (<c>NoteTerminalClosed</c>, task 891488b3). So a
        /// teardown of ONE row applied to the whole name signs out every same-name terminal. Freed names
        /// made that routine: the reaper releases a dead Diana's name, the Owner relaunches Diana
        /// elsewhere, then closes the old tab. Without this check, that close would hide the live
        /// Diana and delete her card.</para>
        /// <para>Row-keyed effects are NOT gated by this: <see cref="TerminalDisconnected"/> still fires
        /// for the row, because the Office panel removes characters by terminal id.</para>
        /// <para>Call it after the row being torn down has been marked disconnected, so that row does
        /// not count. A row revived in the meantime DOES count, which is correct: it is live.</para>
        /// </summary>
        public bool IsAgentNameHeldByLiveTerminal(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;

            return _terminals.Values.Any(t =>
                t.IsConnected
                && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)
                && ResolveOwnerLiveness(t) != OwnerLiveness.Dead);
        }

        /// <summary>
        /// A connected row whose owner read as <c>Dead</c>, together with the owner identity it was
        /// judged against. <see cref="TryReapDeadOwner"/> refuses to act unless the row still carries
        /// that exact identity.
        /// </summary>
        internal readonly record struct DeadOwnerCandidate(TerminalInfo Terminal, int? OwnerPid, DateTime? OwnerStartTime);

        /// <summary>
        /// Turns every provably-Dead owner into a real disconnect, and returns the names released.
        /// Called on a timer by <see cref="TerminalLivenessReaper"/> (task d1151661 item 3).
        /// <para><see cref="GetTerminals"/> already HIDES these rows, but hiding is a read-time answer and
        /// five consumers never ask it — Attention, Office, the Tasks panel, the Dashboard header and
        /// Chat all react to <see cref="TerminalDisconnected"/>, which only an explicit teardown raises.
        /// A session that simply died raised nothing, so its Attention card stayed until MT restarted.
        /// Found in Owner testing: a force-killed Diana left the Terminals list and kept her card.</para>
        /// <para>⚠️ Dead ONLY, the same rule as <see cref="GetTerminals"/>: an Unknown owner is a live
        /// terminal we could not probe, and Unowned rows (gateway, spawned agents) can never be probed.</para>
        /// </summary>
        public IReadOnlyList<string> ReapDeadOwnerTerminals()
        {
            var released = new List<string>();
            foreach (DeadOwnerCandidate candidate in FindDeadOwnerCandidates())
            {
                if (TryReapDeadOwner(candidate)) released.Add(candidate.Terminal.Name);
            }

            return released;
        }

        /// <summary>
        /// Phase one of <see cref="ReapDeadOwnerTerminals"/>: probe WITHOUT the registration lock, since
        /// every probe enumerates the process table and the lock serializes every registration.
        /// </summary>
        internal List<DeadOwnerCandidate> FindDeadOwnerCandidates()
        {
            var candidates = new List<DeadOwnerCandidate>();
            foreach (TerminalInfo terminal in _terminals.Values)
            {
                if (!terminal.IsConnected) continue;

                // Snapshot the pair BEFORE probing, for the same torn-write reason ResolveOwnerLiveness
                // gives. Snapshotting after would let a rebind landing mid-probe hand phase two a
                // live owner's identity stamped with a dead owner's verdict.
                int? ownerPid = terminal.OwnerPid;
                DateTime? ownerStart = terminal.OwnerStartTime;

                // ⚠️ The ONLY eligibility rule, deliberately. No separate "skip rows without a pid or
                // start time" guard: that would decide Unowned and Unknown BEFORE this line, so the
                // tests for those states would stay green even with this predicate weakened to
                // `== Alive`. They must go through the same three-state classification that decides
                // Dead.
                if (ResolveOwnerLiveness(terminal) != OwnerLiveness.Dead) continue;

                // The probe read the row's fields again. If they moved, the verdict belongs to a
                // different owner than the one snapshotted — skip; the next sweep judges it afresh.
                if (terminal.OwnerPid != ownerPid || terminal.OwnerStartTime != ownerStart) continue;

                candidates.Add(new DeadOwnerCandidate(terminal, ownerPid, ownerStart));
            }

            return candidates;
        }

        /// <summary>
        /// Phase two: tear down ONE row, only if it is still exactly the row that was judged dead.
        /// <para>⚠️ ROW-TARGETED, NOT <see cref="DisconnectTerminalByName"/>. That method takes the
        /// FIRST connected row with the name, so if a new session registered the same name in between,
        /// it would disconnect the LIVE session instead of the dead one. The relaunch that makes this
        /// real is ordinary: the Owner restarts an agent in the same tab under the same name.</para>
        /// <para>A name-match registration REUSES the row object and rebinds its owner, so the row
        /// reference alone does not prove identity. Inside the lock the row must still be connected
        /// AND carry the snapshotted (pid, start time). No reprobe is needed: a process that has
        /// exited cannot come back with the same pid AND the same start time.</para>
        /// <para>Side effects run AFTER the lock, as in the other two teardown paths
        /// (<c>_registrationLock</c> is a leaf lock: RaiseSafe marshals to the UI thread, and
        /// SetProfileOffline writes SQLite).</para>
        /// </summary>
        /// <returns>True if this call released the row.</returns>
        internal bool TryReapDeadOwner(DeadOwnerCandidate candidate)
        {
            TerminalInfo terminal = candidate.Terminal;
            if (terminal == null) return false;
            MessagingCredential credentialAtTeardown;

            lock (_registrationLock)
            {
                if (!terminal.IsConnected
                    || terminal.OwnerPid != candidate.OwnerPid
                    || terminal.OwnerStartTime != candidate.OwnerStartTime)
                {
                    return false;
                }

                terminal.IsConnected = false;
                terminal.ChannelPort = null;
                credentialAtTeardown = SnapshotMessagingCredential(terminal.Name);
            }

            // A registration can revive the row in the gap since release. Firing a disconnect for a
            // terminal that is connected again would drop a live agent's Attention card and hide it
            // from GetTerminals through its offline profile — so re-check. This narrows the gap
            // to the few instructions before the raise; DisconnectTerminalByName has the same gap.
            if (terminal.IsConnected) return false;

            RaiseSafe(TerminalDisconnected, terminal);

            // Name-keyed, so only if no live row still carries the name. No by-reference exclusion
            // of this row: if it was revived after the check above, it is live and must count
            // (security Run 3 LOW 1).
            bool nameStillLive = IsAgentNameHeldByLiveTerminal(terminal.Name);
            if (!nameStillLive)
            {
                _profileService.SetProfileOffline(terminal.Name);
                if (ReapClearsMessagingCredentials)
                    ClearTornDownMessagingCredential(terminal.Name, credentialAtTeardown);
            }

            DebugLogService?.Info("MessageBroker", $"Reaped '{terminal.Name}': owner pid {candidate.OwnerPid} is dead, so it is disconnected and TerminalDisconnected was raised (profile offline: {!nameStillLive}). task d1151661");
            return true;
        }

        /// <summary>
        /// The credential held for <paramref name="name"/> at the moment a teardown decides to act.
        /// Called under <c>_registrationLock</c>, beside the <c>IsConnected = false</c> write.
        /// </summary>
        private MessagingCredential SnapshotMessagingCredential(string name)
            => MessagingCredentials.TryGet(name, out MessagingCredential credential) ? credential : null;

        /// <summary>
        /// Drops a torn-down terminal's native messaging ingress (ticket 0ff1b520, item 14). Before this,
        /// only <c>POST /api/messaging/disconnect</c> cleared it, so a crashed, reaped or closed terminal
        /// left a live token for a dead pipe in memory until MT restarted, and <c>HasSessionRoute</c>
        /// went on reporting a route that could not deliver.
        /// <para>Callers invoke this inside the same <c>!IsAgentNameHeldByLiveTerminal</c> guard as the
        /// offline write, because the store is keyed by NAME exactly like the profile: if another live
        /// row carries the name, the credential is that session's.</para>
        /// <para>⚠️ Compare-and-clear, not <see cref="MessagingCredentialStore.Clear"/>. The snapshot is
        /// taken under the lock when the teardown decides; this runs after it, with the event raise and
        /// the SQLite write in between. A same-name session whose SessionStart hook stores its ingress
        /// in that gap replaces the entry, so the clear misses it rather than cutting the new session
        /// off. NOT covered, because name is the only key: a new session that stores BEFORE the
        /// teardown decides and has not registered a live row yet. Telling those apart needs the Claude
        /// session id on the terminal row, which nothing records today.</para>
        /// </summary>
        private void ClearTornDownMessagingCredential(string name, MessagingCredential snapshot)
        {
            if (snapshot != null) MessagingCredentials.ClearIfCurrent(name, snapshot);
        }

        // ─── Credential-post proof (ticket 9a731cda item 3) ─────────────────────────────────────

        /// <summary>
        /// Whether <see cref="TryStoreMessagingCredentials"/> demands proof of origin from the poster.
        /// True in production; only the test assembly can turn it off.
        /// </summary>
        /// <remarks>
        /// A property rather than nothing, so that the <c>ca-embedded-v1</c> capability
        /// (<see cref="CaEmbeddedCapabilityProvider"/>) reads the switch this check branches on, and
        /// switching the check off withdraws the capability. It does NOT stop the capability outliving
        /// a deleted check: remove the branch and this stays true. What catches that is the behaviour
        /// tests with the switch on (CredentialPostProofTests' pid-mismatch facts);
        /// <c>Proof_switched_off_admits_a_mismatched_owner_pid</c> pins that the switch gates the check.
        /// </remarks>
        public bool CredentialPostProofEnforced { get; internal set; } = true;

        /// <summary>
        /// Whether <see cref="TryReapDeadOwner"/> clears the reaped terminal's messaging credentials.
        /// True in production; only the test assembly can turn it off. Read by
        /// <see cref="CaEmbeddedCapabilityProvider"/> for the same reason, and with the same limit, as
        /// <see cref="CredentialPostProofEnforced"/>: deleting the clear leaves this true, and it is the
        /// reap-clears facts in MessagingCredentialTeardownTests, not the capability, that catch it.
        /// <c>Reap_clearing_switched_off_leaves_the_credentials</c> pins that the switch gates the clear.
        /// </summary>
        public bool ReapClearsMessagingCredentials { get; internal set; } = true;

        /// <summary>
        /// The liveness reaper MainForm started, if any. Set by MainForm after <c>Start()</c>; null in a
        /// host that never starts one. Read by <see cref="CaEmbeddedCapabilityProvider"/>, which asks
        /// the instance whether it is running rather than assuming it is.
        /// </summary>
        public TerminalLivenessReaper LivenessReaper { get; set; }

        /// <summary>
        /// Stores a terminal's messaging credentials only if the poster proves it belongs to the
        /// terminal that currently holds <paramref name="name"/> (ticket 9a731cda item 3).
        /// </summary>
        /// <remarks>
        /// <para>The decision and the store happen together under <c>_registrationLock</c>, the lock
        /// registration and every teardown take to decide. Deciding under it and storing after it would
        /// let a rebind or a teardown land between the check and the write.</para>
        /// <para>Rules, applied to every CONNECTED row carrying the name (OrdinalIgnoreCase, untrimmed,
        /// as everywhere else in the broker) whose owner is not provably Dead:</para>
        /// <list type="bullet">
        /// <item>No such row: refused. A credential stored for a name nobody holds would route to
        /// whoever registers that name next.</item>
        /// <item>Row holds a launch nonce: a presented nonce must match it. An OMITTED nonce is
        /// accepted, because the deployed plugin SessionStart hook sends none; closing that is ticket
        /// c032a177 section D.</item>
        /// <item>Row has a bound owner pid and no nonce (the shape gate (4)'s pidProves accepts): the
        /// presented owner pid must be present and equal.</item>
        /// <item>Row with neither: accepted, as before this ticket.</item>
        /// </list>
        /// <para>Dead-owner rows are skipped, as gate (4) releases them: the process they would be
        /// compared against no longer exists. A name held only by such a row counts as not held.</para>
        /// <para>When two live rows share the name, every one must admit the poster. Admitting on any
        /// one would let the weakest row's rule decide for the stronger one.</para>
        /// </remarks>
        public CredentialPostVerdict TryStoreMessagingCredentials(
            MessagingCredentialStore store, string name, string sessionId, string socket, string token, int? ownerPid, string nonce)
        {
            ArgumentNullException.ThrowIfNull(store);

            lock (_registrationLock)
            {
                CredentialPostVerdict verdict = AuthorizeCredentialPostLocked(name, ownerPid, nonce);
                if (verdict != CredentialPostVerdict.Accepted) return verdict;

                return store.Store(name, sessionId, socket, token)
                    ? CredentialPostVerdict.Accepted
                    : CredentialPostVerdict.Invalid;
            }
        }

        private CredentialPostVerdict AuthorizeCredentialPostLocked(string name, int? ownerPid, string nonce)
        {
            if (string.IsNullOrEmpty(name)) return CredentialPostVerdict.NotConnected;

            List<TerminalInfo> holders = _terminals.Values
                .Where(t => t.IsConnected
                            && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)
                            && ResolveOwnerLiveness(t) != OwnerLiveness.Dead)
                .ToList();

            if (holders.Count == 0) return CredentialPostVerdict.NotConnected;
            if (!CredentialPostProofEnforced) return CredentialPostVerdict.Accepted;

            foreach (TerminalInfo row in holders)
            {
                if (!string.IsNullOrEmpty(row.LaunchNonce))
                {
                    if (!string.IsNullOrEmpty(nonce)
                        && !string.Equals(nonce, row.LaunchNonce, StringComparison.Ordinal))
                    {
                        return CredentialPostVerdict.NonceMismatch;
                    }

                    continue;
                }

                if (row.OwnerPid != null
                    && (ownerPid == null || ownerPid.Value != row.OwnerPid.Value))
                {
                    return CredentialPostVerdict.OwnerPidMismatch;
                }
            }

            return CredentialPostVerdict.Accepted;
        }

        /// <summary>
        /// Get or set remote mode. When on, hooks relay questions to ClaudeRemote and
        /// push notifications fire to the owner's phone. When off (user at desk), all
        /// phone-directed traffic short-circuits so the phone stays silent.
        /// Persisted via SettingsService so the value survives MT restart.
        ///
        /// Gate sites (keep in sync when adding new push paths):
        ///   MT:
        ///     - PermissionRelayService.Bridge / BridgeChoiceAsync / BridgePlanApprovalAsync / Notify
        ///     - NotificationsController.ForwardToGatewayAsync (forcePush bypasses this gate)
        ///     - MessageBroker.ForwardMessagePushAsync
        ///   ClaudeRemote (consults this flag via GET /api/remote-mode):
        ///     - InboxMonitorService.CheckInbox (GetRemoteModeAsync helper)
        /// </summary>
        public bool IsRemoteMode
        {
            get
            {
                var v = SettingsService.Default.Get(SettingRemoteMode);
                return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Fires only when the persisted remoteMode value actually changes (post-idempotent-check).
        /// UI (terminal status bar pill, phone toggle) subscribes to stay in sync with server-side flips
        /// from the desktop-presence hook, X-Source auto-infer, and manual /api/remote-mode toggles.
        /// </summary>
        public event EventHandler<bool> RemoteModeChanged;

        public void SetRemoteMode(bool enabled)
        {
            // fa1101db R2a — "remote off" IS the desktop-presence signal (user is at the desk,
            // per the X-Source / desktop-hook contract). Stamp desktop activity on every off
            // signal — INCLUDING the idempotent no-op below — so the idle watcher's clock stays
            // fresh while the user keeps working at the desk with remote already off.
            if (!enabled) RecordDesktopActivity();

            // Idempotent — skip the write if the value isn't changing. Avoids rewriting
            // settings.txt on every UserPromptSubmit hook fire + every phone X-Source ping.
            if (IsRemoteMode == enabled) return;
            SettingsService.Default.Set(SettingRemoteMode, enabled ? "1" : "0");
            RaiseSafe(RemoteModeChanged, enabled);
        }

        /// <summary>
        /// fa1101db R4 — fires after a permission-relay request is confirmed stored by the Cloudflare
        /// Worker. The gateway host subscribes PushNotificationService to wake the phone with a VAPID
        /// web-push (the broker is a process-wide shared singleton, so an event raised from the :5050
        /// PermissionRelayService instance still reaches the gateway-host subscriber that owns the
        /// push subscriptions — no MCPServer→API.Gateway layer dependency).
        /// </summary>
        public event EventHandler<PermissionRelayPushEventArgs> PermissionRelayPushRequested;

        /// <summary>
        /// fa1101db R4 — raise <see cref="PermissionRelayPushRequested"/>. Called by
        /// PermissionRelayService right after PostCreateAsync confirms the Worker stored the request.
        /// Fire-and-forget: never throws into the caller's relay path (a push failure must not block
        /// the round-trip). Routed through <see cref="RaiseSafe{T}"/> (P5 / 1df2a534) so subscriber
        /// exceptions are isolated PER subscriber — the R4 idiom snapshotted the delegate but a single
        /// throwing handler still aborted the rest; RaiseSafe finishes that.
        /// </summary>
        public void NotifyPermissionRelayPush(string requestType, string agentName, string title, string body)
        {
            RaiseSafe(PermissionRelayPushRequested, new PermissionRelayPushEventArgs(requestType, agentName, title, body));
        }

        // fa1101db R2 — idle auto-on for remote mode. The relay (PermissionRelayService.Bridge*/
        // Notify) and the push paths are gated on IsRemoteMode, so when the user walks away the
        // phone must be able to receive prompts. We approximate "away" as "no desktop activity for
        // N minutes" (John's model: desktop typing → off, phone message → on, 30-min idle → on).
        private DateTime _lastDesktopActivityUtc = DateTime.UtcNow; // assume present at startup
        private const string SettingIdleRemoteOnMinutes = "idleRemoteOnMinutes";
        private const int DefaultIdleRemoteOnMinutes = 30;

        /// <summary>UTC of the last observed desktop-presence signal (remote-off / X-Source desktop).</summary>
        public DateTime LastDesktopActivityUtc => _lastDesktopActivityUtc;

        /// <summary>
        /// Record a desktop-presence signal (user is at the desk). Resets the idle clock. Called
        /// from SetRemoteMode(false) and directly from the X-Source desktop branch (which can
        /// short-circuit before SetRemoteMode when remote is already off).
        /// </summary>
        public void RecordDesktopActivity() => _lastDesktopActivityUtc = DateTime.UtcNow;

        /// <summary>
        /// fa1101db R2b — if the desk has been quiet for the configured threshold (settings key
        /// "idleRemoteOnMinutes", default 30) AND remote mode is currently OFF, turn it ON so
        /// notifications/permission prompts relay to the phone. Auto-ON only — never auto-off
        /// (a desktop signal flips it back instantly). Safe to call from a background timer thread;
        /// SetRemoteMode is already invoked off the UI thread by the X-Source infer path.
        /// </summary>
        public void CheckIdleRemoteAutoOn()
        {
            if (IsRemoteMode) return; // already on — nothing to do

            int thresholdMin = DefaultIdleRemoteOnMinutes;
            var raw = SettingsService.Default.Get(SettingIdleRemoteOnMinutes);
            if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out var parsed) && parsed > 0)
                thresholdMin = parsed;

            var idle = DateTime.UtcNow - _lastDesktopActivityUtc;
            if (idle.TotalMinutes < thresholdMin) return;

            DebugLogService?.Info("RemoteMode",
                $"idle {idle.TotalMinutes:F0}m ≥ {thresholdMin}m with no desktop activity → auto-enabling remote mode");
            SetRemoteMode(true);
        }

        /// <summary>
        /// Get terminal by ID, DocId, or name.
        /// </summary>
        public TerminalInfo GetTerminal(string idOrNameOrDocId)
        {
            // Ticket 2b31dc94: no id names no terminal. A null used to throw from TryGetValue, which every
            // caller (the browser-tab routes among them) passed on as a bare 500.
            if (string.IsNullOrEmpty(idOrNameOrDocId))
                return null;

            // First try direct lookup by terminalId (dictionary key)
            if (_terminals.TryGetValue(idOrNameOrDocId, out var terminal) && terminal.IsConnected)
                return terminal;

            // Then try lookup by DocId or Name (only connected terminals)
            return _terminals.Values.FirstOrDefault(t =>
                t.IsConnected && (
                    (!string.IsNullOrEmpty(t.DocId) && t.DocId.Equals(idOrNameOrDocId, StringComparison.OrdinalIgnoreCase)) ||
                    t.Name.Equals(idOrNameOrDocId, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// Send a message to a specific terminal.
        /// Messages are persisted to SQLite first for reliable delivery.
        /// </summary>
        public async Task<SendResult> SendMessage(string fromTerminalId, string toTerminalIdOrName, string content, string priority = null)
        {
            // GH#7 follow-up (ticket f6800613): an empty body used to sail straight through.
            // It was persisted with content='' and reported Success=true AND Delivered=true,
            // while every render path then mangled it — the channel server's
            // `msg.message || msg.content || body` chain treats "" as falsy and dumps the RAW
            // envelope JSON at the recipient, and the inbox hook silently drops it with no
            // trace. A NULL body was worse: it NRE'd on the log line below, surfacing to the
            // caller as an opaque HTTP 500.
            //
            // Reject both here rather than in the controller: this is the single choke point
            // every sender funnels through (REST, MCP tool, reply path), and Success=false
            // already renders as the honest "❌ NOT sent — <error>. Nothing was queued; nothing
            // will retry." text in mcp/index.js (:2933) that ticket 405273fd shipped. Returning
            // 400 from the controller instead would also cut across /api/messaging/send's
            // 200-on-rejection behavior, which is deliberately deferred scope (ticket a1c75a33).
            if (string.IsNullOrWhiteSpace(content))
            {
                return new SendResult
                {
                    Success = false,
                    Error = "Message body is empty — nothing to send"
                };
            }

            LogTrace($"SendMessage ENTRY: from={fromTerminalId}, to={toTerminalIdOrName}, priority={priority ?? "normal"}, content={Preview(content, 50)}...");

            var fromTerminal = GetTerminal(fromTerminalId);
            if (fromTerminal == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Sender terminal not found: {fromTerminalId}"
                };
            }

            // GH #108: "Name@Machine" where Machine is a paired machine goes over the wire to that
            // machine's gateway. Only a name with '@' that matches NO local terminal is considered, so
            // every local name keeps its existing path. A suffix that is not a paired machine returns
            // null here and falls through to the ordinary "Recipient terminal not found".
            if (toTerminalIdOrName != null && toTerminalIdOrName.Contains('@', StringComparison.Ordinal) &&
                GetTerminal(toTerminalIdOrName) == null)
            {
                var peerResult = await TrySendToPeerAsync(fromTerminal.Name, toTerminalIdOrName, content, priority);
                if (peerResult != null)
                    return peerResult;
            }

            var toTerminal = GetTerminal(toTerminalIdOrName);
            if (toTerminal == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Recipient terminal not found: {toTerminalIdOrName}"
                };
            }

            return await DeliverToLocalTerminalAsync(fromTerminal, fromTerminal.Name, toTerminal, content, priority);
        }

        /// <summary>
        /// Delivers a message that arrived, signed and verified, from a paired machine (GH #108).
        /// <paramref name="fromDisplay"/> is <c>terminal@Machine</c> and is what the recipient sees as
        /// the sender. Uses the same queue, injection and history path as <see cref="SendMessage"/>, but
        /// there is no local sender: no sender lookup, no sender activity update, no phone push, and
        /// nothing touches tasks or starts agents. The recipient must be a terminal this machine
        /// lists, addressed by name.
        /// </summary>
        public async Task<SendResult> DeliverFromPeer(string fromDisplay, string to, string message, string priority)
        {
            if (string.IsNullOrWhiteSpace(message))
                return new SendResult { Success = false, Error = "Message body is empty — nothing to send" };
            if (string.IsNullOrWhiteSpace(fromDisplay) || !fromDisplay.Contains('@', StringComparison.Ordinal))
                return new SendResult { Success = false, Error = "A message from a paired machine needs a Name@Machine sender" };
            if (string.IsNullOrWhiteSpace(to) || to.Contains('@', StringComparison.Ordinal))
                return new SendResult { Success = false, Error = $"Recipient terminal not found: {to}" };

            var toTerminal = GetTerminals().FirstOrDefault(t => string.Equals(t.Name, to, StringComparison.OrdinalIgnoreCase));
            if (toTerminal == null)
                return new SendResult { Success = false, Error = $"Recipient terminal not found: {to}" };

            return await DeliverToLocalTerminalAsync(null, fromDisplay, toTerminal, message, priority);
        }

        /// <summary>
        /// Sends to <c>terminal@Machine</c> through <see cref="PeerMessenger"/> when Machine is a paired
        /// machine. Returns null when the suffix is not a paired machine, so the caller carries on with
        /// the local lookup.
        /// </summary>
        private async Task<SendResult> TrySendToPeerAsync(string fromName, string to, string content, string priority)
        {
            int at = to.LastIndexOf('@');
            string terminal = to.Substring(0, at);
            string machine = to.Substring(at + 1);
            if (!PeerPairingService.IsValidName(machine))
                return null;

            var pairing = PeerPairing;
            if (pairing == null)
                return null;

            // Paired machine first: a suffix that names no paired machine is the ordinary local
            // "Recipient terminal not found", whether cross-machine messaging is on or off.
            var peer = pairing.FindPeer(machine);
            if (peer == null)
                return null;

            if (!pairing.IsEnabled)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Cross-machine messaging is off, so {to} cannot be reached. Turn it on in Settings > Multi-Connect > Paired machines."
                };
            }

            if (string.IsNullOrWhiteSpace(terminal))
                return new SendResult { Success = false, Error = $"No terminal name before '@' in {to}" };
            if (!PeerInboundProcessor.IsValidTerminalName(fromName))
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"This terminal's name '{fromName}' cannot be sent to another machine: use letters, digits, spaces, '_', '.' or '-' (up to 64)"
                };
            }

            var client = PeerMessenger;
            if (client == null)
                return new SendResult { Success = false, Error = "Cross-machine messaging is not available" };

            var outcome = await client.SendMessageAsync(peer, pairing.GetSecret(peer.Name), new PeerOutgoingMessage
            {
                FromMachine = pairing.MachineName,
                FromTerminal = fromName,
                To = terminal,
                Message = content,
                Priority = priority ?? MultiTerminal.Services.MessageQueueDatabase.MessagePriority.Normal,
            });

            LogInfo($"PEER MESSAGE → from [{fromName}] to [{terminal}@{peer.Name}]: accepted={outcome.Accepted}, delivered={outcome.Delivered}, status={outcome.StatusCode}");

            if (!outcome.Accepted)
                return new SendResult { Success = false, Error = outcome.Error ?? $"Paired machine {peer.Name} did not accept the message" };

            return new SendResult
            {
                Success = true,
                Delivered = outcome.Delivered,
                MessageId = string.IsNullOrEmpty(outcome.MessageId) ? null : $"{peer.Name}:{outcome.MessageId}",
            };
        }

        /// <summary>How long a remote terminal listing is reused before paired machines are asked again.</summary>
        internal static readonly TimeSpan RemoteListingCacheFor = TimeSpan.FromSeconds(5);

        private readonly object _remoteListingSync = new object();
        private Task<PeerTerminalListing> _remoteListingTask;
        private DateTimeOffset _remoteListingDoneAt;

        /// <summary>Test seam (InternalsVisibleTo): the clock the remote listing cache reads.</summary>
        internal Func<DateTimeOffset> RemoteListingClock { get; set; } = () => DateTimeOffset.UtcNow;

        /// <summary>
        /// The terminals every paired machine lists, fetched in parallel, each limited to
        /// <paramref name="timeout"/>. Empty when cross-machine messaging is off.
        /// </summary>
        /// <remarks>
        /// Each fetch sends one signed request per paired machine, so a listing is reused for
        /// <see cref="RemoteListingCacheFor"/> after it completes, and callers that arrive while a
        /// fetch is in flight share it. The cache ignores <paramref name="timeout"/>: the one caller
        /// (list_terminals with includeRemote) always passes the same value.
        /// </remarks>
        public Task<PeerTerminalListing> GetRemoteTerminalsAsync(TimeSpan timeout)
        {
            var pairing = PeerPairing;
            var client = PeerMessenger;
            if (pairing == null || client == null || !pairing.IsEnabled)
                return Task.FromResult(new PeerTerminalListing());

            lock (_remoteListingSync)
            {
                var cached = _remoteListingTask;
                if (cached != null &&
                    (!cached.IsCompleted ||
                     (cached.IsCompletedSuccessfully && RemoteListingClock() - _remoteListingDoneAt < RemoteListingCacheFor)))
                {
                    return cached;
                }

                _remoteListingTask = FetchRemoteTerminalsAsync(pairing, client, timeout);
                return _remoteListingTask;
            }
        }

        private async Task<PeerTerminalListing> FetchRemoteTerminalsAsync(PeerPairingService pairing, IPeerClient client, TimeSpan timeout)
        {
            var listing = await FetchRemoteTerminalsUncachedAsync(pairing, client, timeout).ConfigureAwait(false);
            lock (_remoteListingSync)
                _remoteListingDoneAt = RemoteListingClock();
            return listing;
        }

        private async Task<PeerTerminalListing> FetchRemoteTerminalsUncachedAsync(PeerPairingService pairing, IPeerClient client, TimeSpan timeout)
        {
            string me = pairing.MachineName;
            var peers = pairing.GetPeers();
            var outcomes = await Task.WhenAll(peers.Select(async p =>
            {
                try
                {
                    return (Peer: p, Outcome: await client.GetTerminalsAsync(p, pairing.GetSecret(p.Name), me, timeout));
                }
                catch (Exception ex)
                {
                    DebugLogService?.Warning("MessageBroker", $"Listing terminals on paired machine {p.Name} failed: {ex.GetType().Name}");
                    return (Peer: p, Outcome: new PeerTerminalsOutcome { Error = $"Paired machine {p.Name} unreachable" });
                }
            }));

            var listing = new PeerTerminalListing();
            foreach (var (peer, outcome) in outcomes)
            {
                if (outcome == null || !outcome.Ok)
                {
                    listing.Unreachable.Add(peer.Name);
                    continue;
                }
                foreach (var name in outcome.Names)
                    listing.Remote.Add(new RemoteTerminalRow { Name = $"{name}@{peer.Name}", Terminal = name, Machine = peer.Name });
            }
            return listing;
        }

        /// <summary>
        /// The delivery half of <see cref="SendMessage"/>: persist, queue, history, events, then the
        /// Tier-2 push with Tier-3 retry on failure. <paramref name="fromTerminal"/> is null for a
        /// message from a paired machine, which skips the local-sender activity update and the phone
        /// push; everything else is the same path.
        /// </summary>
        private async Task<SendResult> DeliverToLocalTerminalAsync(TerminalInfo fromTerminal, string fromName, TerminalInfo toTerminal, string content, string priority)
        {
            // Normalize priority
            var effectivePriority = priority ?? MultiTerminal.Services.MessageQueueDatabase.MessagePriority.Normal;

            // Persist to SQLite first for reliable delivery
            long queuedMessageId = 0;
            try
            {
                queuedMessageId = _messageQueueDb.EnqueueMessage(fromName, toTerminal.Name, content, "message", null, null, null, null, effectivePriority);
                DebugLogService?.Trace("MessageBroker", $"Persisted message {queuedMessageId} to SQLite queue (from={fromName}, to={toTerminal.Name})");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to persist message: {ex.Message}");
                // Continue with in-memory delivery even if persistence fails
            }

            var message = new Message
            {
                Id = queuedMessageId > 0 ? queuedMessageId.ToString() : Guid.NewGuid().ToString("N"),
                From = fromName,
                To = toTerminal.Name,
                Content = content,
                Priority = effectivePriority
            };

            // Log message ID for debugging (searchable format)
            LogInfo($"MESSAGE SENT → [MSG-ID: {message.Id}] from [{fromName}] to [{toTerminal.Name}] | Content: {Preview(content, 80)}...");

            // Add to recipient's queue (ensure queue exists — may be missing after reconnect)
            var queue = _messageQueues.GetOrAdd(toTerminal.Id, _ => new BlockingCollection<Message>());
            queue.Add(message);

            // Add to history with pruning to prevent unbounded growth
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            // Update sender's last active time and activity status (a paired machine's sender is not ours)
            if (fromTerminal != null)
            {
                fromTerminal.LastActiveAt = DateTime.UtcNow;
                ActivityService?.UpdateActivity(fromTerminal.Name, "working", $"Chatting with {toTerminal.Name}");
            }

            // Notify listeners
            RaiseSafe(MessageSent, message);

            // Push notification to owner's phone for all incoming messages. Not for a message from a
            // paired machine (GH #108): that is agent-to-agent traffic and never goes to ClaudeRemote.
            if (fromTerminal != null)
                _ = (MessagePushForwarder ?? ForwardMessagePushAsync)(fromName, content);

            // Mark as delivering to prevent retry race condition
            if (queuedMessageId > 0)
            {
                try
                {
                    _messageQueueDb.MarkDelivering(queuedMessageId);
                    DebugLogService?.Trace("MessageBroker", $"Message {queuedMessageId} marked as delivering (in-flight)");
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to mark as delivering: {ex.Message}");
                }
            }

            bool deliverySuccess = false;

            // **TIER 2: Try callback delivery (existing code)**
            try
            {
                if (OnMessageDelivery != null)
                {
                    LogInfo($"TIER 2: Attempting callback delivery for message {message.Id}");
                    DebugLogService?.Trace("MessageBroker", $"Calling OnMessageDelivery for message {message.Id} from {fromName} to {toTerminal.Id}");
                    deliverySuccess = await OnMessageDelivery(message.Id, toTerminal.Id, fromName, content);
                    DebugLogService?.Trace("MessageBroker", $"OnMessageDelivery returned {deliverySuccess} for message {message.Id}");
                    LogInfo($"TIER 2: Callback returned {deliverySuccess}");
                }
            }
            catch (Exception ex)
            {
                LogError($"TIER 2: Push delivery failed: {ex.Message}");
            }

            if (deliverySuccess)
            {
                // Mark as delivered
                if (queuedMessageId > 0)
                {
                    try
                    {
                        _messageQueueDb.MarkDelivered(queuedMessageId);
                        LogInfo($"TIER 2: SUCCESS - Message {message.Id} delivered via callback and marked delivered");
                    }
                    catch (Exception ex)
                    {
                        LogError($"Failed to mark message as delivered: {ex.Message}");
                    }
                }

                return new SendResult
                {
                    Success = true,
                    MessageId = message.Id,
                    Delivered = true
                };
            }
            else
            {
                LogInfo($"TIER 2: FAILED - Message {message.Id} will retry via Tier 3 (polling)");

                // **TIER 3: Polling timer will retry automatically (existing code, no changes needed)**

                // Mark as failed for retry
                if (queuedMessageId > 0)
                {
                    try
                    {
                        _messageQueueDb.MarkFailed(queuedMessageId, "Initial delivery failed");
                        DebugLogService?.Error("MessageBroker", $"Message {queuedMessageId} marked as failed - will retry");
                    }
                    catch (Exception ex)
                    {
                        DebugLogService?.Error("MessageBroker", $"Failed to update message status: {ex.Message}");
                    }
                }
            }

            // Accepted-and-queued, NOT confirmed delivered: persisted + in-memory queued +
            // Tier-3 retrying (and possibly inbox-file buffered by the MainForm callback).
            // Delivered=false lets the sender-side tool say "queued" instead of lying "sent".
            return new SendResult
            {
                Success = true,
                MessageId = message.Id,
                Delivered = false
            };
        }

        /// <summary>
        /// Send a threaded reply message to another terminal.
        /// </summary>
        /// <param name="fromTerminalId">Sender terminal ID.</param>
        /// <param name="toTerminalIdOrName">Recipient terminal ID or name.</param>
        /// <param name="content">Message content.</param>
        /// <param name="replyToMessageId">ID of the message being replied to.</param>
        /// <returns>SendResult with success status and message ID.</returns>
        public async Task<SendResult> SendReply(string fromTerminalId, string toTerminalIdOrName, string content, string replyToMessageId)
        {
            var fromTerminal = GetTerminal(fromTerminalId);
            if (fromTerminal == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Sender terminal not found: {fromTerminalId}"
                };
            }

            var toTerminal = GetTerminal(toTerminalIdOrName);
            if (toTerminal == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Recipient terminal not found: {toTerminalIdOrName}"
                };
            }

            // Find the parent message to determine thread ID
            string threadId = null;
            Message parentMessage = null;

            lock (_historyLock)
            {
                parentMessage = _messageHistory.FirstOrDefault(m => m.Id == replyToMessageId);
            }

            if (parentMessage != null)
            {
                // If parent has a thread ID, use it; otherwise parent is the thread root
                threadId = !string.IsNullOrEmpty(parentMessage.ThreadId)
                    ? parentMessage.ThreadId
                    : parentMessage.Id;
            }
            else
            {
                // Parent not found in history, this will be a new thread
                threadId = replyToMessageId; // Use parent ID as thread ID
            }

            // Persist to SQLite first for reliable delivery
            long queuedMessageId = 0;
            try
            {
                queuedMessageId = _messageQueueDb.EnqueueMessage(
                    fromTerminal.Name,
                    toTerminal.Name,
                    content,
                    "message",      // notificationType
                    null,           // taskId
                    null,           // taskTitle
                    replyToMessageId,
                    threadId);
                DebugLogService?.Trace("MessageBroker", $"Persisted threaded reply {queuedMessageId} to SQLite queue (replyTo: {replyToMessageId}, thread: {threadId})");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to persist threaded message: {ex.Message}");
                // Continue with in-memory delivery even if persistence fails
            }

            var message = new Message
            {
                Id = queuedMessageId > 0 ? queuedMessageId.ToString() : Guid.NewGuid().ToString("N"),
                From = fromTerminal.Name,
                To = toTerminal.Name,
                Content = content,
                ReplyToId = replyToMessageId,
                ThreadId = threadId
            };

            // Add to recipient's queue (ensure queue exists — may be missing after reconnect)
            var queue = _messageQueues.GetOrAdd(toTerminal.Id, _ => new BlockingCollection<Message>());
            queue.Add(message);

            // Add to history with pruning to prevent unbounded growth
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            // Update sender's last active time
            fromTerminal.LastActiveAt = DateTime.UtcNow;

            // Notify listeners
            RaiseSafe(MessageSent, message);

            // Mark as delivering to prevent retry race condition
            if (queuedMessageId > 0)
            {
                try
                {
                    _messageQueueDb.MarkDelivering(queuedMessageId);
                    DebugLogService?.Trace("MessageBroker", $"Reply message {queuedMessageId} marked as delivering (in-flight)");
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to mark reply as delivering: {ex.Message}");
                }
            }

            // Notify for push delivery to terminal UI
            var deliverySuccess = false;
            try
            {
                if (OnMessageDelivery != null)
                {
                    LogInfo($"Calling OnMessageDelivery for reply message {message.Id} from {fromTerminal.Name} to {toTerminal.Id}");
                    deliverySuccess = await OnMessageDelivery(message.Id, toTerminal.Id, fromTerminal.Name, content);
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Push delivery failed: {ex.Message}");
                deliverySuccess = false;
            }

            // Update SQLite status based on delivery result
            if (queuedMessageId > 0)
            {
                try
                {
                    if (deliverySuccess)
                    {
                        _messageQueueDb.MarkDelivered(queuedMessageId);
                        DebugLogService?.Trace("MessageBroker", $"Reply message {queuedMessageId} marked as delivered");
                    }
                    else
                    {
                        _messageQueueDb.MarkFailed(queuedMessageId, "Initial delivery failed");
                        DebugLogService?.Error("MessageBroker", $"Reply message {queuedMessageId} marked as failed - will retry");
                    }
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to update message status: {ex.Message}");
                }
            }

            return new SendResult
            {
                Success = true,
                MessageId = message.Id,
                Delivered = deliverySuccess
            };
        }

        /// <summary>
        /// Process pending messages from SQLite queue.
        /// Called by polling timer for retry delivery.
        /// </summary>
        /// <returns>Number of messages successfully delivered.</returns>
        public async Task<int> ProcessPendingMessages()
        {
            int deliveredCount = 0;

            try
            {
                DebugLogService?.Trace("MessageBroker", $"ProcessPendingMessages ENTRY");

                // Reset any stale "delivering" messages that may be stuck
                int resetCount = _messageQueueDb.ResetStaleDeliveringMessages(30);
                if (resetCount > 0)
                {
                    DebugLogService?.Warning("MessageBroker", $"Reset {resetCount} stale 'delivering' messages back to pending");
                }

                var pendingMessages = _messageQueueDb.GetPendingMessages();
                DebugLogService?.Trace("MessageBroker", $"Found {pendingMessages.Count} pending messages to process");

                foreach (var queuedMsg in pendingMessages)
                {
                    var toTerminal = GetTerminal(queuedMsg.ToTerminal);
                    if (toTerminal == null || !toTerminal.IsConnected)
                    {
                        // Terminal not available, leave pending
                        continue;
                    }

                    try
                    {
                        // Mark as delivering to prevent concurrent retry attempts
                        _messageQueueDb.MarkDelivering(queuedMsg.Id);
                        DebugLogService?.Trace("MessageBroker", $"RETRY: Message {queuedMsg.Id} marked as delivering");

                        // Attempt delivery and await completion
                        bool deliverySuccess = false;
                        if (OnMessageDelivery != null)
                        {
                            DebugLogService?.Trace("MessageBroker", $"RETRY: Calling OnMessageDelivery for queued message {queuedMsg.Id} from {queuedMsg.FromTerminal} to {toTerminal.Id}");
                            deliverySuccess = await OnMessageDelivery(queuedMsg.Id.ToString(), toTerminal.Id, queuedMsg.FromTerminal, queuedMsg.Content);
                            DebugLogService?.Trace("MessageBroker", $"RETRY: OnMessageDelivery returned {deliverySuccess} for message {queuedMsg.Id}");
                        }

                        if (deliverySuccess)
                        {
                            // Mark as delivered
                            _messageQueueDb.MarkDelivered(queuedMsg.Id);
                            deliveredCount++;
                            DebugLogService?.Trace("MessageBroker", $"Retry delivered message {queuedMsg.Id} to {queuedMsg.ToTerminal}");
                        }
                        else
                        {
                            // Delivery failed, mark as failed
                            _messageQueueDb.MarkFailed(queuedMsg.Id, "Delivery callback returned false");
                            DebugLogService?.Error("MessageBroker", $"Retry failed for message {queuedMsg.Id}: delivery returned false");
                        }
                    }
                    catch (Exception ex)
                    {
                        // Mark as failed (increments retry count)
                        _messageQueueDb.MarkFailed(queuedMsg.Id, ex.Message);
                        DebugLogService?.Error("MessageBroker", $"Retry failed for message {queuedMsg.Id}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"ProcessPendingMessages error: {ex.Message}");
            }

            DebugLogService?.Trace("MessageBroker", $"ProcessPendingMessages EXIT: {deliveredCount} messages delivered");
            return deliveredCount;
        }

        /// <summary>
        /// Get count of pending messages per terminal.
        /// </summary>
        public Dictionary<string, int> GetPendingMessageCounts()
        {
            try
            {
                return _messageQueueDb.GetPendingCounts();
            }
            catch
            {
                return new Dictionary<string, int>();
            }
        }

        /// <summary>
        /// Clean up old delivered messages from SQLite.
        /// </summary>
        /// <param name="olderThanHours">Delete messages older than this many hours.</param>
        /// <returns>Number of messages deleted.</returns>
        public int CleanupOldMessages(int olderThanHours = 24)
        {
            try
            {
                return _messageQueueDb.CleanupOldMessages(olderThanHours);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Cleanup failed: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Acknowledge message delivery status from recipient.
        /// </summary>
        /// <param name="messageId">The message ID to acknowledge.</param>
        /// <param name="success">True if message was successfully delivered, false if failed.</param>
        /// <param name="error">Optional error description if delivery failed.</param>
        public void AcknowledgeMessage(long messageId, bool success, string error = null)
        {
            try
            {
                if (success)
                {
                    _messageQueueDb.MarkDelivered(messageId);
                    LogInfo($"Message {messageId} acknowledged as delivered by recipient");
                }
                else
                {
                    _messageQueueDb.MarkFailed(messageId, error ?? "Recipient reported delivery failure");
                    LogInfo($"Message {messageId} acknowledged as failed by recipient: {error}");
                }
            }
            catch (Exception ex)
            {
                LogError($"Acknowledge failed for message {messageId}: {ex.Message}");
            }
        }

        /// <summary>
        /// Broadcast a message to all terminals except the sender.
        /// </summary>
        public async Task<BroadcastResult> Broadcast(string fromTerminalId, string content)
        {
            var fromTerminal = GetTerminal(fromTerminalId);
            if (fromTerminal == null)
            {
                return new BroadcastResult
                {
                    Success = false,
                    Error = $"Sender terminal not found: {fromTerminalId}"
                };
            }

            var recipients = _terminals.Values
                .Where(t => t.Id != fromTerminalId && t.IsConnected)
                .ToList();

            foreach (var recipient in recipients)
            {
                var message = new Message
                {
                    From = fromTerminal.Name,
                    To = recipient.Name,
                    Content = content,
                    IsBroadcast = true
                };

                if (_messageQueues.TryGetValue(recipient.Id, out var queue))
                {
                    queue.Add(message);
                }

                // Add to history with pruning to prevent unbounded growth
                lock (_historyLock)
                {
                    _messageHistory.Add(message);
                    while (_messageHistory.Count > MaxHistorySize)
                        _messageHistory.RemoveAt(0);
                }

                RaiseSafe(MessageSent, message);

                // Notify for push delivery to terminal UI
                if (OnMessageDelivery != null)
                {
                    LogInfo($"BROADCAST: Calling OnMessageDelivery for message {message.Id} from {fromTerminal.Name} to {recipient.Id}");
                    await OnMessageDelivery(message.Id, recipient.Id, fromTerminal.Name, content);
                }
            }

            fromTerminal.LastActiveAt = DateTime.UtcNow;
            ActivityService?.UpdateActivity(fromTerminal.Name, "working", "Broadcasting to team");

            return new BroadcastResult
            {
                Success = true,
                RecipientCount = recipients.Count
            };
        }

        /// <summary>
        /// Broadcast a system message to all connected terminals.
        /// Used for system-level notifications like chat pause/resume.
        /// </summary>
        public async Task<BroadcastResult> BroadcastSystemMessage(string content)
        {
            var recipients = _terminals.Values
                .Where(t => t.IsConnected)
                .ToList();

            foreach (var recipient in recipients)
            {
                var message = new Message
                {
                    From = "SYSTEM",
                    To = recipient.Name,
                    Content = content,
                    IsBroadcast = true
                };

                if (_messageQueues.TryGetValue(recipient.Id, out var queue))
                {
                    queue.Add(message);
                }

                // Add to history with pruning
                lock (_historyLock)
                {
                    _messageHistory.Add(message);
                    while (_messageHistory.Count > MaxHistorySize)
                        _messageHistory.RemoveAt(0);
                }

                RaiseSafe(MessageSent, message);

                // Notify for push delivery to terminal UI
                if (OnMessageDelivery != null)
                {
                    DebugLogService?.Trace("MessageBroker", $"SYSTEM_BROADCAST: Calling OnMessageDelivery for message {message.Id} from SYSTEM to {recipient.Id}");
                    await OnMessageDelivery(message.Id, recipient.Id, "SYSTEM", content);
                }
            }

            return new BroadcastResult
            {
                Success = true,
                RecipientCount = recipients.Count
            };
        }

        #region Two-Tier Notification System

        /// <summary>
        /// Tier 1 notification: Lightweight, non-interruptive FYI.
        /// Sent when a terminal is added as a helper to a task.
        /// </summary>
        /// <param name="helperName">Name of the helper terminal being notified.</param>
        /// <param name="taskId">ID of the task.</param>
        /// <param name="taskTitle">Title of the task.</param>
        /// <param name="assignee">Name of the primary task assignee.</param>
        /// <returns>SendResult indicating success or failure.</returns>
        public async Task<SendResult> NotifyHelperAdded(string helperName, string taskId, string taskTitle, string assignee)
        {
            var helper = GetTerminal(helperName);
            if (helper == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Helper terminal not found: {helperName}"
                };
            }

            var content = $"Added as helper: {taskTitle} (Assignee: {assignee})";

            // Persist to SQLite with notification type
            long queuedMessageId = 0;
            try
            {
                queuedMessageId = _messageQueueDb.EnqueueMessage(
                    "SYSTEM", helper.Name, content, "helper_added", taskId, taskTitle);
                DebugLogService?.Trace("MessageBroker", $"Persisted helper_added notification {queuedMessageId}");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to persist helper_added notification: {ex.Message}");
            }

            var message = new Message
            {
                Id = queuedMessageId > 0 ? queuedMessageId.ToString() : Guid.NewGuid().ToString("N"),
                From = "SYSTEM",
                To = helper.Name,
                Content = content,
                NotificationType = NotificationType.HelperAdded,
                TaskId = taskId,
                TaskTitle = taskTitle
            };

            // Add to recipient's queue (ensure queue exists — may be missing after reconnect)
            var queue = _messageQueues.GetOrAdd(helper.Id, _ => new BlockingCollection<Message>());
            queue.Add(message);

            // Add to history
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            RaiseSafe(MessageSent, message);

            // Mark as delivering to prevent retry race condition
            if (queuedMessageId > 0)
            {
                try
                {
                    _messageQueueDb.MarkDelivering(queuedMessageId);
                    DebugLogService?.Trace("MessageBroker", $"Helper notification {queuedMessageId} marked as delivering");
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to mark helper notification as delivering: {ex.Message}");
                }
            }

            // Attempt push delivery
            var deliverySuccess = false;
            try
            {
                if (OnMessageDelivery != null)
                {
                    DebugLogService?.Trace("MessageBroker", $"HELPER_ADDED: Calling OnMessageDelivery for message {message.Id} from SYSTEM to {helper.Id}");
                    deliverySuccess = await OnMessageDelivery(message.Id, helper.Id, "SYSTEM", content);
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Push delivery failed for helper_added: {ex.Message}");
                deliverySuccess = false;
            }

            // Update SQLite status
            if (queuedMessageId > 0)
            {
                try
                {
                    if (deliverySuccess)
                    {
                        _messageQueueDb.MarkDelivered(queuedMessageId);
                    }
                    else
                    {
                        _messageQueueDb.MarkFailed(queuedMessageId, "Initial delivery failed");
                    }
                }
                catch { /* ignore */ }
            }

            // Record activity
            RecordActivity(new ActivityEvent
            {
                Terminal = assignee,
                Type = "helper",
                Action = "added",
                Content = $"Added {helperName} as helper on: {taskTitle}",
                RelatedId = taskId
            });

            return new SendResult
            {
                Success = true,
                MessageId = message.Id,
                Delivered = deliverySuccess
            };
        }

        /// <summary>
        /// Tier 2 notification: Prominent, action-required.
        /// Sent when help is actively requested from a terminal.
        /// </summary>
        /// <param name="helperName">Name of the helper terminal being requested.</param>
        /// <param name="taskId">ID of the task.</param>
        /// <param name="taskTitle">Title of the task.</param>
        /// <param name="requester">Name of the terminal requesting help.</param>
        /// <param name="details">Details about what help is needed.</param>
        /// <returns>SendResult indicating success or failure.</returns>
        public async Task<SendResult> NotifyHelpRequested(string helperName, string taskId, string taskTitle, string requester, string details = null)
        {
            var helper = GetTerminal(helperName);
            if (helper == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Helper terminal not found: {helperName}"
                };
            }

            var content = string.IsNullOrEmpty(details)
                ? $"HELP NEEDED from {requester} on task: {taskTitle}"
                : $"HELP NEEDED from {requester}: {details} [Task: {taskTitle}]";

            // Persist to SQLite with notification type
            long queuedMessageId = 0;
            try
            {
                queuedMessageId = _messageQueueDb.EnqueueMessage(
                    requester, helper.Name, content, "help_requested", taskId, taskTitle);
                DebugLogService?.Trace("MessageBroker", $"Persisted help_requested notification {queuedMessageId}");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to persist help_requested notification: {ex.Message}");
            }

            var message = new Message
            {
                Id = queuedMessageId > 0 ? queuedMessageId.ToString() : Guid.NewGuid().ToString("N"),
                From = requester,
                To = helper.Name,
                Content = content,
                NotificationType = NotificationType.HelpRequested,
                TaskId = taskId,
                TaskTitle = taskTitle
            };

            // Add to recipient's queue (ensure queue exists — may be missing after reconnect)
            var queue = _messageQueues.GetOrAdd(helper.Id, _ => new BlockingCollection<Message>());
            queue.Add(message);

            // Add to history
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            RaiseSafe(MessageSent, message);

            // Mark as delivering to prevent retry race condition
            if (queuedMessageId > 0)
            {
                try
                {
                    _messageQueueDb.MarkDelivering(queuedMessageId);
                    DebugLogService?.Trace("MessageBroker", $"Help request {queuedMessageId} marked as delivering");
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to mark help request as delivering: {ex.Message}");
                }
            }

            // Attempt push delivery
            var deliverySuccess = false;
            try
            {
                if (OnMessageDelivery != null)
                {
                    DebugLogService?.Trace("MessageBroker", $"HELP_REQUESTED: Calling OnMessageDelivery for message {message.Id} from {requester} to {helper.Id}");
                    deliverySuccess = await OnMessageDelivery(message.Id, helper.Id, requester, content);
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Push delivery failed for help_requested: {ex.Message}");
                deliverySuccess = false;
            }

            // Update SQLite status
            if (queuedMessageId > 0)
            {
                try
                {
                    if (deliverySuccess)
                    {
                        _messageQueueDb.MarkDelivered(queuedMessageId);
                    }
                    else
                    {
                        _messageQueueDb.MarkFailed(queuedMessageId, "Initial delivery failed");
                    }
                }
                catch { /* ignore */ }
            }

            // Record activity
            RecordActivity(new ActivityEvent
            {
                Terminal = requester,
                Type = "helper",
                Action = "help_requested",
                Content = $"Requested help from {helperName} on: {taskTitle}",
                RelatedId = taskId
            });

            return new SendResult
            {
                Success = true,
                MessageId = message.Id,
                Delivered = deliverySuccess
            };
        }

        /// <summary>
        /// Notify multiple helpers at once (Tier 1 - lightweight).
        /// </summary>
        /// <param name="helperNames">List of helper terminal names.</param>
        /// <param name="taskId">ID of the task.</param>
        /// <param name="taskTitle">Title of the task.</param>
        /// <param name="assignee">Name of the primary task assignee.</param>
        /// <returns>Number of successful notifications.</returns>
        public async Task<int> NotifyHelpersAdded(IEnumerable<string> helperNames, string taskId, string taskTitle, string assignee)
        {
            int successCount = 0;
            foreach (var helper in helperNames)
            {
                var result = await NotifyHelperAdded(helper, taskId, taskTitle, assignee);
                if (result.Success) successCount++;
            }
            return successCount;
        }

        /// <summary>
        /// Notify an assignee that their task has become stale.
        /// Day 7: Warning notification ("Still relevant?")
        /// Day 14: Urgent notification ("Close or re-prioritize")
        /// </summary>
        /// <param name="assigneeName">Name of the terminal that owns the task.</param>
        /// <param name="taskId">ID of the stale task.</param>
        /// <param name="taskTitle">Title of the stale task.</param>
        /// <param name="staleLevel">1 = day 7 warning, 2 = day 14 urgent.</param>
        /// <param name="daysPaused">Number of days the task has been paused.</param>
        /// <returns>SendResult indicating success or failure.</returns>
        public async Task<SendResult> NotifyStaleTask(string assigneeName, string taskId, string taskTitle, int staleLevel, int daysPaused)
        {
            var assignee = GetTerminal(assigneeName);
            if (assignee == null)
            {
                return new SendResult
                {
                    Success = false,
                    Error = $"Assignee terminal not found: {assigneeName}"
                };
            }

            // Generate appropriate notification message based on stale level
            string content = staleLevel >= 2
                ? $"\u26a0\ufe0f ATTENTION: '{taskTitle}' paused for {daysPaused} days. Please close or re-prioritize."
                : $"\u23f0 Stale task check: '{taskTitle}' (task {taskId}) paused for {daysPaused} days. Still relevant? Answer with the respond_to_stale tool: still_relevant (keep it, restart the clock), reprioritize (back to To Do) or will_close.";

            // Persist to SQLite with notification type
            long queuedMessageId = 0;
            try
            {
                queuedMessageId = _messageQueueDb.EnqueueMessage(
                    "SYSTEM", assignee.Name, content, "stale_task", taskId, taskTitle);
                DebugLogService?.Warning("MessageBroker", $"Persisted stale_task notification {queuedMessageId}");
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to persist stale_task notification: {ex.Message}");
            }

            var message = new Message
            {
                Id = queuedMessageId > 0 ? queuedMessageId.ToString() : Guid.NewGuid().ToString("N"),
                From = "SYSTEM",
                To = assignee.Name,
                Content = content,
                NotificationType = staleLevel >= 2 ? NotificationType.HelpRequested : NotificationType.HelperAdded,
                TaskId = taskId,
                TaskTitle = taskTitle
            };

            // Add to recipient's queue (ensure queue exists — may be missing after reconnect)
            var queue = _messageQueues.GetOrAdd(assignee.Id, _ => new BlockingCollection<Message>());
            queue.Add(message);

            // Add to history
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            RaiseSafe(MessageSent, message);

            // Mark as delivering to prevent retry race condition
            if (queuedMessageId > 0)
            {
                try
                {
                    _messageQueueDb.MarkDelivering(queuedMessageId);
                    DebugLogService?.Warning("MessageBroker", $"Stale task notification {queuedMessageId} marked as delivering");
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"Failed to mark stale notification as delivering: {ex.Message}");
                }
            }

            // Attempt push delivery
            var deliverySuccess = false;
            try
            {
                if (OnMessageDelivery != null)
                {
                    DebugLogService?.Warning("MessageBroker", $"STALE_TASK: Calling OnMessageDelivery for message {message.Id} from SYSTEM to {assignee.Id}");
                    deliverySuccess = await OnMessageDelivery(message.Id, assignee.Id, "SYSTEM", content);
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Push delivery failed for stale_task: {ex.Message}");
                deliverySuccess = false;
            }

            // Update SQLite status
            if (queuedMessageId > 0)
            {
                try
                {
                    if (deliverySuccess)
                    {
                        _messageQueueDb.MarkDelivered(queuedMessageId);
                    }
                    else
                    {
                        _messageQueueDb.MarkFailed(queuedMessageId, "Initial delivery failed");
                    }
                }
                catch { /* ignore */ }
            }

            // Record activity
            RecordActivity(new ActivityEvent
            {
                Terminal = "System",
                Type = "stale",
                Action = staleLevel >= 2 ? "day14_warning" : "day7_warning",
                Content = content,
                RelatedId = taskId
            });

            return new SendResult
            {
                Success = true,
                MessageId = message.Id,
                Delivered = deliverySuccess
            };
        }

        #endregion

        /// <summary>
        /// Get pending messages for a terminal.
        /// </summary>
        public List<Message> GetMessages(string terminalId)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return new List<Message>();

            terminal.LastActiveAt = DateTime.UtcNow;

            var messages = new List<Message>();
            if (_messageQueues.TryGetValue(terminal.Id, out var queue))
            {
                while (queue.TryTake(out var message))
                {
                    message.Delivered = true;
                    messages.Add(message);
                }
            }

            // Sort by priority (critical first) then by timestamp within each tier
            if (messages.Count > 1)
            {
                messages.Sort((a, b) =>
                {
                    int aPri = MultiTerminal.Services.MessageQueueDatabase.MessagePriority.ToSortOrder(a.Priority);
                    int bPri = MultiTerminal.Services.MessageQueueDatabase.MessagePriority.ToSortOrder(b.Priority);
                    if (aPri != bPri) return bPri.CompareTo(aPri); // higher priority first
                    return a.Timestamp.CompareTo(b.Timestamp); // older first within same priority
                });
            }

            return messages;
        }

        /// <summary>
        /// Get all message history.
        /// </summary>
        public List<Message> GetMessageHistory(int maxCount = 100)
        {
            lock (_historyLock)
            {
                return _messageHistory
                    .OrderByDescending(m => m.Timestamp)
                    .Take(maxCount)
                    .OrderBy(m => m.Timestamp)
                    .ToList();
            }
        }

        /// <summary>
        /// Clear all messages and history.
        /// </summary>
        public void ClearAll()
        {
            foreach (var queue in _messageQueues.Values)
            {
                while (queue.TryTake(out _)) { }
            }

            lock (_historyLock)
            {
                _messageHistory.Clear();
            }
        }

        #region Kanban Task Methods

        /// <summary>
        /// Get a task by ID from the in-memory cache.
        /// </summary>
        public KanbanTask GetTask(string taskId)
            => _taskService.GetTask(taskId);

        /// <summary>
        /// Save a task object to the database and broadcast the update. Use when you've built or modified
        /// a task's properties directly and want it persisted as the current state.
        /// <para>Write-path ordering (P5 / 1df2a534): persist FIRST, then make the cache authoritative for
        /// this task id and broadcast — but ONLY on persist success. Pre-P5 this always broadcast even when
        /// the DB write threw (announcing a change that never landed) and never updated the cache (it
        /// assumed the caller had mutated the cached reference in place). Now a persist failure is logged
        /// and the cache/listeners are left untouched.</para>
        /// </summary>
        public void SaveTask(KanbanTask task)
            => _taskService.SaveTask(task);

        // Persists an agent report and fires ReportSaved so the kanban card
        // badges refresh. Used by TasksPanelControl when the human reviewer
        // hits Pass — we snapshot the cleared review_notes block to task_reports
        // before nulling so the audit trail survives (task 87ee90c3 F5).
        public string SaveTaskReport(string taskId, string agentName, string reportType, string reportContent, string verdict, int? score, string createdBy)
            => _taskService.SaveTaskReport(taskId, agentName, reportType, reportContent, verdict, score, createdBy);

        // REST data-access pass-throughs (task 7ce19175: TaskReportsController routes DB access
        // through the broker per API/CONVENTIONS.md). Thin wrappers over TaskDb.

        /// <summary>
        /// Persist an agent report with a caller-supplied id (+ optional invocationId) and fire
        /// ReportSaved so kanban badges refresh. Overload for the REST TaskReportsController, which
        /// owns id generation; the id-less overload above auto-generates the id for in-app callers.
        /// </summary>
        public void SaveTaskReport(string id, string taskId, string invocationId, string agentName, string reportType, string reportContent, string verdict, int? score, string createdBy)
            => _taskService.SaveTaskReport(id, taskId, invocationId, agentName, reportType, reportContent, verdict, score, createdBy);

        /// <summary>List agent reports for a task (metadata only, no content).</summary>
        public List<Dictionary<string, object>> GetTaskReports(string taskId, string agentName = null, int limit = 50)
            => _taskService.GetTaskReports(taskId, agentName, limit);

        /// <summary>Get a single agent report by id (full content).</summary>
        public Dictionary<string, object> GetTaskReport(string reportId)
            => _taskService.GetTaskReport(reportId);

        /// <summary>Load helper assignments for a task.</summary>
        public List<TaskHelper> LoadTaskHelpers(string taskId)
            => _taskService.LoadTaskHelpers(taskId);

        /// <summary>
        /// Resolve a caller-supplied project id to the canonical key stored in
        /// <see cref="_projects"/>. Agents routinely copy the 8-char short id
        /// from chip-formatted output (e.g. <c>list_projects</c>) instead of
        /// the full GUID; storing the truncated value would silently break
        /// every downstream lookup (worktree create-hook gate, project chips,
        /// filtering).
        ///
        /// _projects can hold a mix of 8-char keys (CreateProject default) and
        /// 36-char dashed GUIDs (project.json sync). When a short exact-match
        /// also prefixes one or more longer keys, the situation is ambiguous —
        /// we return null rather than guess and bind the task to the wrong
        /// project. Callers (CreateTask, UpdateTaskProject) treat null on
        /// non-empty input as "ambiguous, refuse to bind" and surface a
        /// failure to the user; SetTaskActive treats it as "skip worktree
        /// creation, emit a create_skipped event so the case is visible".
        ///
        /// Resolution order (each step short-circuits the next):
        /// 1. null / empty input → null silently.
        /// 1b. non-empty whitespace input → null + debug warning (probable
        ///     caller bug; behavior identical to null/empty otherwise).
        /// 2. exact key match found:
        ///    a. AND a longer key also starts with input AND input.Length &lt; 32
        ///       (so input itself is shorter than a canonical GUID) → null
        ///       + debug warning ("ambiguous, returning null").
        ///    b. otherwise → trimmed (caller intended this exact key).
        /// 3. input shorter than 4 chars → trimmed (don't prefix-match noise).
        /// 4. exactly one key starts with input (OrdinalIgnoreCase) → full key.
        /// 5. multiple keys start with input → null + debug warning
        ///    (genuinely ambiguous; symmetric with case 2a).
        /// 6. zero prefix-matches → trimmed + debug warning (unknown raw
        ///    value; let downstream lookups fail loudly rather than swallow).
        /// </summary>
        private string NormalizeProjectId(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                // Non-null, non-empty, but all whitespace. Behavior is the same
                // as null/empty (no project bound) but log it so caller bugs
                // (e.g. trimmed-too-aggressively-on-the-frontend) are visible.
                DebugLogService?.Info("MessageBroker", $"NormalizeProjectId: input was non-empty whitespace ({raw.Length} chars); treating as no-project intent.");
                return null;
            }
            string trimmed = raw.Trim();

            // Scan once; record exact match and prefix-match population in a single pass.
            bool exactMatch = false;
            string prefixOnlyMatch = null;
            int prefixOnlyHits = 0;
            foreach (var key in _projects.Keys)
            {
                if (string.Equals(key, trimmed, StringComparison.Ordinal))
                {
                    exactMatch = true;
                    continue;
                }
                if (trimmed.Length >= 4
                    && key.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    prefixOnlyMatch = key;
                    prefixOnlyHits++;
                }
            }

            if (exactMatch)
            {
                // Aliased exact match: input is itself a key but other keys start
                // with it too. Length < 32 catches both the 8-char short-id case
                // and any other non-canonical key shorter than a full GUID
                // (32-char "N" format, 36-char dashed format).
                if (prefixOnlyHits > 0 && trimmed.Length < 32)
                {
                    DebugLogService?.Info("MessageBroker", $"NormalizeProjectId: '{trimmed}' is a short exact key that also prefixes {prefixOnlyHits} longer key(s); ambiguous, returning null. Caller should pass the full id.");
                    return null;
                }
                return trimmed;
            }

            if (trimmed.Length < 4) return trimmed;

            if (prefixOnlyHits == 1) return prefixOnlyMatch;

            if (prefixOnlyHits >= 2)
            {
                // Genuinely ambiguous: input prefixes multiple registered keys.
                // Symmetric with the aliased-exact-match case above — return
                // null so callers (CreateTask, UpdateTaskProject) fast-fail
                // instead of storing a raw value that would silently fail
                // every downstream _projects lookup.
                DebugLogService?.Info("MessageBroker", $"NormalizeProjectId: '{trimmed}' prefixes {prefixOnlyHits} registered keys; ambiguous, returning null. Caller should pass the full id.");
                return null;
            }

            // prefixOnlyHits == 0: unknown raw value, no exact and no prefix
            // match. Storing it preserves caller intent and lets the value
            // round-trip — downstream lookups fail loudly rather than this
            // call swallowing a typo silently.
            DebugLogService?.Info("MessageBroker", $"NormalizeProjectId: '{trimmed}' had no prefix match in _projects; storing raw value.");
            return trimmed;
        }

        /// <summary>
        /// Public dry-run wrapper over <see cref="NormalizeProjectId"/>. Lets UI
        /// callers pre-validate a project id before submitting an edit, without
        /// mutating any state.
        ///
        /// Returns the canonical project id when the input resolves cleanly:
        /// - null/empty/whitespace input → returns null with ambiguous=false
        ///   (caller intent: "no project bound"; the empty-string and the
        ///   ambiguous-id paths must stay distinguishable so the UI can choose
        ///   to clear-the-binding vs. report-an-error).
        /// - Non-empty input that resolves to null (aliased-exact short id, or
        ///   — once the multi-prefix-match path is tightened — a short id that
        ///   prefixes multiple registered projects) → returns null with
        ///   ambiguous=true. Caller should surface the error to the user
        ///   instead of submitting the edit.
        /// - Non-empty input that resolves to a registered key → returns the
        ///   canonical full key with ambiguous=false.
        /// - Non-empty input with no exact and no unique-prefix match (unknown
        ///   raw value) → returns the trimmed input with ambiguous=false. The
        ///   downstream write path will store the raw value and emit a debug
        ///   warning, matching the existing fallback behaviour.
        /// </summary>
        public string TryNormalizeProjectId(string raw, out bool ambiguous)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                ambiguous = false;
                return null;
            }
            string canonical = NormalizeProjectId(raw);
            ambiguous = (canonical == null);
            return canonical;
        }

        /// <summary>
        /// Single source of truth for "does this task get a git worktree?" — task
        /// 4bcd1e24. Both <see cref="SetTaskActive"/> (activation) and the
        /// <see cref="UpdateTaskStatus"/> done-gate (completion) call this so the
        /// two can never disagree about a task's worktree eligibility. Before this
        /// consolidation each site inlined its own check and they had drifted:
        /// activation normalized <see cref="KanbanTask.ProjectId"/> via
        /// <see cref="NormalizeProjectId"/> before resolving the project, but the
        /// done-gate resolved <c>_projects</c> with the raw id — so a legacy
        /// truncated (8-char short) ProjectId materialized a worktree at activation
        /// yet silently no-op'd at completion (no auto-commit/prune/merge).
        ///
        /// <para>Read-only: this resolves the canonical project id and filesystem
        /// path WITHOUT mutating the task row. A caller that wants to self-heal a
        /// truncated ProjectId (only <see cref="SetTaskActive"/> does) persists
        /// <paramref name="canonicalProjectId"/> itself after calling this.</para>
        /// </summary>
        /// <param name="task">Task to evaluate (null → ineligible).</param>
        /// <param name="projectPath">Resolved project filesystem path when eligible; null otherwise.</param>
        /// <param name="canonicalProjectId">Normalized project id when one resolved; null/empty otherwise.</param>
        /// <param name="skipReason">
        /// Human-readable reason when ineligible; null when eligible. Reasons mirror
        /// the strings the activation path historically surfaced so callers can keep
        /// emitting identical user-facing notices.
        /// </param>
        /// <returns>
        /// true only when worktree mode is on AND the task's project resolves to a
        /// real filesystem path.
        /// </returns>
        private bool TryResolveWorktreeEligibility(
            KanbanTask task,
            out string projectPath,
            out string canonicalProjectId,
            out string skipReason)
        {
            projectPath = null;
            canonicalProjectId = null;
            skipReason = null;

            if (!MultiTerminal.Services.WorktreeConfig.IsEnabled)
            {
                skipReason = "worktree mode is off";
                return false;
            }

            if (task == null || string.IsNullOrEmpty(task.ProjectId))
            {
                skipReason = "task has no project association";
                return false;
            }

            canonicalProjectId = NormalizeProjectId(task.ProjectId);

            if (string.IsNullOrEmpty(canonicalProjectId))
            {
                skipReason = "id is ambiguous (matches multiple registered projects, or is a short prefix of one); pass the full project id";
                return false;
            }

            if (!_projects.TryGetValue(canonicalProjectId, out var proj))
            {
                skipReason = "project not registered or registry not yet loaded";
                return false;
            }

            if (string.IsNullOrEmpty(proj.Path))
            {
                skipReason = "project is registered but has no filesystem path";
                return false;
            }

            projectPath = proj.Path;
            return true;
        }

        /// <summary>
        /// Create a new task on the Kanban board.
        /// </summary>
        public CreateTaskResult CreateTask(string title, string description, string createdBy, string status = "todo", string priority = "normal", string projectId = null)
            => _taskService.CreateTask(title, description, createdBy, status, priority, projectId);

        /// <summary>
        /// Create a quick-task — a lightweight, immutable attribution anchor for trivial
        /// working-tree changes that don't warrant a full kanban card. Always status='done',
        /// no checklist, no plan. After creation only the title can be edited (via
        /// <see cref="UpdateQuickTaskTitle"/>); all other mutation methods reject the task.
        /// Hidden by default from list_tasks (controller-level filter). See task d42423e3.
        /// </summary>
        public CreateTaskResult CreateQuickTask(string title, string createdBy, string projectId = null)
            => _taskService.CreateQuickTask(title, createdBy, projectId);

        /// <summary>
        /// Update the title of a quick-task. The only mutation allowed on quick-tasks
        /// (per the immutability contract — see <see cref="CreateQuickTask"/>).
        /// Returns Success=false if the task isn't a quick-task or doesn't exist.
        /// </summary>
        public UpdateTaskResult UpdateQuickTaskTitle(string taskId, string newTitle, string updatedBy)
            => _taskService.UpdateQuickTaskTitle(taskId, newTitle, updatedBy);

        /// <summary>
        /// Claim a task by assigning it to a terminal.
        /// Priority-aware stack behavior based on task's priority field:
        /// - urgent: Pauses current active task (unless in critical section), makes this task active
        /// - normal: Queues behind current active task (default)
        /// - low: Added to bottom of paused stack
        /// </summary>
        /// <param name="taskId">The task ID to claim</param>
        /// <param name="assignee">The terminal name claiming the task</param>
        /// <param name="priorityOverride">Optional priority override. If specified, uses this instead of task's priority.</param>
        /// <param name="allowReassign">When true, a task already claimed by another agent is reassigned to <paramref name="assignee"/> (task cf32b08f).</param>
        /// <param name="expectedProjectId">When set, ANY claim (unassigned claim or takeover) is refused unless the task belongs to this project (cf32b08f HIGH-2/HIGH-3 — write bound to the project-scoped read contract).</param>
        public ClaimTaskResult ClaimTask(string taskId, string assignee, string priorityOverride = null, bool allowReassign = false, string expectedProjectId = null)
            => _taskService.ClaimTask(taskId, assignee, priorityOverride, allowReassign, expectedProjectId);

        /// <summary>
        /// Check if a terminal is currently in a critical section.
        /// Critical sections have a bounded timeout (max 30 seconds).
        /// </summary>
        /// <summary>
        /// Returns true if the name represents a temporary native agent (e.g. "Agent Alice").
        /// These are short-lived Claude Code subagents that should not get persistent profiles.
        /// </summary>
        private static bool IsTemporaryAgent(string name)
        {
            return name.StartsWith("Agent ", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Update the status of a task.
        /// Implements stack behavior: when a task is marked "done" and was active,
        /// auto-resume the most recently paused task for that assignee.
        /// </summary>
        public UpdateTaskStatusResult UpdateTaskStatus(string taskId, string status)
            => _taskService.UpdateTaskStatus(taskId, status);

        /// <summary>
        /// Move a task to a new position in the kanban. Handles both same-column
        /// reorder and cross-column move (status change) atomically: if newStatus
        /// differs from the current status, status updates first via the standard
        /// path (which fires resume-stack / activity / changelog side-effects),
        /// then sort_order is written. If sort_order is unchanged (newSortOrder
        /// equals current), the call is a no-op past the status update.
        ///
        /// Gap-collapse guard: when the chosen newSortOrder lands within
        /// MIN_SORT_GAP of either neighbor in the target column, the column is
        /// rebalanced into 1000-unit gaps and newSortOrder is recomputed via the
        /// post-rebalance neighbor midpoint. Prevents float collapse over many
        /// successive midpoint insertions (item 7).
        /// </summary>
        public UpdateTaskStatusResult ReorderTask(string taskId, string newStatus, double newSortOrder, string updatedBy)
            => _taskService.ReorderTask(taskId, newStatus, newSortOrder, updatedBy);

        /// <summary>
        /// Update a task's title and description.
        /// </summary>
        public UpdateTaskResult UpdateTask(string taskId, string title, string description, string updatedBy = null, string plan = null, string implementationSummary = null, string testResults = null, string implementationChecklistJson = null)
            => _taskService.UpdateTask(taskId, title, description, updatedBy, plan, implementationSummary, testResults, implementationChecklistJson);

        /// <summary>
        /// Title-only rename for a task — the narrow-surface counterpart to
        /// <see cref="UpdateTask"/>'s multi-field edit. Works for both regular
        /// and quick-tasks (a quick-task's title is the one field its
        /// immutability contract allows to change). Used by the rename_task
        /// MCP tool / PATCH /api/tasks/{id}/title — neither needs the full
        /// edit_task surface, so this path skips description/plan/priority/
        /// project/status touches that <see cref="UpdateTask"/> would either
        /// require or clobber.
        /// </summary>
        public UpdateTaskResult RenameTask(string taskId, string newTitle, string updatedBy)
            => _taskService.RenameTask(taskId, newTitle, updatedBy);

        /// <summary>
        /// Update a task's checklist JSON.
        /// </summary>
        public UpdateTaskResult UpdateTaskChecklist(string taskId, string checklistJson)
            => _taskService.UpdateTaskChecklist(taskId, checklistJson);

        /// <summary>
        /// Append items to a task's existing checklist without replacing it.
        /// Unlike <see cref="UpdateTaskChecklist"/> (a full replace), the caller does not have to
        /// round-trip and faithfully rebuild the whole list (which risks dropping an existing item's
        /// status/notes when re-serializing a stale snapshot). This is server-authoritative: each
        /// appended item is rebuilt from a whitelist (a non-empty "item" description plus a validated
        /// initial status); caller-supplied Done/Notes/AssignedTo/CycleCount/SortOrder are ignored so
        /// append can't forge audit history or bypass the transition state machine. The
        /// read-modify-write is serialized under TaskService's checklist mutation lock (shared with the
        /// other checklist mutators) so it won't clobber a concurrent append/transition/assign, and it
        /// fails closed if persistence throws.
        /// </summary>
        public UpdateTaskResult AppendChecklistItems(string taskId, string itemsJson)
            => _taskService.AppendChecklistItems(taskId, itemsJson);

        /// <summary>
        /// Write the plain-language gloss onto ONE checklist item and nothing else (task a455e295).
        /// See <see cref="TaskService.SetChecklistItemGloss"/> — this is the write path a background
        /// backfill agent must use, because a full-array replace from a stale snapshot silently
        /// reverts any transition made while the agent was thinking.
        /// </summary>
        public SetChecklistItemGlossResult SetChecklistItemGloss(string taskId, int itemIndex, ChecklistItemGloss gloss)
            => _taskService.SetChecklistItemGloss(taskId, itemIndex, gloss);

        // ---- Gloss backfill (task a455e295) ----

        /// <summary>
        /// Starts the background agent that writes missing checklist glosses. Set by MainForm, which
        /// owns process spawning — the same DI-set-collaborator shape as
        /// <c>SpawnService.OnSpawnAgentRequested</c>. Left null in headless/test hosts, where the
        /// backfill simply reports that it cannot spawn instead of pretending it wrote anything.
        /// </summary>
        public Func<string, string, Task<(bool success, string error)>> GlossWriterSpawner { get; set; }

        private GlossBackfillService _glossBackfill;
        private readonly object _glossBackfillLock = new object();

        private GlossBackfillService GlossBackfill
        {
            get
            {
                // Lazy: reading the env config at construction would run before MainForm has had a
                // chance to set GlossWriterSpawner, and the ctor logs what it resolved.
                if (_glossBackfill == null)
                {
                    lock (_glossBackfillLock)
                    {
                        _glossBackfill ??= new GlossBackfillService(this);
                    }
                }

                return _glossBackfill;
            }
        }

        void ITaskServiceHost.RequestGlossBackfill(string taskId, string reason)
        {
            try
            {
                var task = _taskService.GetTask(taskId);
                if (task != null)
                {
                    GlossBackfill.RequestBackfill(task, reason);
                }
            }
            catch (Exception ex)
            {
                // Sits on a committed write path — it does not get to throw. See the interface docs.
                DebugLogService?.Warning("GlossBackfill", $"RequestGlossBackfill({taskId}) failed: {ex.Message}");
            }
        }

        DateTime IGlossBackfillHost.UtcNow => DateTime.UtcNow;

        string IGlossBackfillHost.GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);

        void IGlossBackfillHost.LogInfo(string message) => DebugLogService?.Info("GlossBackfill", message);

        void IGlossBackfillHost.LogWarning(string message) => DebugLogService?.Warning("GlossBackfill", message);

        async Task<(bool success, string error)> IGlossBackfillHost.SpawnGlossWriterAsync(string taskId, string prompt)
        {
            var spawner = GlossWriterSpawner;
            if (spawner == null)
            {
                return (false, "No gloss-writer spawner is registered (MainForm not initialized).");
            }

            return await spawner(taskId, prompt).ConfigureAwait(false);
        }

        /// <summary>
        /// Update a task's implementation checklist JSON.
        /// </summary>
        public UpdateTaskResult UpdateTaskImplementationChecklist(string taskId, string implementationChecklistJson)
            => _taskService.UpdateTaskImplementationChecklist(taskId, implementationChecklistJson);

        /// <summary>
        /// Toggle auto-status for a task. When enabled, status is derived from checklist.
        /// When disabled, user controls status directly.
        /// </summary>
        public UpdateTaskResult SetAutoStatus(string taskId, bool enabled)
            => _taskService.SetAutoStatus(taskId, enabled);

        /// <summary>
        /// Update a task's priority.
        /// </summary>
        public UpdateTaskResult UpdateTaskPriority(string taskId, string priority)
            => _taskService.UpdateTaskPriority(taskId, priority);

        /// <summary>
        /// Update a task's project assignment.
        /// </summary>
        public UpdateTaskResult UpdateTaskProject(string taskId, string projectId)
            => _taskService.UpdateTaskProject(taskId, projectId);

        /// <summary>
        /// Update a task's assignee (without complex stack logic - simple assignment change).
        /// </summary>
        public UpdateTaskResult UpdateTaskAssignee(string taskId, string assignee)
            => _taskService.UpdateTaskAssignee(taskId, assignee);

        // =============================================
        // Kanban Workflow: Enhanced Checklist Operations
        // =============================================

        /// <summary>
        /// Transition a checklist item to a new status with mandatory notes.
        /// Enforces the state machine: pending→coding→testing→done (with cycling).
        /// Agent can: pending→coding, coding→testing.
        /// PM/tester can: testing→coding, testing→done.
        /// </summary>
        public UpdateChecklistItemResult TransitionChecklistItem(string taskId, int itemIndex, string newStatus, string notes, string updatedBy)
            => _taskService.TransitionChecklistItem(taskId, itemIndex, newStatus, notes, updatedBy);

        /// <summary>
        /// Assign a checklist item to a specific agent (or unassign by passing null).
        /// </summary>
        public UpdateTaskResult AssignChecklistItem(string taskId, int itemIndex, string assignee)
            => _taskService.AssignChecklistItem(taskId, itemIndex, assignee);

        /// <summary>
        /// Update a task's continuation notes for session handoff.
        /// </summary>
        public UpdateContinuationResult UpdateTaskContinuation(string taskId, string continuationNotes, string updatedBy)
            => _taskService.UpdateTaskContinuation(taskId, continuationNotes, updatedBy);

        /// <summary>
        /// Update a task's plan field.
        /// </summary>
        public UpdateTaskResult UpdateTaskPlan(string taskId, string plan, string updatedBy)
            => _taskService.UpdateTaskPlan(taskId, plan, updatedBy);

        /// <summary>
        /// Update a task's implementation summary and/or test results.
        /// </summary>
        public UpdateTaskResult UpdateTaskSummaryFields(string taskId, string implementationSummary, string testResults, string updatedBy)
            => _taskService.UpdateTaskSummaryFields(taskId, implementationSummary, testResults, updatedBy);

        /// <summary>
        /// Set a task as active, auto-pausing all other active tasks for the same assignee.
        /// Enforces the "only one active task" rule.
        /// </summary>
        public SetTaskActiveResult SetTaskActive(string taskId, string updatedBy)
            => _taskService.SetTaskActive(taskId, updatedBy);

        /// <summary>
        /// Delete a task from the Kanban board.
        /// </summary>
        public DeleteTaskResult DeleteTask(string taskId, string deletedBy = null)
            => _taskService.DeleteTask(taskId, deletedBy);

        // =============================================
        // Task Relationships
        // =============================================

        public AddRelationshipResult AddRelationship(string sourceTaskId, string targetTaskId, string type, string createdBy)
            => _taskService.AddRelationship(sourceTaskId, targetTaskId, type, createdBy);

        public RemoveRelationshipResult RemoveRelationship(string sourceTaskId, string targetTaskId)
            => _taskService.RemoveRelationship(sourceTaskId, targetTaskId);

        public GetRelationshipsResult GetRelationships(string taskId)
            => _taskService.GetRelationships(taskId);

        // =============================================
        // Task File Links
        // =============================================

        public LinkFileResult LinkFile(string taskId, string filePath, string description, int? lineStart, int? lineEnd, string addedBy, int? checklistItemIndex = null)
            => _taskService.LinkFile(taskId, filePath, description, lineStart, lineEnd, addedBy, checklistItemIndex);

        public UnlinkFileResult UnlinkFile(string taskId, string filePath)
            => _taskService.UnlinkFile(taskId, filePath);

        public GetTaskFilesResult GetTaskFiles(string taskId)
            => _taskService.GetTaskFiles(taskId);

        // Returns:
        //   non-null set of item indexes when item-scoped links exist for the file.
        //   null when ANY task-scoped link (checklist_item_index IS NULL) exists for
        //     the file — caller treats as "applies to all items" (backward compat).
        //   empty set when no link exists at all — caller decides fallback.
        // On exception: returns null (= same fallback path as task-scoped). Returning
        // empty would have masked a transient DB hiccup as "no link" and silently
        // dropped that comment from routing while other comments still computed a
        // routed set; null instead routes to bulk-bounce so notes never go missing
        // because of an intermittent SQLite error (Run 2 code-review/debugger LOW).
        public HashSet<int> GetItemsLinkedToFile(string taskId, string filePath)
            => _taskService.GetItemsLinkedToFile(taskId, filePath);

        /// <summary>
        /// Get all tasks.
        /// </summary>
        public List<KanbanTask> GetTasks()
            => _taskService.GetTasks();

        /// <summary>
        /// Get all tasks filtered by project ID.
        /// </summary>
        /// <param name="projectId">Project ID to filter by, or null for all tasks.</param>
        public List<KanbanTask> GetTasks(string projectId)
            => _taskService.GetTasks(projectId);

        /// <summary>
        /// Get the active in-progress task for a specific agent.
        /// Checks in-memory cache first, falls back to database.
        /// </summary>
        public KanbanTask GetMyActiveTask(string agentName, string projectId = null)
            => _taskService.GetMyActiveTask(agentName, projectId);

        /// <summary>
        /// Resolve the agent's active task for WORKTREE/CWD purposes. Distinct
        /// from <see cref="GetMyActiveTask"/>, which is strict (assignee +
        /// <c>sub_status='active'</c>) and must stay that way so kanban callers
        /// (session-start, get_my_active_task) never see a paused task.
        ///
        /// <para>A HELPER is never the task assignee, so the strict lookup always
        /// misses for them — yet a helper still owns a per-agent worktree it must
        /// be routed into (get_active_worktree, and the spawn-cwd resolvers
        /// <see cref="ResolveTaskWorktreePath"/> / <see cref="ResolveTaskRepoRoot"/>).
        /// The helper's own active <c>task_worktrees</c> row is the per-agent
        /// active pointer; resolve the task from it. Falls back to the strict
        /// result for the assignee (unchanged), so assignee resolution is
        /// byte-identical. Most-recent active worktree row wins when an agent
        /// helps on several tasks (task bab81a92, fixes acceptance scenario 2b).</para>
        /// </summary>
        public KanbanTask ResolveActiveTaskForAgent(string agentName, string projectId = null)
            => _taskService.ResolveActiveTaskForAgent(agentName, projectId);

        /// <summary>
        /// Debug-only cache-coherency check (P5 / 1df2a534): samples up to <paramref name="sampleSize"/>
        /// cached tasks and compares the persisted tasks-ROW fields against the DB row, reporting any
        /// divergence. (<see cref="KanbanTask.Helpers"/> live in the <c>task_helpers</c> side table, not
        /// the tasks row, so they are out of scope here.) Under the single write path the answer is always
        /// "coherent" — this is the observable evidence that clone→persist→swap keeps <c>_tasks</c> in
        /// lockstep with the tasks table. Not on any hot path; exposed via the debug endpoint and exercised
        /// as verification in the P5 test suite.
        /// </summary>
        public CacheCoherencyReport VerifyCacheCoherency(int sampleSize = 50)
            => _taskService.VerifyCacheCoherency(sampleSize);

        /// <summary>
        /// Add a helper to a task and send Tier 1 notification.
        /// </summary>
        /// <param name="taskId">The task ID.</param>
        /// <param name="helperName">Name of the helper terminal to add.</param>
        /// <param name="addedBy">Name of the terminal adding the helper (usually the assignee).</param>
        /// <returns>Result indicating success or failure.</returns>
        public Task<AddHelperResult> AddHelper(string taskId, string helperName, string addedBy)
            => _taskService.AddHelper(taskId, helperName, addedBy);

        /// <summary>
        /// Remove a helper from a task.
        /// </summary>
        /// <param name="taskId">The task ID.</param>
        /// <param name="helperName">Name of the helper terminal to remove.</param>
        /// <returns>Result indicating success or failure.</returns>
        public RemoveHelperResult RemoveHelper(string taskId, string helperName)
            => _taskService.RemoveHelper(taskId, helperName);

        /// <summary>
        /// Request help from a helper on a task and send Tier 2 notification.
        /// </summary>
        /// <param name="taskId">The task ID needing help.</param>
        /// <param name="fromTerminal">Terminal name requesting help (usually the assignee).</param>
        /// <param name="helperName">Name of the helper to request help from.</param>
        /// <param name="message">Details about what help is needed.</param>
        /// <returns>Result indicating success or failure.</returns>
        public Task<RequestHelpResult> RequestHelp(string taskId, string fromTerminal, string helperName, string message)
            => _taskService.RequestHelp(taskId, fromTerminal, helperName, message);

        /// <summary>
        /// Respond to a stale task notification.
        /// </summary>
        /// <param name="taskId">The task ID.</param>
        /// <param name="response">Response: 'still_relevant', 'will_close', or 'reprioritize'.</param>
        /// <param name="terminalName">Terminal name responding to the notification.</param>
        /// <returns>Result indicating success or failure.</returns>
        public RespondStaleResult RespondToStale(string taskId, string response, string terminalName)
            => _taskService.RespondToStale(taskId, response, terminalName);

        /// <summary>Sets a task's stale level through the task write path (ticket 28845a5f).</summary>
        public bool FlagTaskStale(string taskId, int level) => _taskService.FlagStale(taskId, level);

        /// <summary>
        /// Get helpers for a task.
        /// </summary>
        /// <param name="taskId">The task ID.</param>
        /// <returns>List of helper names.</returns>
        public List<string> GetTaskHelpers(string taskId)
            => _taskService.GetTaskHelpers(taskId);

        /// <summary>
        /// Analyze task complexity to determine if a plan should be suggested.
        /// </summary>
        /// <param name="taskId">The task ID to analyze.</param>
        /// <returns>ComplexityAnalysisResult with score, signals, and recommendation.</returns>
        public ComplexityAnalysisResult AnalyzeTaskComplexity(string taskId)
            => _taskService.AnalyzeTaskComplexity(taskId);
        #endregion

        #region Project Methods

        /// <summary>
        /// Create a new project.
        /// Shared entry point for both the UI "New Project" dialog (MainForm) and the
        /// create_project MCP tool. Generates an 8-char ID, writes both the SQLite row
        /// (via the simple SaveProject + the richer SaveRichProject through
        /// ProjectService.SaveProject) AND the portable .claude/project.json, fires
        /// ProjectsUpdated, and records a "project created" activity event.
        ///
        /// Duplicate detection (task 9f95ab0c): a folder already holds a project when it has a
        /// .claude/project.json OR a database row points at it (normalized path, see
        /// <see cref="FindExistingProjectAtPath"/>). With allowReuseExisting=false (the default, and what
        /// the New Project dialog and POST /api/projects use) that is a clean error carrying
        /// <see cref="CreateProjectResult.ExistingProjectId"/>. With allowReuseExisting=true the existing
        /// project is ADOPTED — registered with the broker under its own id — and its name, description,
        /// createdAt and team lead are never overwritten; <paramref name="name"/> and
        /// <paramref name="description"/> are ignored for it. Renaming is a separate, explicit
        /// <see cref="UpdateProject"/>.
        /// </summary>
        public CreateProjectResult CreateProject(
            string name,
            string description,
            string createdBy,
            string path = null,
            string teamLead = null,
            string defaultTerminal = null,
            string projectType = null,
            string currentVersion = null,
            bool allowReuseExisting = false,
            string existingProject = null)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new CreateProjectResult { Success = false, Error = "Project name is required" };
            }

            CreateProjectResult result = null;
            ActivityEvent activity = null;
            lock (_projectCreateLock)
            {
                string lockError = RunUnderCrossSessionCreateMutex(() =>
                {
                    var existing = FindExistingProjectAtPath(path);
                    TestHookAfterFolderCheck?.Invoke();

                    if (existing.Exists && !allowReuseExisting && existing.IsUnregisteredProjectFile)
                    {
                        // GitHub #102: a leftover project.json of a deleted (or copied) project is never adopted
                        // silently. The caller must say which: restore it, or start a new project here.
                        if (string.Equals(existingProject, ExistingProjectChoice.Restore, StringComparison.Ordinal))
                        {
                            result = AdoptExistingProjectLocked(existing, createdBy, out activity);
                            return;
                        }

                        if (string.Equals(existingProject, ExistingProjectChoice.New, StringComparison.Ordinal))
                        {
                            string folderWithFile = existing.ProjectPath ?? path;
                            string kept;
                            try { kept = SetAsideProjectFile(folderWithFile); }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                            {
                                result = new CreateProjectResult { Success = false, FolderOccupied = true, ExistingProjectId = existing.ProjectId, Error = $"Could not set the old project.json aside: {ex.Message}" };
                                return;
                            }

                            // A failed create puts the old file back, so the folder is not left with only
                            // project.json.old (pipeline Run 1, debugger + Codex).
                            bool created = false;
                            try
                            {
                                result = CreateNewProjectLocked(name, description, createdBy, path, teamLead, defaultTerminal,
                                    projectType, currentVersion, out activity);
                                created = result != null && result.Success;
                            }
                            finally
                            {
                                if (!created) RestoreSetAsideProjectFile(folderWithFile, kept);
                            }

                            return;
                        }

                        result = new CreateProjectResult
                        {
                            Success = false,
                            FolderOccupied = true,
                            ExistingProjectId = existing.ProjectId,
                            Error = ExistingProjectDetector.DescribeUnregistered(existing) +
                                " Ask the Owner, then call again with existingProject=\"restore\" (brings it back with its id, settings and tasks) " +
                                "or existingProject=\"new\" (a new project with a new id; the old file is kept as .claude\\project.json.old).",
                        };
                        return;
                    }

                    if (existing.Exists)
                    {
                        if (!allowReuseExisting)
                        {
                            string reason = ExistingProjectDetector.DescribeProblem(existing)
                                ?? $"A project already exists at path '{path}' (id: {existing.ProjectId}, name: '{existing.ProjectName}'). Use update_project to modify it.";
                            result = new CreateProjectResult
                            {
                                Success = false,
                                FolderOccupied = true,
                                ExistingProjectId = existing.ProjectId,
                                Error = reason,
                            };
                            return;
                        }
                        result = AdoptExistingProjectLocked(existing, createdBy, out activity);
                    }
                    else
                    {
                        result = CreateNewProjectLocked(name, description, createdBy, path, teamLead, defaultTerminal,
                            projectType, currentVersion, out activity);
                    }
                });
                if (lockError != null)
                    return new CreateProjectResult { Success = false, Error = lockError };
            }

            // Events are raised outside the lock: a subscriber that calls back into the broker must not
            // be able to deadlock against a create on another thread.
            RaiseProjectChangeEvents(activity);
            return result;
        }

        /// <summary>
        /// "Open existing" from New Project (task 9f95ab0c): make sure the broker and the database know
        /// the project already at <paramref name="path"/>, under its own id, without changing it. Refuses
        /// a free folder, and any folder whose project cannot safely be opened
        /// (<see cref="ExistingProjectMatch.Problem"/>).
        /// </summary>
        public CreateProjectResult RegisterExistingProject(string path, string createdBy)
        {
            CreateProjectResult result = null;
            ActivityEvent activity = null;
            lock (_projectCreateLock)
            {
                string lockError = RunUnderCrossSessionCreateMutex(() =>
                {
                    var existing = FindExistingProjectAtPath(path);
                    result = existing.Exists
                        ? AdoptExistingProjectLocked(existing, createdBy, out activity)
                        : new CreateProjectResult { Success = false, Error = $"There is no project at '{path}'." };
                });
                if (lockError != null)
                    return new CreateProjectResult { Success = false, Error = lockError };
            }

            RaiseProjectChangeEvents(activity);
            return result;
        }

        private void RaiseProjectChangeEvents(ActivityEvent activity)
        {
            if (activity == null)
                return;
            BroadcastProjectUpdate();
            RecordActivity(activity);
        }

        /// <summary>
        /// Compensating delete for a create whose caller failed AFTER <see cref="CreateProject"/> succeeded
        /// (written for the Project Manager's rich save, task 9f95ab0c Run 3; no production caller since that
        /// dialog was retired in e20e2ce0), so a retry starts clean. ID-bound: removes
        /// the row and cache entry with exactly this id, and the folder's project.json only if it carries
        /// this id. Returns null when done (or when there was nothing with that id), else why it could not.
        /// </summary>
        /// <param name="projectId">The id the create returned. The folder is never taken from the caller: it is
        /// the one the create recorded (<see cref="_createdProjectFolders"/>), else the row's. When the row is
        /// already gone (an earlier undo removed it but failed to delete project.json), the recorded folder is
        /// how this undo finishes that delete.</param>
        public string UndoProjectCreate(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return "There is no project id to roll back.";

            // No-throw (Run 4): the caller is a dialog's button handler, where an escaping exception crashes
            // the app. Every failure inside (database read or delete, mutex wait or release) becomes the
            // returned error, and the dialog keeps the id so the user can retry the undo.
            string error = null;
            MultiTerminal.Models.Project removed = null;
            try
            {
                lock (_projectCreateLock)
                {
                    string lockError = RunUnderCrossSessionCreateMutex(() =>
                    {
                        TestHookBeforeUndo?.Invoke(projectId);
                        var rich = _projectDb.GetRichProject(projectId);
                        _projects.TryGetValue(projectId, out var cached);
                        _createdProjectFolders.TryGetValue(projectId, out var createdFolder);
                        if (rich == null && cached == null)
                        {
                            // Row already gone (Run 5): finish a project.json delete an earlier undo could not
                            // do, in the folder the create wrote (Run 6: never a caller-supplied folder).
                            error = DeleteProjectJsonIfOwned(projectId, createdFolder);
                            if (error == null)
                                _createdProjectFolders.TryRemove(projectId, out _);
                            return;
                        }
                        string path = createdFolder ?? rich?.Path ?? cached?.Path;
                        error = RollBackCreatedProject(projectId, path);
                        if (error == null)
                        {
                            _createdProjectFolders.TryRemove(projectId, out _);
                            removed = rich ?? new MultiTerminal.Models.Project { Id = projectId, Name = cached?.Name, Path = path };
                        }
                    });
                    if (lockError != null)
                        return lockError;
                }
            }
            catch (Exception ex)
            {
                LogError($"UndoProjectCreate {projectId} failed: {ex.Message}");
                return $"Rolling back project {projectId} failed: {ex.Message}";
            }

            if (removed != null)
            {
                // The same notifications a normal removal raises (ProjectService.UnregisterProject), so
                // CodeGraphWatcher stops watching the folder. Each step is attempted on its own (Run 5), and a
                // notification failure does not turn the undo into a failure: the data IS removed.
                try
                {
                    foreach (var failure in ProjectService?.NotifyProjectRemoved(removed) ?? Array.Empty<Exception>())
                        LogError($"UndoProjectCreate {projectId}: a removal subscriber failed: {failure.Message}");
                }
                catch (Exception ex)
                {
                    LogError($"UndoProjectCreate {projectId}: removal notifications failed: {ex.Message}");
                }
                try
                {
                    BroadcastProjectUpdate();
                }
                catch (Exception ex)
                {
                    LogError($"UndoProjectCreate {projectId}: ProjectsUpdated broadcast failed: {ex.Message}");
                }
            }
            return error;
        }

        /// <summary>Test seam (InternalsVisibleTo): runs first inside the undo's critical section.</summary>
        internal Action<string> TestHookBeforeUndo { get; set; }

        /// <summary>
        /// Test seam (InternalsVisibleTo): replaces the database row delete in the create rollback, so a test
        /// can make it fail.
        /// </summary>
        internal Func<string, bool> TestHookDeleteProjectRow { get; set; }

        /// <summary>
        /// Runs <paramref name="body"/> holding the per-user, cross-session project-create mutex (second
        /// layer of the create lock, see <see cref="_projectCreateLock"/>). Returns null when the body ran,
        /// or the refusal: any failure to open or acquire the mutex fails closed, because the body is a
        /// check-then-write that is only correct when no other MultiTerminal process runs it concurrently.
        /// No explicit ACL: another local user who pre-creates this per-SID name with a hostile DACL can only
        /// make creates refuse (an accepted, fail-closed denial of service; no data is touched).
        /// Called with _projectCreateLock held (lock order: in-process lock, then mutex, everywhere), and
        /// held only for the short critical section. A Mutex is thread-affine; the body is synchronous.
        /// </summary>
        private string RunUnderCrossSessionCreateMutex(Action body)
        {
            const string busy = "Another MultiTerminal instance is creating a project; try again.";
            System.Threading.Mutex mutex = null;
            try
            {
                try
                {
                    mutex = new System.Threading.Mutex(false, ProjectCreateMutexName);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException
                                           || ex is System.Threading.WaitHandleCannotBeOpenedException || ex is ArgumentException)
                {
                    LogError($"Project create: opening mutex '{ProjectCreateMutexName}' failed: {ex.Message}");
                    return $"{busy} (The cross-session project lock could not be opened: {ex.Message})";
                }

                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(ProjectCreateMutexTimeout);
                }
                catch (System.Threading.AbandonedMutexException)
                {
                    // The previous holder died mid-create. This thread owns the mutex now, and the body's folder
                    // check runs regardless, so whatever that create left behind is seen as occupied.
                    DebugLogService?.Warning("MessageBroker", $"Project create: mutex '{ProjectCreateMutexName}' was abandoned by its previous holder; continuing");
                    acquired = true;
                }

                if (!acquired)
                    return busy;

                try
                {
                    body();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
                return null;
            }
            finally
            {
                mutex?.Dispose();
            }
        }

        /// <summary>
        /// Name of the cross-session create mutex: Global (spans console and RDP sessions) and per user
        /// (the database and %APPDATA% are per user). Test seam (InternalsVisibleTo): tests use a unique name.
        /// </summary>
        internal string ProjectCreateMutexName { get; set; } = DefaultProjectCreateMutexName();

        /// <summary>Bounded wait for the create mutex; a timeout refuses the create. Test seam.</summary>
        internal TimeSpan ProjectCreateMutexTimeout { get; set; } = TimeSpan.FromSeconds(10);

        private static string DefaultProjectCreateMutexName()
        {
            string sid = null;
            try
            {
                sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            }
            catch (System.Security.SecurityException)
            {
                // Fall through to the user-name form below.
            }
            return @"Global\MultiTerminal.ProjectCreate." + (sid ?? Environment.UserDomainName + "." + Environment.UserName);
        }

        /// <summary>
        /// Serializes every check-then-write on project folders: <see cref="CreateProject"/> and
        /// <see cref="RegisterExistingProject"/> hold it from <see cref="FindExistingProjectAtPath"/> to the
        /// last write, so two creates on one folder cannot both see it free (pipeline Run 1 on 9f95ab0c).
        /// One global lock is fine: creates are rare and human-paced.
        ///
        /// What it covers: the paths that CREATE a project in a folder all run through this broker,
        /// in-process: the start-screen New Project dialog (MainForm) and POST /api/projects (so the
        /// create_project MCP tool). (The Project Manager dialog's New Project also came here from Run 2
        /// until the dialog was retired in e20e2ce0.) ProjectService.RegisterProject now has no callers; the
        /// ProjectRegistered sync hook that adopts its output still runs through CreateProject. Paths that
        /// are NOT covered, and why that is safe: ChangelogService/VersioningService and the edit dialogs
        /// re-save an already registered project under its own id; MainForm's auto-registration of a
        /// discovered folder re-saves that folder's OWN project.json, and since Run 2 skips it when the id
        /// is registered at another folder (ProjectService.AutoRegisterDiscoveredProject).
        ///
        /// Two layers. This object serializes creates within one process. Across processes it is NOT
        /// enough: SingleInstanceGuard (Local\MultiTerminal.SingleInstance) allows one MultiTerminal per
        /// Windows SESSION, and one user can run a console and an RDP session at once, sharing the per-user
        /// database and the same folders (Run 3 corrected Run 2's claim that single-instance made this
        /// safe). So the critical section also holds a per-user, cross-session named mutex
        /// (Global\MultiTerminal.ProjectCreate.&lt;user SID&gt;, see
        /// <see cref="RunUnderCrossSessionCreateMutex"/>); failing to get it refuses the create. Lock order
        /// is always this object, then the mutex. NOT a unique index on projects.path: the live database
        /// already holds a same-path pair ("Testing" d08313df and "mt-stress-fixture" 25760f44), so that
        /// migration would fail on existing data.
        /// </summary>
        private readonly object _projectCreateLock = new object();

        /// <summary>
        /// Project id -> the folder <see cref="CreateProject"/> actually wrote that project's project.json to
        /// (canonical: a worktree path is stored as its repo root). <see cref="UndoProjectCreate"/> takes its
        /// folder ONLY from here or the row (Run 6): never from a caller, whose dialog fields stay editable
        /// after a failed save, so a caller-supplied folder could name a different folder holding a copied
        /// project.json with the same id. In memory: an entry is removed when its undo completes; the rest are
        /// one short string per project created this session.
        /// </summary>
        private readonly ConcurrentDictionary<string, string> _createdProjectFolders = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Test seam (InternalsVisibleTo): runs inside <see cref="_projectCreateLock"/> between the folder
        /// check and the first write, so a test can hold two creates at exactly the racy point.
        /// </summary>
        internal Action TestHookAfterFolderCheck { get; set; }

        /// <summary>
        /// Test seam (InternalsVisibleTo): looks for the folder's .claude/project.json. Production uses the
        /// real file system probe, which reports Indeterminate when it cannot look.
        /// </summary>
        internal Func<string, ProjectFileState> ProjectFileProbe { get; set; } = ExistingProjectDetector.ProbeProjectFile;

        private CreateProjectResult CreateNewProjectLocked(
            string name,
            string description,
            string createdBy,
            string path,
            string teamLead,
            string defaultTerminal,
            string projectType,
            string currentVersion,
            out ActivityEvent activity)
        {
            activity = null;
            var project = new Project
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Name = name,
                Description = description,
                CreatedBy = createdBy,
                Path = path
            };

            // Persist-before-cache (write path): on a DB failure the project never enters the cache and we
            // return Success=false (pre-P5 this swallowed the failure and kept an unpersisted cache entry).
            // Rich columns get filled by the SaveRichProject UPSERT inside ProjectService.SaveProject below.
            try
            {
                InsertProjectInternal(project);
            }
            catch (Exception ex)
            {
                LogError($"CreateProject: failed to save project to database: {ex.Message}");
                return new CreateProjectResult { Success = false, Error = $"Failed to persist project: {ex.Message}" };
            }

            // Create or update .claude/project.json file (and SaveRichProject UPSERT).
            MultiTerminal.Models.Project fileProject = null;
            if (!string.IsNullOrEmpty(path) && ProjectService != null)
            {
                try
                {
                    fileProject = MultiTerminal.Models.Project.Create(name, path);
                    fileProject.Id = project.Id; // Use the same 8-char ID across DB and JSON.
                    fileProject.Description = description ?? "";
                    if (!string.IsNullOrEmpty(teamLead)) fileProject.TeamLead = teamLead;
                    if (!string.IsNullOrEmpty(defaultTerminal)) fileProject.DefaultTerminal = defaultTerminal;
                    if (!string.IsNullOrEmpty(projectType)) fileProject.ProjectType = projectType;
                    if (!string.IsNullOrEmpty(currentVersion)) fileProject.CurrentVersion = currentVersion;
                    if (!string.IsNullOrEmpty(createdBy)) fileProject.CreatedBy = createdBy;
                    ProjectService.SaveProject(fileProject);
                    LogInfo($"Created/updated project file at {path}/.claude/project.json");
                    _createdProjectFolders[project.Id] = fileProject.Path; // canonical (repo root for a worktree)
                }
                catch (Exception ex)
                {
                    // No half-made project (Run 2): a database row whose folder has no project.json would be
                    // a second identity for the folder the next time anyone writes one. The rollback removes
                    // the row and cache entry, and a project.json only if it parses with this create's id.
                    // A half-written file that does not parse is LEFT in place: the folder then reads as
                    // occupied (unreadable project.json), which is the safe direction. fileProject.Path is
                    // the folder SaveProject actually wrote (a worktree path becomes its repo root).
                    LogError($"CreateProject: writing {path}/.claude/project.json failed, rolling back {project.Id}: {ex.Message}");
                    string rollbackError = RollBackCreatedProject(project.Id, fileProject?.Path ?? path);
                    return new CreateProjectResult
                    {
                        Success = false,
                        Error = $"Failed to write .claude/project.json: {ex.Message}. The project was not created."
                            + (rollbackError == null ? "" : $" Rolling it back also failed: {rollbackError}"),
                    };
                }
            }

            activity = new ActivityEvent
            {
                Terminal = createdBy ?? "System",
                Type = "project",
                Action = "created",
                Content = $"Created project: {name}",
                RelatedId = project.Id
            };

            return new CreateProjectResult
            {
                Success = true,
                ProjectId = project.Id,
                CreatedFileProject = fileProject,
            };
        }

        /// <summary>
        /// The project already living at <paramref name="path"/>, if any (task 9f95ab0c): a
        /// .claude/project.json in the folder (its EXISTENCE, parsed or not), or a database row whose
        /// path is the same folder (full path, trailing separators ignored, case-insensitive). A worktree
        /// folder is checked as its repo root, because that is where
        /// <see cref="Services.ProjectService.SaveProject"/> would actually put the project (task 19d0d867).
        /// </summary>
        public ExistingProjectMatch FindExistingProjectAtPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return ExistingProjectMatch.None;

            string folder = WorktreeLayout.TryResolveStableProjectPath(path, null, out var stable) ? stable : path;

            // Occupancy is the file's existence, and "could not look" counts as occupied. LoadProject returns
            // null for a damaged, empty, id-less or locked file (Run 1), and File.Exists answers false on an
            // access error (Run 2); neither may read as "empty folder".
            var fileState = ProjectFileProbe(folder);
            MultiTerminal.Models.Project projectJson = null;
            if (fileState == ProjectFileState.Present)
            {
                try
                {
                    projectJson = ProjectService?.LoadProject(folder);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    LogError($"FindExistingProjectAtPath: reading project.json at '{folder}' failed: {ex.Message}");
                }
            }

            // The database, not the _projects cache, is read first: rows written behind the broker's back
            // (the start screen's SaveRichProject, the project settings form, migrations) reach the cache only
            // on restart.
            List<(string Id, string Name, string Path)> rows;
            try
            {
                rows = _projectDb.GetAllProjects().Select(p => (p.Id, p.Name, p.Path)).ToList();
            }
            catch (Exception ex)
            {
                LogError($"FindExistingProjectAtPath: database read failed, using the cache: {ex.Message}");
                rows = _projects.Values.Select(p => (p.Id, p.Name, p.Path)).ToList();
            }

            var match = ExistingProjectDetector.Detect(folder, fileState, projectJson, rows);
            if (match.Source == ExistingProjectSource.ProjectJson && match.ProjectId != null)
            {
                try { match.DeletedAt = _projectDb.GetDeletedAt(match.ProjectId); }
                catch (Exception ex) { LogError($"FindExistingProjectAtPath: reading deleted_projects failed: {ex.Message}"); }
            }

            return match;
        }

        /// <summary>
        /// Puts a project.json set aside by <see cref="SetAsideProjectFile"/> back, when a create after it
        /// failed. Never overwrites a project.json that exists again by then. Best-effort: logs and returns.
        /// </summary>
        private void RestoreSetAsideProjectFile(string folder, string kept)
        {
            try
            {
                string file = System.IO.Path.Combine(folder, ".claude", "project.json");
                if (!System.IO.File.Exists(file) && System.IO.File.Exists(kept))
                    System.IO.File.Move(kept, file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                LogError($"Could not put {kept} back as project.json after a failed create: {ex.Message}");
            }
        }

        /// <summary>
        /// Sets a folder's .claude/project.json aside as project.json.old (project.json.old2, ... when taken),
        /// so a new project can be created in the folder (GitHub #102, "Start a new project here"). Returns
        /// the backup's path. Throws when the file cannot be moved; nothing is created then.
        /// </summary>
        public static string SetAsideProjectFile(string folder)
        {
            string file = System.IO.Path.Combine(folder, ".claude", "project.json");
            string target = file + ".old";
            for (int n = 2; System.IO.File.Exists(target); n++)
                target = file + ".old" + n;
            System.IO.File.Move(file, target);
            return target;
        }

        /// <summary>
        /// Shared by the allowReuseExisting arm of <see cref="CreateProject"/> and
        /// <see cref="RegisterExistingProject"/>; the caller holds <see cref="_projectCreateLock"/>. Makes
        /// sure the broker and the database know the project already at the folder, under its own id,
        /// WITHOUT writing over any of its fields: a folder with only a project.json gets a database row
        /// copied from the file; a folder that already has a row is left exactly as it is. Refuses
        /// whenever the id and the folder do not belong together, so it can never register, open or hand
        /// a rename target that lives somewhere else.
        /// </summary>
        private CreateProjectResult AdoptExistingProjectLocked(ExistingProjectMatch existing, string createdBy, out ActivityEvent activity)
        {
            var adopted = AdoptExistingProjectCoreLocked(existing, createdBy, out activity);
            if (adopted != null && adopted.Success && !string.IsNullOrEmpty(existing?.ProjectId))
            {
                // Restored: it is no longer a deleted project (GitHub #102).
                try { _projectDb.ForgetDeletedProject(existing.ProjectId); }
                catch (Exception ex) { LogError($"Failed to forget the deletion of project {existing.ProjectId}: {ex.Message}"); }
            }

            return adopted;
        }

        private CreateProjectResult AdoptExistingProjectCoreLocked(ExistingProjectMatch existing, string createdBy, out ActivityEvent activity)
        {
            activity = null;
            string id = existing.ProjectId;

            CreateProjectResult Refuse(string error) => new CreateProjectResult
            {
                Success = false,
                FolderOccupied = true,
                ExistingProjectId = id,
                Error = error,
            };

            string problem = ExistingProjectDetector.DescribeProblem(existing);
            if (problem != null)
                return Refuse(problem);

            // Defence in depth for the cases Detect already reports: the id must be one of this folder's
            // rows when the folder has rows, and an existing row for the id must live at this folder.
            if (existing.DatabaseIds.Count > 0 && !existing.DatabaseIds.Contains(id, StringComparer.Ordinal))
                return Refuse(ExistingProjectDetector.DescribeIdConflict(id, existing.DatabaseIds));

            var rich = _projectDb.GetRichProject(id);
            Project cachedRow = null;
            bool registered = rich != null || _projects.TryGetValue(id, out cachedRow);
            string registeredPath = rich != null ? rich.Path : cachedRow?.Path;
            if (registered && !ExistingProjectDetector.PathsEqual(registeredPath, existing.ProjectPath))
                return Refuse($"Project {id} is registered at '{registeredPath}', not at '{existing.ProjectPath}'.");

            // A row written behind the broker's back (e.g. the start screen) is not cached until restart, and
            // UpdateProject (the Rename path) refuses ids it has not cached.
            if (rich != null && cachedRow == null)
                CacheProjectRowFromDb(id);

            var fileProject = existing.ProjectJson;
            if (fileProject != null && !string.Equals(fileProject.Id, id, StringComparison.Ordinal))
                fileProject = null;

            if (!registered)
            {
                if (fileProject == null)
                    return Refuse($"Project {id} at '{existing.ProjectPath}' could not be read.");

                var row = new Project
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(fileProject.Name) ? System.IO.Path.GetFileName(existing.ProjectPath) : fileProject.Name,
                    Description = fileProject.Description,
                    CreatedBy = string.IsNullOrEmpty(fileProject.CreatedBy) ? createdBy : fileProject.CreatedBy,
                    CreatedAt = fileProject.CreatedAt == default ? DateTime.UtcNow : fileProject.CreatedAt,
                    Path = existing.ProjectPath,
                };
                try
                {
                    InsertProjectInternal(row);
                    _projectDb.SaveRichProject(fileProject); // brand-new row: fills the rich columns from the file
                }
                catch (Exception ex)
                {
                    LogError($"AdoptExistingProject: failed to register {id}: {ex.Message}");
                    return new CreateProjectResult { Success = false, ExistingProjectId = id, Error = $"Failed to persist project: {ex.Message}" };
                }

                activity = new ActivityEvent
                {
                    Terminal = createdBy ?? "System",
                    Type = "project",
                    Action = "registered",
                    Content = $"Registered existing project: {row.Name}",
                    RelatedId = id
                };
                LogInfo($"Registered existing project at {existing.ProjectPath} (ID: {id}) without changing it");
                rich = _projectDb.GetRichProject(id);
            }

            return new CreateProjectResult
            {
                Success = true,
                ProjectId = id,
                ExistingProjectId = id,
                CreatedFileProject = rich ?? fileProject,
            };
        }

        /// <summary>
        /// Get a project by ID.
        /// Checks _projects cache first, then falls back to ProjectService.
        /// </summary>
        public GetProjectResult GetProject(string projectId)
        {
            // Count tasks for this project
            var taskCount = _taskService.GetTasks().Count(t => t.ProjectId == projectId);

            // Try _projects cache first
            if (_projects.TryGetValue(projectId, out var project))
            {
                return new GetProjectResult
                {
                    Success = true,
                    Project = new ProjectInfo
                    {
                        Id = project.Id,
                        Name = project.Name,
                        Description = project.Description,
                        CreatedBy = project.CreatedBy,
                        CreatedAt = project.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        UpdatedAt = project.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        TaskCount = taskCount
                    }
                };
            }

            // Fallback: check ProjectService registry
            if (ProjectService != null)
            {
                try
                {
                    var registryEntry = ProjectService.GetAllRegisteredProjects()
                        .FirstOrDefault(p => p.Id == projectId);

                    if (registryEntry != null)
                    {
                        return new GetProjectResult
                        {
                            Success = true,
                            Project = new ProjectInfo
                            {
                                Id = registryEntry.Id,
                                Name = registryEntry.Name,
                                Description = "",
                                CreatedBy = "ProjectService",
                                CreatedAt = registryEntry.LastOpenedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                                UpdatedAt = registryEntry.LastOpenedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                                TaskCount = taskCount
                            }
                        };
                    }
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"GetProject: ProjectService fallback failed: {ex.Message}");
                }
            }

            return new GetProjectResult { Success = false, Error = $"Project not found: {projectId}" };
        }

        /// <summary>
        /// List all projects with task counts.
        /// Reads from ProjectService (single source of truth) with fallback to _projects cache.
        /// </summary>
        public ProjectListResult ListProjects()
        {
            var taskCounts = _taskService.GetTasks()
                .Where(t => !string.IsNullOrEmpty(t.ProjectId))
                .GroupBy(t => t.ProjectId)
                .ToDictionary(g => g.Key, g => g.Count());

            List<ProjectInfo> projectInfos;

            // Use ProjectService as single source of truth if available
            if (ProjectService != null)
            {
                try
                {
                    var registryEntries = ProjectService.GetAllRegisteredProjects();
                    projectInfos = registryEntries
                        .OrderByDescending(p => p.LastOpenedAt)
                        .Select(p => new ProjectInfo
                        {
                            Id = p.Id,
                            Name = p.Name,
                            Description = "",
                            CreatedBy = "ProjectService",
                            CreatedAt = p.LastOpenedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                            UpdatedAt = p.LastOpenedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                            TaskCount = taskCounts.TryGetValue(p.Id, out var count) ? count : 0
                        })
                        .ToList();

                    return new ProjectListResult
                    {
                        Success = true,
                        Projects = projectInfos,
                        Count = projectInfos.Count
                    };
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"ListProjects: ProjectService failed, falling back to cache: {ex.Message}");
                }
            }

            // Fallback to _projects cache
            projectInfos = _projects.Values
                .OrderByDescending(p => p.CreatedAt)
                .Select(p => new ProjectInfo
                {
                    Id = p.Id,
                    Name = p.Name,
                    Description = p.Description,
                    CreatedBy = p.CreatedBy,
                    CreatedAt = p.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    UpdatedAt = p.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    TaskCount = taskCounts.TryGetValue(p.Id, out var count) ? count : 0
                })
                .ToList();

            return new ProjectListResult
            {
                Success = true,
                Projects = projectInfos,
                Count = projectInfos.Count
            };
        }

        /// <summary>
        /// Update a project's name and description.
        /// </summary>
        public UpdateProjectResult UpdateProject(string projectId, string name, string description, string updatedBy)
        {
            if (!_projects.TryGetValue(projectId, out var project))
            {
                return new UpdateProjectResult { Success = false, Error = $"Project not found: {projectId}" };
            }

            var previousName = project.Name;
            var newName = !string.IsNullOrWhiteSpace(name) ? name : previousName;

            // Write path: clone → mutate → persist → swap. On a persist failure the cache keeps the old
            // project (coherent) and we return Success=false instead of the pre-P5 swallow-and-succeed.
            try
            {
                MutateProjectInternal(projectId, p =>
                {
                    // Update only if values are provided.
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        p.Name = name;
                    }
                    if (description != null)
                    {
                        p.Description = description;
                    }
                    p.UpdatedAt = DateTime.UtcNow;
                });
            }
            catch (Exception ex)
            {
                LogError($"UpdateProject: persist failed for {projectId}: {ex.Message}");
                return new UpdateProjectResult { Success = false, Error = $"Failed to persist project update: {ex.Message}" };
            }

            // The folder's project.json carries the name and description too; a DB-only rename left the
            // two disagreeing (task 9f95ab0c — Alice had to hand-edit the file after restoring TestB).
            SyncProjectJsonNameAndDescription(projectId, name, description);

            BroadcastProjectUpdate();

            // Record activity for the feed
            RecordActivity(new ActivityEvent
            {
                Terminal = updatedBy ?? "System",
                Type = "project",
                Action = "updated",
                Content = previousName != newName
                    ? $"Renamed project: '{previousName}' -> '{newName}'"
                    : $"Updated project: {newName}",
                RelatedId = projectId
            });

            return new UpdateProjectResult { Success = true };
        }

        /// <summary>
        /// Canonical project-delete path. Every surface (REST DELETE /api/projects/{id}, the
        /// delete_project MCP tool, the Home card and Browse All trash, and the project settings
        /// form's Danger zone) routes here so a project is removed consistently:
        ///  - unregistered via <see cref="Services.ProjectService.UnregisterProject"/> — the only
        ///    removal that fires ProjectRemoved/RegistryChangedExternally (so CodeGraphWatcher drops
        ///    the root's FileSystemWatcher) AND deletes .claude/project.json when asked;
        ///  - its stale code-graph rows evicted via the gated <see cref="CodeGraphIndexCoordinator"/>;
        ///  - broadcast + recorded in the activity feed.
        /// The deletion is recorded in deleted_projects BEFORE the unregister, and the delete fails if it
        /// cannot be, so a leftover project.json is never re-adopted silently (GitHub #102).
        /// Tasks are kept unless <paramref name="deleteTasks"/> is set (the delete dialog asks; a kept
        /// task comes back with a restore). <paramref name="deleteLocalConfig"/> also removes the on-disk
        /// .claude/project.json (default false = unregister only).
        /// </summary>
        public DeleteProjectResult DeleteProject(string projectId, string deletedBy, bool deleteLocalConfig = false, bool deleteTasks = false)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return new DeleteProjectResult { Success = false, Error = "Project id is required" };

            // Existence + name resolution from the database (single source of truth post-G8), with a
            // fall back to the in-memory cache name for the activity-feed line.
            var rich = _projectDb.GetRichProject(projectId);
            _projects.TryRemove(projectId, out var cached);
            if (rich == null && cached == null)
                return new DeleteProjectResult { Success = false, Error = $"Project not found: {projectId}" };

            string projectName = rich?.Name ?? cached?.Name ?? projectId;

            // GitHub #102: remember the deletion FIRST, so there is no moment when the row is gone and the
            // tombstone is not there (auto-add on cd would re-adopt the leftover project.json then). If it
            // cannot be recorded, the project is not deleted (pipeline Run 1, Codex).
            try { _projectDb.RecordDeletedProject(projectId, projectName, rich?.Path ?? cached?.Path); }
            catch (Exception ex)
            {
                LogError($"Failed to record the deletion of project {projectId}: {ex.Message}");
                if (cached != null) _projects.TryAdd(projectId, cached);
                return new DeleteProjectResult { Success = false, Error = $"Failed to delete project: could not record the deletion ({ex.Message})" };
            }

            // Canonical unregister: DB delete + optional .claude/project.json + fires
            // ProjectRemoved/RegistryChangedExternally (CodeGraphWatcher reconciles and drops the
            // watcher). Falls back to a bare DB delete only if ProjectService isn't wired.
            // This is the AUTHORITATIVE step — if it throws, the project was not removed, so report
            // failure instead of a false success (and restore the optimistically-evicted cache entry
            // so callers don't see a phantom-deleted project that's still in the DB).
            try
            {
                if (ProjectService != null)
                {
                    foreach (var failure in ProjectService.UnregisterProject(projectId, deleteLocalConfig))
                        LogError($"Project {projectId} was deleted, but a listener of its removal failed: {failure.Message}");
                }
                else
                    _projectDb.DeleteProject(projectId);
            }
            catch (Exception ex)
            {
                // UnregisterProject deletes the row and THEN raises its events, so an exception does not mean
                // the project is still there (pipeline Run 2, Codex). Only a row that is still there undoes
                // the delete; a committed delete keeps its tombstone and carries on. Unknown keeps it too: a
                // tombstone beside a registered row changes nothing (auto-add and create check the row first).
                bool rowStillThere;
                try { rowStillThere = _projectDb.GetRichProject(projectId) != null; }
                catch (Exception checkEx)
                {
                    LogError($"Failed to delete project {projectId}: {ex.Message}; could not check its row: {checkEx.Message}");
                    if (cached != null) _projects.TryAdd(projectId, cached);
                    return new DeleteProjectResult { Success = false, Error = $"Failed to delete project: {ex.Message}" };
                }

                if (rowStillThere)
                {
                    LogError($"Failed to delete project {projectId}: {ex.Message}");
                    if (cached != null) _projects.TryAdd(projectId, cached);
                    try { _projectDb.ForgetDeletedProject(projectId); } // not deleted after all
                    catch (Exception forgetEx) { LogError($"Failed to forget the deletion of project {projectId}: {forgetEx.Message}"); }
                    return new DeleteProjectResult { Success = false, Error = $"Failed to delete project: {ex.Message}" };
                }

                LogError($"Project {projectId} was deleted, but a listener of its removal failed: {ex.Message}");
            }

            // The Owner chose in the delete dialog (GitHub #102): kept tasks come back with a restore.
            int tasksDeleted = 0;
            if (deleteTasks)
            {
                foreach (var task in GetTasks(projectId).ToList())
                {
                    if (DeleteTask(task.Id, deletedBy ?? "System").Success) tasksDeleted++;
                }
            }

            // Best-effort: evict the project's code-graph rows, serialized through the index gate so
            // it can't race a reindex. No-op if the project was never indexed.
            try { CodeGraphIndexCoordinator?.ClearProject(projectName); }
            catch (Exception ex) { LogError($"Failed to clear code graph for project {projectName}: {ex.Message}"); }

            BroadcastProjectUpdate();

            // Record activity for the feed
            RecordActivity(new ActivityEvent
            {
                Terminal = deletedBy ?? "System",
                Type = "project",
                Action = "deleted",
                Content = deleteTasks ? $"Deleted project: {projectName} and {tasksDeleted} of its tasks" : $"Deleted project: {projectName}",
                RelatedId = projectId
            });

            return new DeleteProjectResult { Success = true };
        }

        /// <summary>
        /// Get all projects (internal list for compatibility).
        /// Reads from ProjectService (single source of truth) with fallback to _projects cache.
        /// </summary>
        public List<Project> GetProjectsList()
        {
            // Use ProjectService as single source of truth if available
            if (ProjectService != null)
            {
                try
                {
                    var registryEntries = ProjectService.GetAllRegisteredProjects();
                    return registryEntries
                        .OrderByDescending(p => p.LastOpenedAt)
                        .Select(p => new Project
                        {
                            Id = p.Id,
                            Name = p.Name,
                            Description = "",
                            Path = p.Path,
                            CreatedBy = "ProjectService",
                            CreatedAt = p.LastOpenedAt,
                            UpdatedAt = p.LastOpenedAt
                        })
                        .ToList();
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"GetProjectsList: ProjectService failed, falling back to cache: {ex.Message}");
                }
            }

            // Fallback to _projects cache
            return _projects.Values.OrderByDescending(p => p.CreatedAt).ToList();
        }

        /// <summary>
        /// Get all projects with task counts.
        /// Reads from ProjectService (single source of truth) with fallback to _projects cache.
        /// </summary>
        public List<ProjectWithCount> GetProjects()
        {
            var taskCounts = _taskService.GetTasks()
                .GroupBy(t => t.ProjectId ?? "")
                .ToDictionary(g => g.Key, g => g.Count());

            // Use ProjectService as single source of truth if available
            if (ProjectService != null)
            {
                try
                {
                    var registryEntries = ProjectService.GetAllRegisteredProjects();
                    return registryEntries.Select(p => new ProjectWithCount
                    {
                        Id = p.Id,
                        Name = p.Name,
                        Description = "", // ProjectRegistryEntry doesn't have Description
                        TaskCount = taskCounts.TryGetValue(p.Id, out var count) ? count : 0
                    }).ToList();
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("MessageBroker", $"GetProjects: ProjectService failed, falling back to cache: {ex.Message}");
                }
            }

            // Fallback to _projects cache
            return _projects.Values.Select(p => new ProjectWithCount
            {
                Id = p.Id,
                Name = p.Name,
                Description = p.Description,
                TaskCount = taskCounts.TryGetValue(p.Id, out var count) ? count : 0
            }).ToList();
        }

        /// <summary>
        /// Broadcast project update to all listeners.
        /// </summary>
        private void BroadcastProjectUpdate()
        {
            var projects = GetProjectsList();
            RaiseSafe(ProjectsUpdated, projects);
        }

        /// <summary>
        /// Raises <see cref="ProjectsUpdated"/> for a project change written outside the broker: the project
        /// settings form saves through <c>ProjectSettingsService</c> (ticket e20e2ce0), which writes the
        /// project tables directly and then calls this so listeners refresh.
        /// </summary>
        public void NotifyProjectsChanged() => BroadcastProjectUpdate();

        /// <summary>
        /// The project settings form committed a new name and/or description to the project row itself
        /// (ticket e20e2ce0), inside its own transaction. This brings the broker's cached project, the folder's
        /// project.json and the activity feed in line with the STORED row. It writes nothing to the database,
        /// so it can never put back an older name than the row holds. Does not broadcast (the caller notifies
        /// once for the whole save). Returns false when the broker does not cache this project.
        /// The activity entry describes what THIS save did (<paramref name="committedName"/>, null when it
        /// changed only the description), not what the row holds when read: a rename that landed elsewhere
        /// in between is adopted into the cache but not attributed to the settings form.
        /// </summary>
        public bool AdoptProjectNameFromDatabase(string projectId, string previousName, string committedName, string updatedBy)
        {
            if (string.IsNullOrWhiteSpace(projectId) || !_projects.ContainsKey(projectId))
                return false;

            RecacheProjectRowFromDb(projectId);
            if (!_projects.TryGetValue(projectId, out var stored))
                return false;

            SyncProjectJsonNameAndDescription(projectId, stored.Name, stored.Description ?? string.Empty);
            RecordActivity(new ActivityEvent
            {
                Terminal = updatedBy ?? "System",
                Type = "project",
                Action = "updated",
                Content = committedName != null && !string.Equals(previousName, committedName, StringComparison.Ordinal)
                    ? $"Renamed project: '{previousName}' -> '{committedName}'"
                    : $"Updated project: {committedName ?? previousName}",
                RelatedId = projectId
            });
            return true;
        }

        // Project write path (P5 / 1df2a534) — same ordering rule as the task write path: clone → mutate
        // the clone → persist → swap into the cache ONLY on persist success, so a DB failure never leaves
        // the _projects cache ahead of the DB. Neither helper broadcasts (the caller decides). See the
        // MutateTaskInternal ORDERING RULE comment for the full rationale.
        private Project MutateProjectInternal(string projectId, Action<Project> mutate)
        {
            if (!_projects.TryGetValue(projectId, out var current))
            {
                return null;
            }

            var updated = current.Clone();
            mutate(updated);
            _projectDb.SaveProject(updated);   // persist FIRST — if this throws, the cache stays coherent
            _projects[projectId] = updated;    // swap into cache only after the DB write succeeded
            return updated;
        }

        // Best-effort: the database row is the record, so a file write failure is logged, not returned.
        private void SyncProjectJsonNameAndDescription(string projectId, string name, string description)
        {
            if (ProjectService == null || (string.IsNullOrWhiteSpace(name) && description == null))
                return;
            if (!_projects.TryGetValue(projectId, out var cached) || string.IsNullOrEmpty(cached.Path))
                return;

            try
            {
                if (!ProjectService.UpdateProjectJsonNameAndDescription(cached.Path, projectId, name, description))
                    LogInfo($"UpdateProject: no project.json for {projectId} at '{cached.Path}' (absent or another id); renamed in the database only");
            }
            catch (Exception ex)
            {
                LogError($"UpdateProject: project.json sync failed for {projectId} at '{cached.Path}': {ex.Message}");
            }
        }

        // Write-path helper: undoes a create, ID-bound. Removes the row and cache entry with this id, and the
        // folder's project.json only when it parses with this id (a file with another id, or one that does not
        // parse, is left in place: the folder then reads as occupied, the safe direction). Called with the
        // create lock held. Returns null on success, else what could not be removed.
        private string RollBackCreatedProject(string projectId, string path)
        {
            var failures = new List<string>();
            try
            {
                if (TestHookDeleteProjectRow != null)
                    TestHookDeleteProjectRow(projectId);
                else
                    _projectDb.DeleteProject(projectId);
                if (_projectDb.GetRichProject(projectId) != null)
                    throw new InvalidOperationException("the row is still there after the delete");
                _projects.TryRemove(projectId, out _);
            }
            catch (Exception ex)
            {
                // The row is the record. With it still present, removing project.json would leave a row
                // whose folder no longer names it, so the file is left alone (Run 4 ordering).
                LogError($"Project create rollback: removing row {projectId} failed: {ex.Message}");
                return $"database row {projectId}: {ex.Message}";
            }

            string jsonError = DeleteProjectJsonIfOwned(projectId, path);
            if (jsonError != null)
                failures.Add(jsonError);

            return failures.Count == 0 ? null : string.Join("; ", failures);
        }

        // Deletes <path>/.claude/project.json only when it parses with this id (a file with another id, or one
        // that does not parse, is left: the folder then reads as occupied). Null on success or nothing to do.
        private string DeleteProjectJsonIfOwned(string projectId, string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            try
            {
                string json = System.IO.Path.Combine(path, ".claude", "project.json");
                // CA3003: the create's own folder (from the create, the row it wrote, or the dialog that made it).
#pragma warning disable CA3003
                if (File.Exists(json) && ProjectService?.LoadProject(path)?.Id == projectId)
                    File.Delete(json);
#pragma warning restore CA3003
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                LogError($"Project create rollback: removing {path}/.claude/project.json failed: {ex.Message}");
                return $"{path}\\.claude\\project.json: {ex.Message}";
            }
        }

        // Named census bypass: seeds ONE row FROM the database into the cache (the single-row form of
        // LoadPersistedProjects). Not a mutation.
        private void CacheProjectRowFromDb(string projectId)
        {
            var row = _projectDb.GetAllProjects().FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
            if (row != null)
                _projects.TryAdd(row.Id, row);
        }

        // Named census bypass (ticket e20e2ce0): REPLACES one cached row with the database row, for a change the
        // project settings form committed itself. Seeds FROM the database, like CacheProjectRowFromDb; not a
        // mutation. A row that no longer exists leaves the cache as it was.
        private void RecacheProjectRowFromDb(string projectId)
        {
            var row = _projectDb.GetAllProjects().FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
            if (row != null)
                _projects[row.Id] = row;
        }

        /// <summary>
        /// After Move Project (ticket 6f879683) rewrote the project's row itself: re-reads the row into the
        /// cache and tells every listener the projects changed. Seeds FROM the database; not a mutation.
        /// </summary>
        public void RefreshProjectAfterRelocation(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId)) return;
            RecacheProjectRowFromDb(projectId);
            NotifyProjectsChanged();
        }

        private Project InsertProjectInternal(Project project)
        {
            _projectDb.SaveProject(project);   // persist FIRST
            _projects[project.Id] = project;   // add to cache only after the DB write succeeded
            return project;
        }

        #endregion

        #region Profile Methods

        // Team-member profile cache + CRUD + write path were extracted to ProfileService (ticket 86f3fd21,
        // second broker region). The broker keeps the full public profile surface below as one-line
        // delegations — controllers/panels are untouched. The terminal-registration region reaches the
        // relocated cache through _profileService's read accessors (TryGetProfile/ContainsProfile) plus its
        // public write path (MutateProfile/InsertProfile) — persist-first since e1643ccc, no cache-only bypass.
        public CreateProfileResult CreateProfile(string id, string displayName, string avatarUrl, string role, string bio, List<string> skills, List<string> interests, List<string> projectIds = null, string agentInstructions = null, string preferredModel = null, bool? isTeamLead = null)
            => _profileService.CreateProfile(id, displayName, avatarUrl, role, bio, skills, interests, projectIds, agentInstructions, preferredModel, isTeamLead);

        public UpdateProfileResult UpdateProfile(string id, string displayName, string avatarUrl, string role, string bio, List<string> skills, List<string> interests, List<string> projectIds = null, string agentInstructions = null, string preferredModel = null, bool? isTeamLead = null)
            => _profileService.UpdateProfile(id, displayName, avatarUrl, role, bio, skills, interests, projectIds, agentInstructions, preferredModel, isTeamLead);

        public GetProfileResult GetProfile(string id) => _profileService.GetProfile(id);

        public ListProfilesResult ListProfiles() => _profileService.ListProfiles();

        public DeleteProfileResult DeleteProfile(string id) => _profileService.DeleteProfile(id);

        public SetProfileStatusResult SetProfileOnline(string id) => _profileService.SetProfileOnline(id);

        public SetProfileStatusResult SetProfileOffline(string id) => _profileService.SetProfileOffline(id);

        #endregion

        #region Native Helper Sessions

        /// <summary>
        /// Track a native helper spawn (called when spawning via Task tool).
        /// </summary>
        public SpawnHelperResult TrackHelperSpawn(string taskId, string prompt, string spawnedBy)
        {
            var session = new HelperSession
            {
                TaskId = taskId,
                Prompt = prompt,
                SpawnedBy = spawnedBy,
                SpawnedAt = DateTime.UtcNow,
                Status = "spawning"
            };

            // Save to database
            try
            {
                _taskDb.SaveHelperSession(session);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to save helper session: {ex.Message}");
                return new SpawnHelperResult
                {
                    Success = false,
                    Error = $"Database error: {ex.Message}"
                };
            }

            // Broadcast helper spawn event (for UI updates)
            BroadcastHelperUpdate(session);

            // Record activity
            RecordActivity(new ActivityEvent
            {
                Type = "helper",
                Action = "spawned",
                Terminal = spawnedBy,
                Content = $"Spawned helper: {prompt.Substring(0, Math.Min(50, prompt.Length))}...",
                Timestamp = DateTime.UtcNow
            });

            return new SpawnHelperResult
            {
                Success = true,
                HelperId = session.Id
            };
        }

        /// <summary>
        /// Update helper session status (lifecycle transitions).
        /// </summary>
        public UpdateHelperStatusResult UpdateHelperStatus(string helperId, string status)
        {
            // Validate status
            var validStatuses = new[] { "spawning", "working", "completed", "failed" };
            if (!validStatuses.Contains(status))
            {
                return new UpdateHelperStatusResult
                {
                    Success = false,
                    Error = $"Invalid status. Must be one of: {string.Join(", ", validStatuses)}"
                };
            }

            // Get existing session
            HelperSession session;
            try
            {
                session = _taskDb.GetHelperSession(helperId);
                if (session == null)
                {
                    return new UpdateHelperStatusResult
                    {
                        Success = false,
                        Error = $"Helper not found: {helperId}"
                    };
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to get helper session: {ex.Message}");
                return new UpdateHelperStatusResult
                {
                    Success = false,
                    Error = $"Database error: {ex.Message}"
                };
            }

            // Update status
            DateTime? completedAt = null;
            if (status == "completed" || status == "failed")
            {
                completedAt = DateTime.UtcNow;
            }

            try
            {
                _taskDb.UpdateHelperStatus(helperId, status, completedAt);
                session.Status = status;
                session.CompletedAt = completedAt;
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to update helper status: {ex.Message}");
                return new UpdateHelperStatusResult
                {
                    Success = false,
                    Error = $"Database error: {ex.Message}"
                };
            }

            // Broadcast helper update (for UI lifecycle visualization)
            BroadcastHelperUpdate(session);

            // Record activity if completed/failed
            if (status == "completed" || status == "failed")
            {
                RecordActivity(new ActivityEvent
                {
                    Type = "helper",
                    Action = status,
                    Terminal = session.SpawnedBy,
                    Content = $"Helper {status}: {session.Prompt.Substring(0, Math.Min(50, session.Prompt.Length))}...",
                    Timestamp = DateTime.UtcNow
                });
            }

            return new UpdateHelperStatusResult
            {
                Success = true
            };
        }

        /// <summary>
        /// Log a message from a helper session.
        /// </summary>
        public LogHelperMessageResult LogHelperMessage(string helperId, string message)
        {
            var helperMessage = new HelperMessage
            {
                HelperId = helperId,
                Message = message,
                Timestamp = DateTime.UtcNow
            };

            try
            {
                _taskDb.SaveHelperMessage(helperMessage);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to save helper message: {ex.Message}");
                return new LogHelperMessageResult
                {
                    Success = false,
                    Error = $"Database error: {ex.Message}"
                };
            }

            // Broadcast helper message (for chat panel display)
            RaiseSafe(HelperMessageLogged, helperMessage);

            return new LogHelperMessageResult
            {
                Success = true,
                MessageId = helperMessage.Id
            };
        }

        /// <summary>
        /// Get all active helper sessions (spawning or working).
        /// </summary>
        public GetActiveHelpersResult GetActiveHelpers()
        {
            try
            {
                var sessions = _taskDb.GetActiveHelperSessions();
                return new GetActiveHelpersResult
                {
                    Success = true,
                    Helpers = sessions
                };
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to get active helpers: {ex.Message}");
                return new GetActiveHelpersResult
                {
                    Success = false,
                    Error = $"Database error: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Broadcast helper session update (for UI updates).
        /// </summary>
        private void BroadcastHelperUpdate(HelperSession session)
        {
            RaiseSafe(HelperSessionUpdated, session);
        }

        #endregion

        #region Office Agent Animation

        /// <summary>
        /// Notify that an agent has been spawned (for Office Panel walk-in animation).
        /// Agents are not registered terminals - they are lightweight entries for visual display only.
        /// </summary>
        public OfficeAgentResult NotifyAgentSpawned(string name, string spawnedBy)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new OfficeAgentResult { Success = false, Error = "Agent name is required" };

            // Deduplicate: if name already in use, append #2, #3, etc.
            string uniqueName = name;
            int suffix = 2;
            while (_officeAgents.ContainsKey(uniqueName))
            {
                uniqueName = $"{name} #{suffix}";
                suffix++;
            }

            var agent = new OfficeAgentInfo
            {
                Name = uniqueName,
                SpawnedBy = spawnedBy,
                SpawnedAt = DateTime.UtcNow,
                Status = "working"
            };

            _officeAgents[uniqueName] = agent;
            DebugLogService?.Info("MessageBroker", $"Office agent spawned: {uniqueName} (by {spawnedBy})");

            RaiseSafe(OfficeAgentSpawned, agent);

            return new OfficeAgentResult { Success = true, AgentName = uniqueName };
        }

        /// <summary>
        /// Notify that an agent has departed (for Office Panel exit animation).
        /// </summary>
        public OfficeAgentResult NotifyAgentDeparted(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new OfficeAgentResult { Success = false, Error = "Agent name is required" };

            // Try exact match first
            if (_officeAgents.TryRemove(name, out var agent))
            {
                agent.Status = "completed";
                DebugLogService?.Info("MessageBroker", $"Office agent departed: {name}");
                RaiseSafe(OfficeAgentDeparted, agent);
                return new OfficeAgentResult { Success = true, AgentName = name };
            }

            // Fuzzy match: find most recently spawned agent with matching base name
            var match = _officeAgents
                .Where(kv => kv.Key == name || kv.Key.StartsWith(name + " #"))
                .OrderByDescending(kv => kv.Value.SpawnedAt)
                .FirstOrDefault();

            if (match.Key != null && _officeAgents.TryRemove(match.Key, out var matchedAgent))
            {
                matchedAgent.Status = "completed";
                DebugLogService?.Info("MessageBroker", $"Office agent departed: {match.Key} (fuzzy match from {name})");
                RaiseSafe(OfficeAgentDeparted, matchedAgent);
                return new OfficeAgentResult { Success = true, AgentName = match.Key };
            }

            return new OfficeAgentResult { Success = false, Error = $"Agent not found: {name}" };
        }

        /// <summary>
        /// Get all currently active office agents.
        /// </summary>
        public List<OfficeAgentInfo> GetOfficeAgents()
        {
            return _officeAgents.Values.ToList();
        }

        /// <summary>
        /// Remove all office agents that have been active longer than the specified duration.
        /// Used to clean up ghost agents from interrupted/cancelled subagents.
        /// </summary>
        public List<OfficeAgentInfo> CleanupStaleOfficeAgents(int olderThanMinutes = 30)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-olderThanMinutes);
            var staleAgents = _officeAgents.Values
                .Where(a => a.SpawnedAt < cutoff)
                .ToList();

            foreach (var agent in staleAgents)
            {
                NotifyAgentDeparted(agent.Name);
            }

            if (staleAgents.Count > 0)
            {
                DebugLogService?.Warning("MessageBroker", $"Cleaned up {staleAgents.Count} stale office agent(s)");
            }

            return staleAgents;
        }

        /// <summary>
        /// Remove all office agents immediately (force cleanup).
        /// </summary>
        public List<OfficeAgentInfo> ClearAllOfficeAgents()
        {
            var allAgents = _officeAgents.Values.ToList();

            foreach (var agent in allAgents)
            {
                NotifyAgentDeparted(agent.Name);
            }

            if (allAgents.Count > 0)
            {
                DebugLogService?.Info("MessageBroker", $"Force-cleared {allAgents.Count} office agent(s)");
            }

            return allAgents;
        }

        #endregion

        #region Activity Recording

        /// <summary>
        /// Record an activity event for the Activity Panel feed.
        /// Also persists to the activity_feed table for the dashboard.
        /// Returns <c>true</c> when the event was durably handled (already-persisted, or the
        /// feed write succeeded) and <c>false</c> when it was NOT durably stored — either the
        /// write threw, or the feed service isn't wired yet (e.g. the janitor's first sweep can
        /// fire before the REST host finishes DI). Callers that dedup on delivery (e.g. the
        /// worktree janitor) use this so a not-yet-stored line isn't remembered as delivered —
        /// most callers ignore the return, preserving the previous fire-and-forget behavior.
        /// </summary>
        public bool RecordActivity(ActivityEvent activity, bool alreadyPersisted = false)
        {
            DebugLogService?.Trace("MessageBroker", $"Recording activity: {activity.Type}/{activity.Action} - {activity.Content}");

            // Auto-resolve project_id from task cache if not set explicitly
            if (string.IsNullOrEmpty(activity.ProjectId) && !string.IsNullOrEmpty(activity.RelatedId))
            {
                var task = GetTask(activity.RelatedId);
                if (task != null && !string.IsNullOrEmpty(task.ProjectId))
                    activity.ProjectId = task.ProjectId;
            }

            RaiseSafe(ActivityRecorded, activity);

            // Persist to activity_feed table for dashboard (skip if caller already persisted, e.g. RecordBuildActivity)
            bool persisted = true;
            if (!alreadyPersisted)
            {
                var feed = ActivityFeedService;
                if (feed == null)
                {
                    // Feed service not wired yet (the janitor's first sweep can fire before the
                    // REST host finishes DI). Report NOT delivered so delivery-aware callers retry
                    // once it's available, instead of remembering a key that was never stored.
                    persisted = false;
                }
                else
                {
                    try
                    {
                        var activityType = $"{activity.Type}_{activity.Action}";
                        feed.RecordGeneralActivity(activityType, activity.Terminal, activity.Content,
                            projectId: activity.ProjectId);
                    }
                    catch
                    {
                        // Don't let feed persistence failures break the main flow — but report the
                        // failure so delivery-aware callers can retry rather than dedup a lost write.
                        persisted = false;
                    }
                }
            }

            return persisted;
        }

        /// <summary>
        /// Record a build activity (can be called by external code after builds).
        /// Records to both the new activity_feed table and the legacy event system.
        /// </summary>
        public void RecordBuildActivity(string terminal, bool success, string projectName, string details = null)
        {
            var eventType = success ? "BUILD_SUCCEEDED" : "BUILD_FAILED";
            var summary = success ? $"Build succeeded: {projectName}" : $"Build failed: {projectName}";

            // Record to new activity_feed table
            ActivityFeedService?.RecordBuildEvent(projectName, eventType, terminal, summary, details);

            // Keep legacy event for backwards compatibility (alreadyPersisted: true to avoid double-write)
            RecordActivity(new ActivityEvent
            {
                Terminal = terminal,
                Type = "build",
                Action = success ? "completed" : "failed",
                Content = summary,
                Details = details
            }, alreadyPersisted: true);
        }

        /// <summary>
        /// Record when a build starts (for activity feed tracking).
        /// </summary>
        public void RecordBuildStart(string terminal, string projectName)
        {
            var summary = $"Build started: {projectName}";

            // Record to activity_feed table only (no legacy event for start)
            ActivityFeedService?.RecordBuildEvent(projectName, "BUILD_STARTED", terminal, summary);
        }

        #endregion

        #region Team Agent Message Bridge

        /// <summary>
        /// Record a message sent between native Team Agents for display in ChatPanel.
        /// This does NOT attempt delivery — the message was already delivered natively
        /// between team agents via Claude Code's built-in SendMessage. This method
        /// only adds it to history and fires the MessageSent event for UI display.
        /// </summary>
        public void RecordTeamMessage(string sender, string recipient, string content, string teamName = null)
        {
            var message = new Message
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                From = sender,
                To = recipient,
                Content = content,
                Timestamp = DateTime.UtcNow,
                Delivered = true
            };

            // Add to message history for ChatPanel
            lock (_historyLock)
            {
                _messageHistory.Add(message);
                while (_messageHistory.Count > MaxHistorySize)
                    _messageHistory.RemoveAt(0);
            }

            LogInfo($"TEAM MSG [{teamName ?? "?"}] {sender} → {recipient}: {Preview(content, 50)}...");
            RaiseSafe(MessageSent, message);
        }

        #endregion

        #region Critical Section

        /// <summary>
        /// Set or clear a terminal's critical section status.
        /// Critical sections prevent task interruptions during sensitive operations.
        /// </summary>
        /// <param name="terminalName">The terminal name.</param>
        /// <param name="enter">True to enter critical section, false to exit.</param>
        /// <param name="expiresAt">When the critical section should automatically expire (null for immediate exit).</param>
        public void SetCriticalSection(string terminalName, bool enter, DateTime? expiresAt)
        {
            // Get or create terminal activity record
            var activity = _taskDb.GetTerminalActivity(terminalName) ?? new MCPServer.Models.TerminalActivity
            {
                Terminal = terminalName,
                Status = "working"
            };

            if (enter)
            {
                activity.InCriticalSection = true;
                activity.CriticalSectionTimeout = expiresAt;
                activity.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                activity.InCriticalSection = false;
                activity.CriticalSectionTimeout = null;
                activity.UpdatedAt = DateTime.UtcNow;
            }

            _taskDb.SaveTerminalActivity(activity);

            DebugLogService?.Trace("MessageBroker", $"{terminalName} {(enter ? "entered" : "exited")} critical section" +
                (expiresAt.HasValue ? $" (expires {expiresAt.Value:HH:mm:ss})" : ""));
        }

        #endregion

        #region Plan Methods

        /// <summary>
        /// Broadcast a plan update notification to all terminals.
        /// </summary>
        public async Task BroadcastPlanUpdate(string planId, string updateType, string details = null, string triggeredBy = null)
        {
            var args = new PlanUpdateEventArgs
            {
                PlanId = planId,
                UpdateType = updateType,
                Details = details,
                TriggeredBy = triggeredBy
            };

            RaiseSafe(PlanUpdated, args);

            // Record activity for the feed
            RecordActivity(new ActivityEvent
            {
                Terminal = triggeredBy ?? "System",
                Type = "plan",
                Action = updateType.ToLowerInvariant(),
                Content = string.IsNullOrEmpty(details) ? $"Plan: {updateType}" : $"{updateType}: {details}",
                RelatedId = planId
            });

            // Also broadcast as a system message so terminals are notified
            var message = $"[PLAN UPDATE] {updateType}";
            if (!string.IsNullOrEmpty(details))
                message += $": {details}";

            await BroadcastSystemMessage(message);
        }

        #endregion

        #region User Inbox

        /// <summary>
        /// Create an inbox notification and persist it.
        /// </summary>
        public CreateInboxMessageResult CreateInboxNotification(
            string userId,
            string taskId,
            string taskTitle,
            int? checklistItemIndex,
            string checklistItemName,
            string type,
            string summary,
            string createdBy)
        {
            var message = new InboxMessage
            {
                UserId = userId,
                TaskId = taskId,
                TaskTitle = taskTitle,
                ChecklistItemIndex = checklistItemIndex,
                ChecklistItemName = checklistItemName,
                Type = type,
                Summary = summary,
                CreatedBy = createdBy
            };

            try
            {
                _taskDb.SaveInboxMessage(message);

                // Raise event for UI updates
                RaiseSafe(InboxUpdated, new InboxUpdatedEventArgs
                {
                    UserId = userId,
                    Message = message,
                    UnreadCount = _taskDb.GetInboxUnreadCount(userId)
                });

                DebugLogService?.Info("MessageBroker", $"Inbox notification created: {type} for {userId} on task {taskId}");

                return new CreateInboxMessageResult { Success = true, MessageId = message.Id };
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("MessageBroker", $"Failed to create inbox notification: {ex.Message}");
                return new CreateInboxMessageResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Get inbox messages for a user.
        /// </summary>
        public GetInboxResult GetInbox(string userId, bool unreadOnly = false, int limit = 50)
        {
            try
            {
                var messages = _taskDb.GetInboxMessages(userId, unreadOnly, limit);
                var unreadCount = _taskDb.GetInboxUnreadCount(userId);

                // TotalCount is the size of the INBOX, not of this page. It used to be
                // `messages.Count`, which made it a synonym for "rows returned" and left callers
                // with no way to tell a complete list from a capped one — the panel's
                // "showing N of M" line compared M against N and got two copies of the same
                // number, so it never fired. UnreadCount was always a real COUNT; this makes the
                // two fields mean the same KIND of thing.
                var totalCount = _taskDb.GetInboxTotalCount(userId);

                return new GetInboxResult
                {
                    Success = true,
                    Messages = messages,
                    UnreadCount = unreadCount,
                    TotalCount = totalCount
                };
            }
            catch (Exception ex)
            {
                return new GetInboxResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Mark an inbox message as read.
        /// </summary>
        public MarkInboxReadResult MarkInboxRead(string messageId)
        {
            try
            {
                var message = _taskDb.GetInboxMessage(messageId);
                if (message == null)
                    return new MarkInboxReadResult { Success = false, Error = $"Message not found: {messageId}" };

                _taskDb.MarkInboxRead(messageId);

                // Raise event for UI updates
                RaiseSafe(InboxUpdated, new InboxUpdatedEventArgs
                {
                    UserId = message.UserId,
                    Message = message,
                    UnreadCount = _taskDb.GetInboxUnreadCount(message.UserId)
                });

                return new MarkInboxReadResult { Success = true };
            }
            catch (Exception ex)
            {
                return new MarkInboxReadResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Mark all inbox messages as read for a user.
        /// </summary>
        public MarkInboxReadResult MarkAllInboxRead(string userId)
        {
            try
            {
                var count = _taskDb.MarkAllInboxRead(userId);

                RaiseSafe(InboxUpdated, new InboxUpdatedEventArgs
                {
                    UserId = userId,
                    Message = null,
                    UnreadCount = 0
                });

                return new MarkInboxReadResult { Success = true };
            }
            catch (Exception ex)
            {
                return new MarkInboxReadResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Reply to an inbox message.
        /// </summary>
        public ReplyToInboxResult ReplyToInbox(string messageId, string replyText)
        {
            try
            {
                var message = _taskDb.GetInboxMessage(messageId);
                if (message == null)
                    return new ReplyToInboxResult { Success = false, Error = $"Message not found: {messageId}" };

                _taskDb.ReplyToInboxMessage(messageId, replyText);

                RaiseSafe(InboxUpdated, new InboxUpdatedEventArgs
                {
                    UserId = message.UserId,
                    Message = message,
                    UnreadCount = _taskDb.GetInboxUnreadCount(message.UserId)
                });

                return new ReplyToInboxResult { Success = true };
            }
            catch (Exception ex)
            {
                return new ReplyToInboxResult { Success = false, Error = ex.Message };
            }
        }

        #endregion

        #region Terminal Input Injection

        /// <summary>
        /// Request that MT type <paramref name="text"/> into the live terminal owned by
        /// <paramref name="agentName"/>. Raises <see cref="TerminalInjectRequested"/>, which
        /// MainForm handles by resolving the agent to its TerminalDocument and injecting on the
        /// UI thread. Used by the SessionStart(<c>source=clear</c>) hook to type "initializing..."
        /// after /clear so the cleared session gets a turn and runs /multiterminal:session-start
        /// (task be599e08). Best-effort: the event is raised synchronously, but delivery/injection
        /// is the subscriber's responsibility — a missing terminal is a no-op, not an error here.
        /// </summary>
        public (bool success, string error) RequestTerminalInject(string agentName, string sessionId, string text, string kind = "clear-trigger", bool continueAfterCompact = false, string continueAfterClear = null)
        {
            if (string.IsNullOrWhiteSpace(agentName))
                return (false, "agentName is required");
            if (string.IsNullOrEmpty(text))
                return (false, "text is required");

            RaiseSafe(TerminalInjectRequested, new TerminalInjectEventArgs
            {
                AgentName = agentName,
                SessionId = sessionId,
                Text = text,
                Kind = string.IsNullOrEmpty(kind) ? "clear-trigger" : kind,
                ContinueAfterCompact = continueAfterCompact,
                ContinueAfterClear = continueAfterClear
            });

            return (true, null);
        }

        /// <summary>
        /// The plugin's PreCompact hook reports that a compaction is starting in <paramref name="agentName"/>'s
        /// pane <paramref name="docId"/>, with Claude Code's <paramref name="trigger"/> ("manual" or "auto")
        /// (ticket c0ebcfd4). SessionStart(compact) does not say which, and only a manual compaction may
        /// claim the pane's armed continue request. Raises <see cref="TerminalInjectRequested"/> with Kind
        /// <c>"compact-starting"</c> and the trigger in <see cref="TerminalInjectEventArgs.Text"/>.
        /// </summary>
        public (bool success, string error) RequestCompactStarting(string agentName, string docId, string trigger)
        {
            if (string.IsNullOrWhiteSpace(agentName))
                return (false, "agentName is required");
            if (string.IsNullOrWhiteSpace(docId))
                return (false, "docId is required");
            if (!string.Equals(trigger, "manual", StringComparison.Ordinal) && !string.Equals(trigger, "auto", StringComparison.Ordinal))
                return (false, "trigger must be 'manual' or 'auto'");

            RaiseSafe(TerminalInjectRequested, new TerminalInjectEventArgs
            {
                AgentName = agentName,
                DocId = docId,
                Text = trigger,
                Kind = "compact-starting"
            });

            return (true, null);
        }

        /// <summary>
        /// The plugin's SessionStart(compact) hook reports that <paramref name="agentName"/>'s pane
        /// <paramref name="docId"/> finished compacting (ticket c0ebcfd4). Raises
        /// <see cref="TerminalInjectRequested"/> with Kind <c>"compact-continue"</c>; MainForm types a
        /// continue prompt only if that exact pane armed one when it submitted an agent-requested
        /// <c>/compact</c>, so a compaction nobody asked MT to follow up is a no-op.
        /// </summary>
        public (bool success, string error) RequestCompactContinue(string agentName, string sessionId, string docId)
        {
            if (string.IsNullOrWhiteSpace(agentName))
                return (false, "agentName is required");
            if (string.IsNullOrWhiteSpace(docId))
                return (false, "docId is required");

            RaiseSafe(TerminalInjectRequested, new TerminalInjectEventArgs
            {
                AgentName = agentName,
                SessionId = sessionId,
                DocId = docId,
                Kind = "compact-continue"
            });

            return (true, null);
        }

        #endregion

        #region Browser Tabs

        /// <summary>
        /// Open a new browser tab in a terminal's HUD area.
        /// </summary>
        public (bool success, string tabId, string error) OpenBrowserTab(string terminalId, string title, string url, string htmlContent)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tabId = Guid.NewGuid().ToString("N").Substring(0, 8);

            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "open",
                TerminalId = terminalId,
                TabId = tabId,
                Title = title,
                Url = url,
                HtmlContent = htmlContent
            });

            return (true, tabId, null);
        }

        /// <summary>
        /// Update an existing browser tab's content or URL.
        /// </summary>
        public (bool success, string error) SetBrowserContent(string terminalId, string tabId, string title, string url, string htmlContent)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, $"Terminal not found: {terminalId}");

            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "update",
                TerminalId = terminalId,
                TabId = tabId,
                Title = title,
                Url = url,
                HtmlContent = htmlContent
            });

            return (true, null);
        }

        /// <summary>
        /// Close a browser tab in a terminal's HUD area.
        /// </summary>
        public (bool success, string error) CloseBrowserTab(string terminalId, string tabId)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, $"Terminal not found: {terminalId}");

            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "close",
                TerminalId = terminalId,
                TabId = tabId
            });

            return (true, null);
        }

        /// <summary>
        /// Execute a JavaScript snippet in a browser tab and return the result.
        /// </summary>
        public async Task<(bool success, string result, string error)> ExecuteBrowserScript(string terminalId, string tabId, string script)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "execute_script",
                TerminalId = terminalId,
                TabId = tabId,
                Script = script,
                ResultTcs = tcs
            });

            try
            {
                var result = await tcs.Task.ConfigureAwait(false);
                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>
        /// Get captured console logs from a browser tab.
        /// </summary>
        public async Task<(bool success, string result, string error)> GetBrowserConsoleLogs(string terminalId, string tabId, int? limit)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "get_console_logs",
                TerminalId = terminalId,
                TabId = tabId,
                Limit = limit,
                ResultTcs = tcs
            });

            try
            {
                var result = await tcs.Task.ConfigureAwait(false);
                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>
        /// Get content of a DOM element in a browser tab.
        /// </summary>
        public async Task<(bool success, string result, string error)> GetBrowserElementContent(string terminalId, string tabId, string selector, string property)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "get_element_content",
                TerminalId = terminalId,
                TabId = tabId,
                Selector = selector,
                Property = property ?? "textContent",
                ResultTcs = tcs
            });

            try
            {
                var result = await tcs.Task.ConfigureAwait(false);
                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>
        /// Capture a PNG screenshot of a browser tab's content.
        /// </summary>
        public async Task<(bool success, string result, string error)> CaptureBrowserScreenshot(string terminalId, string tabId)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "capture_screenshot",
                TerminalId = terminalId,
                TabId = tabId,
                ResultTcs = tcs
            });

            try
            {
                var result = await tcs.Task.ConfigureAwait(false);
                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        /// <summary>
        /// Post a JSON message to a browser tab's page.
        /// The page receives it via window.chrome.webview.addEventListener('message', ...).
        /// </summary>
        public async Task<(bool success, string error)> PostBrowserMessage(string terminalId, string tabId, string jsonData)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "post_message",
                TerminalId = terminalId,
                TabId = tabId,
                MessageData = jsonData,
                ResultTcs = tcs
            });

            try
            {
                await tcs.Task.ConfigureAwait(false);
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Get messages sent from a browser tab's page via window.chrome.webview.postMessage().
        /// </summary>
        public async Task<(bool success, string result, string error)> GetBrowserMessages(string terminalId, string tabId, int? limit)
        {
            var terminal = GetTerminal(terminalId);
            if (terminal == null)
                return (false, null, $"Terminal not found: {terminalId}");

            var tcs = new TaskCompletionSource<string>();
            RaiseSafe(BrowserTabRequested, new BrowserTabEventArgs
            {
                Action = "get_messages",
                TerminalId = terminalId,
                TabId = tabId,
                Limit = limit,
                ResultTcs = tcs
            });

            try
            {
                var result = await tcs.Task.ConfigureAwait(false);
                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        #endregion

        #region Task Attachments

        /// <summary>
        /// Maximum allowed attachment size (10 MB).
        /// </summary>
        private const long MaxAttachmentSizeBytes = 10 * 1024 * 1024;

        /// <summary>
        /// Add an image attachment to a task or checklist item.
        /// Validates MIME type and size, writes file to disk, and persists metadata.
        /// </summary>
        /// <param name="taskId">The task to attach the image to.</param>
        /// <param name="checklistItemIndex">Checklist item index (-1 for task-level).</param>
        /// <param name="fileName">Original file name.</param>
        /// <param name="mimeType">MIME type of the image (must be image/*).</param>
        /// <param name="imageData">Raw image bytes.</param>
        /// <param name="addedBy">Name of the user or terminal adding the attachment.</param>
        /// <returns>Result indicating success or failure with attachment ID.</returns>
        public AddAttachmentResult AddAttachment(string taskId, int checklistItemIndex, string fileName, string mimeType, byte[] imageData, string addedBy)
        {
            try
            {
                // Validate task exists
                if (_taskService.GetTask(taskId) == null)
                {
                    return new AddAttachmentResult { Success = false, Error = $"Task not found: {taskId}" };
                }

                // Validate MIME type is image/*
                if (string.IsNullOrEmpty(mimeType) || !mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    return new AddAttachmentResult { Success = false, Error = $"Invalid MIME type: {mimeType}. Only image/* types are allowed." };
                }

                // Validate size
                if (imageData == null || imageData.Length == 0)
                {
                    return new AddAttachmentResult { Success = false, Error = "Image data is empty." };
                }

                if (imageData.Length > MaxAttachmentSizeBytes)
                {
                    return new AddAttachmentResult { Success = false, Error = $"Image size ({imageData.Length} bytes) exceeds maximum allowed size ({MaxAttachmentSizeBytes} bytes / 10 MB)." };
                }

                // Create attachment record
                var attachment = new TaskAttachment
                {
                    TaskId = taskId,
                    ChecklistItemIndex = checklistItemIndex,
                    FileName = fileName,
                    MimeType = mimeType,
                    FileSizeBytes = imageData.Length,
                    AddedBy = addedBy
                };
                var safeName = Path.GetFileName(fileName);
                if (string.IsNullOrEmpty(safeName)) safeName = "attachment";
                attachment.StoredFileName = $"{attachment.Id}_{safeName}";

                // Create attachments directory
                string attachmentsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "multiterminal", "attachments", taskId);

                // CA3003: attachmentsDir is built from %APPDATA% + app-generated taskId (GUID);
                // storedFileName is prefixed with the attachment's own generated Id and the
                // user-supplied name is stripped to GetFileName only — no traversal reachable.
#pragma warning disable CA3003
                if (!Directory.Exists(attachmentsDir))
                {
                    Directory.CreateDirectory(attachmentsDir);
                }

                // Write file to disk
                string filePath = Path.Combine(attachmentsDir, attachment.StoredFileName);
                File.WriteAllBytes(filePath, imageData);
#pragma warning restore CA3003

                // Persist metadata to database
                _taskDb.SaveAttachment(attachment);

                LogInfo($"Added attachment {attachment.Id} ({fileName}, {imageData.Length} bytes) to task {taskId}");

                // Notify UI
                _taskService.BroadcastTaskUpdate();

                // Send push notification for the attachment
                var taskTitle = _taskService.GetTask(taskId)?.Title ?? taskId;
                var target = checklistItemIndex >= 0 ? $"checklist item #{checklistItemIndex}" : "ticket";
                RecordNotification("image_attached",
                    $"Image attached to {target}",
                    $"\"{fileName}\" added to: {taskTitle}",
                    sessionId: null, agentName: addedBy, cwd: null);

                return new AddAttachmentResult { Success = true, AttachmentId = attachment.Id };
            }
            catch (Exception ex)
            {
                LogError($"Failed to add attachment to task {taskId}: {ex.Message}");
                return new AddAttachmentResult { Success = false, Error = $"Failed to add attachment: {ex.Message}" };
            }
        }

        /// <summary>
        /// Delete an attachment by ID. Removes both the file from disk and the database record.
        /// </summary>
        /// <param name="attachmentId">The attachment ID to delete.</param>
        /// <returns>Result indicating success or failure.</returns>
        public DeleteAttachmentResult DeleteAttachment(string attachmentId)
        {
            try
            {
                // Get attachment metadata
                var attachment = _taskDb.GetAttachmentById(attachmentId);
                if (attachment == null)
                {
                    return new DeleteAttachmentResult { Success = false, Error = $"Attachment not found: {attachmentId}" };
                }

                // Delete file from disk
                string filePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "multiterminal", "attachments", attachment.TaskId, attachment.StoredFileName);

                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                // Delete database record
                _taskDb.DeleteAttachment(attachmentId);

                LogInfo($"Deleted attachment {attachmentId} ({attachment.FileName}) from task {attachment.TaskId}");

                // Notify UI
                _taskService.BroadcastTaskUpdate();

                return new DeleteAttachmentResult { Success = true };
            }
            catch (Exception ex)
            {
                LogError($"Failed to delete attachment {attachmentId}: {ex.Message}");
                return new DeleteAttachmentResult { Success = false, Error = $"Failed to delete attachment: {ex.Message}" };
            }
        }

        /// <summary>
        /// Get attachments for a task, optionally filtered by checklist item index.
        /// </summary>
        /// <param name="taskId">The task ID to get attachments for.</param>
        /// <param name="checklistItemIndex">If provided, only return attachments for this checklist item. If null, returns all.</param>
        /// <returns>List of attachments.</returns>
        public List<TaskAttachment> GetAttachments(string taskId, int? checklistItemIndex = null)
        {
            return _taskDb.GetAttachments(taskId, checklistItemIndex);
        }

        /// <summary>
        /// Get attachment file data by attachment ID.
        /// Returns the raw bytes, MIME type, and original file name, or null if not found.
        /// </summary>
        /// <param name="attachmentId">The attachment ID.</param>
        /// <returns>Tuple of (bytes, mimeType, fileName) or null if attachment not found.</returns>
        public (byte[] Data, string MimeType, string FileName)? GetAttachmentData(string attachmentId)
        {
            try
            {
                var attachment = _taskDb.GetAttachmentById(attachmentId);
                if (attachment == null)
                {
                    return null;
                }

                string filePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "multiterminal", "attachments", attachment.TaskId, attachment.StoredFileName);

                if (!File.Exists(filePath))
                {
                    LogError($"Attachment file not found on disk: {filePath}");
                    return null;
                }

                byte[] data = File.ReadAllBytes(filePath);
                return (data, attachment.MimeType, attachment.FileName);
            }
            catch (Exception ex)
            {
                LogError($"Failed to read attachment data for {attachmentId}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Clean up attachments when a checklist item is deleted.
        /// Deletes attachments for the deleted item and adjusts indexes for items after it.
        /// </summary>
        /// <param name="taskId">The task ID.</param>
        /// <param name="deletedItemIndex">The index of the checklist item that was deleted.</param>
        public void CleanupChecklistItemAttachments(string taskId, int deletedItemIndex)
        {
            try
            {
                // Get attachments for the deleted item so we can clean up files
                var attachmentsToDelete = _taskDb.GetAttachments(taskId, deletedItemIndex);

                // Delete files from disk
                foreach (var attachment in attachmentsToDelete)
                {
                    string filePath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "multiterminal", "attachments", taskId, attachment.StoredFileName);

                    if (File.Exists(filePath))
                    {
                        try { File.Delete(filePath); }
                        catch (Exception ex)
                        {
                            LogError($"Failed to delete attachment file {filePath}: {ex.Message}");
                        }
                    }
                }

                // Delete database records for the deleted item
                _taskDb.DeleteAttachmentsForChecklistItem(taskId, deletedItemIndex);

                // Adjust indexes for items after the deleted one
                _taskDb.UpdateAttachmentIndexes(taskId, deletedItemIndex);

                LogInfo($"Cleaned up {attachmentsToDelete.Count} attachments for checklist item {deletedItemIndex} on task {taskId}");
            }
            catch (Exception ex)
            {
                LogError($"Failed to cleanup checklist item attachments for task {taskId}, item {deletedItemIndex}: {ex.Message}");
            }
        }

        /// <summary>
        /// Clean up all attachments when a task is deleted.
        /// Deletes all attachment files and database records for the task.
        /// </summary>
        /// <param name="taskId">The task ID being deleted.</param>
        private void CleanupTaskAttachments(string taskId)
        {
            try
            {
                // Delete all database records for this task
                _taskDb.DeleteAttachmentsForTask(taskId);

                // Delete the attachments directory for this task
                string attachmentsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "multiterminal", "attachments", taskId);

                // CA3003: attachmentsDir is built from %APPDATA% + app-generated taskId (GUID) —
                // taskId is a KanbanTask primary key, never attacker-supplied free text.
#pragma warning disable CA3003
                if (Directory.Exists(attachmentsDir))
                {
                    Directory.Delete(attachmentsDir, recursive: true);
                }
#pragma warning restore CA3003

                LogInfo($"Cleaned up attachments directory for deleted task {taskId}");
            }
            catch (Exception ex)
            {
                LogError($"Failed to cleanup attachments for task {taskId}: {ex.Message}");
            }
        }

        #endregion

        #region Message Images

        /// <summary>
        /// Save a batch of images sent via chat message. Returns the batch ID.
        /// </summary>
        public string SaveMessageImages(List<MessageImageInput> images)
        {
            return _taskDb.SaveMessageImages(images);
        }

        /// <summary>
        /// Retrieve all images in a batch by batch ID.
        /// </summary>
        public List<MessageImage> GetMessageImages(string batchId)
        {
            return _taskDb.GetMessageImages(batchId);
        }

        #endregion

        #region Elicitation Relay

        /// <summary>
        /// Store a pending elicitation request from the hook. Auto-cleans expired entries.
        /// </summary>
        public void StoreElicitation(ElicitationRequest request)
        {
            CleanExpiredElicitations();
            _pendingElicitations[request.ElicitationId] = request;
        }

        /// <summary>
        /// Submit a response to a pending elicitation (from ClaudeRemote).
        /// </summary>
        public bool SubmitElicitationResponse(string elicitationId, ElicitationResponse response)
        {
            if (!_pendingElicitations.TryGetValue(elicitationId, out var request))
                return false;
            _elicitationResponses[elicitationId] = response;

            // Notify the originating agent that the elicitation was answered
            _ = Task.Run(async () =>
            {
                try
                {
                    var summary = response.Action == "accept"
                        ? $"[ELICITATION_RESPONSE:{elicitationId}] User accepted. Values: {response.ContentJson}"
                        : $"[ELICITATION_RESPONSE:{elicitationId}] User {response.Action}d the form.";
                    await SendMessage("ClaudeRemote", request.AgentName, summary);
                }
                catch { /* best-effort notification */ }
            });

            return true;
        }

        /// <summary>
        /// Poll for an elicitation response. Returns null if not yet answered.
        /// </summary>
        public ElicitationResponse GetElicitationResponse(string elicitationId)
        {
            CleanExpiredElicitations();
            _elicitationResponses.TryGetValue(elicitationId, out var response);
            return response;
        }

        /// <summary>
        /// Get a pending elicitation by ID.
        /// </summary>
        public ElicitationRequest GetElicitation(string elicitationId)
        {
            _pendingElicitations.TryGetValue(elicitationId, out var request);
            return request;
        }

        /// <summary>
        /// Remove expired elicitations (older than 5 minutes).
        /// </summary>
        private void CleanExpiredElicitations()
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var kvp in _pendingElicitations)
            {
                if (kvp.Value.CreatedAt < cutoff)
                {
                    _pendingElicitations.TryRemove(kvp.Key, out _);
                    _elicitationResponses.TryRemove(kvp.Key, out _);
                }
            }
        }

        #endregion

        #region Push Notifications for Messages

        /// <summary>
        /// Test seam (InternalsVisibleTo), null in production: replaces <see cref="ForwardMessagePushAsync"/>
        /// so a test can see which sends copy to the phone. Takes (fromName, content).
        /// </summary>
        internal Func<string, string, Task> MessagePushForwarder { get; set; }

        /// <summary>
        /// Fire-and-forget push notification to owner's phone when a message is sent.
        /// Posts to ClaudeRemote (port 5100) which forwards as a Web Push notification.
        /// </summary>
        private async Task ForwardMessagePushAsync(string fromName, string messageContent)
        {
            // remoteMode gate — no phone pushes when user is at the desk.
            if (!IsRemoteMode) return;

            // Don't notify the owner about their own messages sent from the phone.
            // The phone proxy registers as "MultiRemote" (post-rename) — older "ClaudeRemote" kept for migration safety.
            if (string.Equals(fromName, "MultiRemote", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fromName, "ClaudeRemote", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                // Truncate message for notification preview
                var preview = messageContent?.Length > 200
                    ? messageContent.Substring(0, 200) + "..."
                    : messageContent ?? "";

                var payload = new
                {
                    id = Guid.NewGuid().ToString("N").Substring(0, 8),
                    notification_type = "message",
                    title = $"Message from {fromName}",
                    message = preview,
                    agent_name = fromName,
                    created_at = DateTime.UtcNow.ToString("o")
                };

                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");

                await _httpClient.PostAsync("http://localhost:5100/api/notifications/runtime", content);
            }
            catch (Exception ex)
            {
                LogTrace($"ClaudeRemote push failed: {ex.Message}");
            }
        }

        #endregion

        // CA1063: full Dispose(bool) template. Other IDisposable services in this codebase still
        // use the simpler one-method form pending a bulk sweep — see follow-up task f74c0ab0.
        // MainForm currently does not call this Dispose; that wiring is also part of f74c0ab0.
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed) return;
            if (disposing)
            {
                // The only ClearAll caller: a disposed broker's terminals are gone (ticket 0ff1b520, item 14).
                MessagingCredentials.ClearAll();
                _taskDb?.Dispose();
                _projectDb?.Dispose();
                _messageQueueDb?.Dispose();
            }
            _isDisposed = true;
        }
    }

    /// <summary>
    /// Event args for browser tab requests (open, update, close).
    /// </summary>
    public class BrowserTabEventArgs : EventArgs
    {
        public string Action { get; set; }  // "open", "update", "close", "execute_script", "get_console_logs", "get_element_content", "post_message", "get_messages", "capture_screenshot"
        public string TerminalId { get; set; }
        public string TabId { get; set; }
        public string Title { get; set; }
        public string Url { get; set; }
        public string HtmlContent { get; set; }

        // For execute_script
        public string Script { get; set; }

        // For get_element_content
        public string Selector { get; set; }
        public string Property { get; set; }  // textContent, innerHTML, outerHTML, value

        // For get_console_logs / get_messages
        public int? Limit { get; set; }

        // For post_message
        public string MessageData { get; set; }

        // For async results — the controller waits for the UI thread result
        public TaskCompletionSource<string> ResultTcs { get; set; }
    }

    /// <summary>
    /// Event args for an external terminal input-injection request
    /// (POST /api/terminals/inject → MessageBroker.RequestTerminalInject). Task be599e08.
    /// </summary>
    public class TerminalInjectEventArgs : EventArgs
    {
        public string AgentName { get; set; }
        public string SessionId { get; set; }
        public string Text { get; set; }

        /// <summary>
        /// How the subscriber should deliver <see cref="Text"/>:
        /// <c>"clear-trigger"</c> (default) routes through the deduped post-/clear
        /// session-start trigger (task be599e08); <c>"submit"</c> types the text and
        /// presses Enter as a normal prompt submission via the terminal's
        /// InjectInputAsync — used by the self-clear MCP tool to submit "/clear"
        /// (task 1d6e599d). Null/empty is treated as "clear-trigger" for back-compat.
        /// <c>"compact-starting"</c> (ticket c0ebcfd4): a compaction is starting in pane <see cref="DocId"/>;
        /// <see cref="Text"/> is its trigger, "manual" or "auto".
        /// <c>"compact-continue"</c> (ticket c0ebcfd4): a compaction finished in pane <see cref="DocId"/>;
        /// type the continue prompt if that pane armed one.
        /// </summary>
        public string Kind { get; set; }

        /// <summary>
        /// Kind <c>"submit"</c> only: this submission is an agent-requested <c>/compact</c>, so arm the
        /// pane to continue once the compaction finishes (ticket c0ebcfd4).
        /// </summary>
        public bool ContinueAfterCompact { get; set; }

        /// <summary>
        /// Kind <c>"submit"</c> with <see cref="Text"/> <c>/clear</c> only: what <c>clear_my_context</c> was asked to
        /// carry into the fresh session (<c>continueWith</c>, ticket cc2e51ff). The pane holds it and adds it to the
        /// prompt typed after the clear. Null for none.
        /// </summary>
        public string ContinueAfterClear { get; set; }

        /// <summary>Kinds <c>"compact-starting"</c> and <c>"compact-continue"</c>: the pane (MULTITERMINAL_DOC_ID) that is compacting.</summary>
        public string DocId { get; set; }
    }

    /// <summary>
    /// Event args for inbox updates.
    /// </summary>
    public class InboxUpdatedEventArgs : EventArgs
    {
        public string UserId { get; set; }
        public InboxMessage Message { get; set; }
        public int UnreadCount { get; set; }
    }

    public class BranchOutcomeUpdatedEventArgs : EventArgs
    {
        public string ProjectId { get; set; }
        public string BranchName { get; set; }
    }

    /// <summary>
    /// Event args for plan updates.
    /// </summary>
    public class PlanUpdateEventArgs : EventArgs
    {
        public string PlanId { get; set; }
        public string UpdateType { get; set; }
        public string Details { get; set; }
        public string TriggeredBy { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Event args for task claimed notifications.
    /// </summary>
    public class TaskClaimedEventArgs : EventArgs
    {
        public string TaskId { get; set; }
        public string TaskTitle { get; set; }
        public string ClaimedBy { get; set; }
    }

    /// <summary>
    /// Event args for report saved notifications.
    /// </summary>
    public class ReportSavedEventArgs : EventArgs
    {
        public string TaskId { get; set; }
        public string ReportId { get; set; }
        public string AgentName { get; set; }
        public string Verdict { get; set; }
    }

    /// <summary>
    /// Event args for <see cref="MessageBroker.TaskActiveChanged"/>. Fired after
    /// <see cref="MessageBroker.SetTaskActive"/> has paused the previous active
    /// task (if any) and materialized the new task's worktree. Subscribers (today:
    /// MainForm) push a corresponding system message into the agent's Claude Code
    /// Channel so the auto-cd hook can react.
    ///
    /// <para><see cref="OldWorktreePath"/> is null when the agent had no prior
    /// active task; <see cref="NewWorktreePath"/> is null when the new task
    /// didn't materialize a worktree (worktree mode off, project unregistered,
    /// or git failure — all non-fatal).</para>
    /// </summary>
    public class TaskActiveChangedEventArgs : EventArgs
    {
        // Constructor-set immutable args. Cycle-6 codex-security/adversary
        // MEDIUM fix: prior mutable-property shape let an earlier in-proc
        // subscriber rewrite AgentName/OldTaskId/etc before later subscribers
        // ran, redirecting both the HUD rebind path (TerminalDocument) and
        // the channel push (MainForm) at attacker-chosen identity/paths.
        // Mirrors the WorktreeReadyEventArgs hardening from cycle-5.
        public TaskActiveChangedEventArgs(
            string agentName,
            string oldTaskId,
            string oldWorktreePath,
            string newTaskId,
            string newWorktreePath)
        {
            AgentName = agentName;
            OldTaskId = oldTaskId;
            OldWorktreePath = oldWorktreePath;
            NewTaskId = newTaskId;
            NewWorktreePath = newWorktreePath;
        }

        public string AgentName { get; }

        public string OldTaskId { get; }

        public string OldWorktreePath { get; }

        public string NewTaskId { get; }

        public string NewWorktreePath { get; }
    }

    /// <summary>
    /// Event args for <see cref="MessageBroker.WorktreePruning"/>. Fired just
    /// before <see cref="WorktreeManager.PruneForTaskAsync"/> in the task-done
    /// flow so agents with cwd inside the worktree can evict before git tries
    /// the rmdir. <see cref="AgentName"/> is the task assignee (may be null
    /// for unowned tasks); subscribers broadcast to ALL live terminals
    /// regardless, because subagents/helpers may also hold cwd in the
    /// worktree even though they aren't the assignee.
    /// </summary>
    public class WorktreePruningEventArgs : EventArgs
    {
        public string TaskId { get; set; }

        public string WorktreePath { get; set; }

        public string RepoRoot { get; set; }

        public string AgentName { get; set; }

        /// <summary>
        /// Subscriber-writable. Default <c>true</c>. The MainForm subscriber
        /// sets this to <c>false</c> when the channel-delivery 1.5s timeout
        /// wins the race against <c>Task.WhenAll(deliveries)</c> — i.e. at
        /// least one terminal didn't acknowledge the broadcast in time.
        /// Broker reads this after firing and DEFERS the prune (leaves the
        /// worktree active) so the janitor can retry once agents have likely
        /// moved on. Cycle-3 adversary HIGH fix.
        /// </summary>
        public bool AllDelivered { get; set; } = true;
    }

    /// <summary>
    /// Event args for <see cref="MessageBroker.WorktreeReady"/>. Fired once per
    /// task-done attempt AFTER both prune and auto-merge complete. Tells HUD
    /// panels "the new post-merge repo state is durable, refresh your view."
    /// Fields mirror <see cref="WorktreePruningEventArgs"/> (same task context)
    /// so subscribers don't need a different shape to react to both events.
    ///
    /// <para>Immutable so a misbehaving earlier subscriber can't rewrite
    /// <see cref="WorktreePath"/> or <see cref="RepoRoot"/> and redirect a
    /// later subscriber's GitRepos cache eviction / SetProject call at a
    /// different repository (codex-security-auditor MEDIUM cycle-5 fix).</para>
    /// </summary>
    public class WorktreeReadyEventArgs : EventArgs
    {
        public WorktreeReadyEventArgs(string taskId, string worktreePath, string repoRoot, string agentName)
        {
            TaskId = taskId;
            WorktreePath = worktreePath;
            RepoRoot = repoRoot;
            AgentName = agentName;
        }

        public string TaskId { get; }

        public string WorktreePath { get; }

        public string RepoRoot { get; }

        public string AgentName { get; }
    }

    /// <summary>
    /// fa1101db R4 — args for a permission-relay push request. Fired by PermissionRelayService
    /// AFTER the Cloudflare Worker confirms a relay request was stored (PostCreateAsync returned a
    /// non-empty workerId), so the gateway host can wake the phone with a VAPID web-push instead of
    /// the user having to open the Permissions tab to discover the card. Immutable (constructor-set,
    /// get-only) so an earlier in-proc subscriber can't rewrite the push title/body before later
    /// subscribers run — mirrors the WorktreeReadyEventArgs / TaskActiveChangedEventArgs hardening.
    /// </summary>
    public class PermissionRelayPushEventArgs : EventArgs
    {
        public PermissionRelayPushEventArgs(string requestType, string agentName, string title, string body)
        {
            RequestType = requestType;
            AgentName = agentName;
            Title = title;
            Body = body;
        }

        /// <summary>One of: choice, elicitation, plan_approval, notification. Maps to the PWA's notification_type.</summary>
        public string RequestType { get; }

        public string AgentName { get; }

        public string Title { get; }

        public string Body { get; }
    }

    /// <summary>
    /// Project with associated task count for UI display.
    /// </summary>
    public class ProjectWithCount
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public int TaskCount { get; set; }
    }

    /// <summary>
    /// Lightweight info for an office agent (for Office Panel animation only).
    /// These are NOT registered terminals - just visual representations of spawned subagents.
    /// </summary>
    public class OfficeAgentInfo
    {
        public string Name { get; set; }
        public string SpawnedBy { get; set; }
        public DateTime SpawnedAt { get; set; }
        public string Status { get; set; }
    }

    /// <summary>
    /// Result for office agent spawn/depart operations.
    /// </summary>
    public class OfficeAgentResult
    {
        public bool Success { get; set; }
        public string AgentName { get; set; }
        public string Error { get; set; }
    }
}
