using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal; // WebView2EnvironmentCache

namespace MultiTerminal.StartScreen
{
    /// <summary>
    /// Event args carrying the project ID the user wants to launch.
    /// TerminalKindOverride is populated when the split-button dropdown picks
    /// a specific terminal ("claude-code"|"codex"); null means use the project's
    /// stored DefaultTerminal.
    /// </summary>
    public class StartScreenLaunchEventArgs : EventArgs
    {
        public string ProjectId { get; }
        public string TerminalKindOverride { get; }

        public StartScreenLaunchEventArgs(string projectId)
            : this(projectId, null) { }

        public StartScreenLaunchEventArgs(string projectId, string terminalKindOverride)
        {
            ProjectId = projectId;
            TerminalKindOverride = terminalKindOverride;
        }
    }

    /// <summary>
    /// WebView2-based start screen control displayed in new terminal tabs before a shell is started.
    /// Follows the same pattern as TasksPanelControl: UserControl wrapping a WebView2 that loads
    /// an HTML file and exchanges JSON messages via postMessage.
    ///
    /// Raises events that TerminalDocument (and MainForm) wire up to trigger Claude Code launches.
    /// </summary>
    public class StartScreenControl : UserControl
    {
        // ── WebView2 state ────────────────────────────────────────────────────
        private WebView2 _webView;
        private bool _isInitialized;

        // _isInitialized is set when navigation STARTS; the page can only receive messages once it
        // has posted "ready". Browse All requested before then waits here (task 4cac608c).
        private bool _pageReady;
        private bool _browseAllPending;

        private const string ShowBrowseAllMessage = "{\"type\":\"show_browse_all\"}";
        private const string ShowHomeMessage = "{\"type\":\"show_home\"}";

        /// <summary>Where the Home view and Browse All sort preferences live (ticket e20e2ce0 item 8).</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal SettingsService Settings { get; set; } = SettingsService.Default;

        private bool _isInitializing;
        private bool _initializePending;
        private bool _isDarkTheme = true;
        private double _pendingZoom = 1.0;

        // ── Data source ───────────────────────────────────────────────────────
        // Injected by TerminalDocument so we can call GetAllRichProjects().
        private ProjectDatabase _projectDatabase;
        private ProjectService _projectService;

        // ── Logging sink ──────────────────────────────────────────────────────
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public DebugLogService DebugLogService { get; set; }

        // ── Public events ─────────────────────────────────────────────────────

        /// <summary>
        /// Raised when the user clicks a project card's "Launch" action.
        /// TerminalDocument/MainForm should hide the start screen, start the terminal,
        /// and launch Claude Code in the project directory.
        /// </summary>
        public event EventHandler<StartScreenLaunchEventArgs> ProjectLaunched;

        /// <summary>
        /// Raised when the user clicks "Open PowerShell" (no project selected).
        /// </summary>
        public event EventHandler OpenPowerShellRequested;

        /// <summary>
        /// Raised when the user clicks "New Project".
        /// </summary>
        public event EventHandler NewProjectRequested;
        public event EventHandler JustClaudeRequested;

        /// <summary>
        /// Raised when the user clicks "Launch Monitor" (task a54d93bd): a terminal whose job is to
        /// watch other terminals read-only. It launches with no project, like Just Claude, and asks in
        /// chat who to watch — there is deliberately no target picker, because the useful part of that
        /// conversation is what to REPORT, which a checkbox list cannot capture.
        /// </summary>
        public event EventHandler LaunchMonitorRequested;

        /// <summary>
        /// Raised when the user clicks a project card's trash button. Carries the project ID.
        /// TerminalDocument forwards it to MainForm, which confirms (native MessageBox) and runs
        /// the canonical <c>MessageBroker.DeleteProject</c>, then refreshes the start screen.
        /// </summary>
        public event EventHandler<string> ProjectDeleteRequested;

        /// <summary>The settings gear on a Home card or Browse All row was clicked (ticket e20e2ce0). Carries the project id.</summary>
        public event EventHandler<string> ProjectSettingsRequested;

        // ── Constructor ───────────────────────────────────────────────────────

        public StartScreenControl()
        {
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            _webView = new WebView2
            {
                Dock = DockStyle.Fill
            };

            _webView.CoreWebView2InitializationCompleted += OnWebViewInitialized;
            _webView.WebMessageReceived += OnWebMessageReceived;

            Controls.Add(_webView);

            // Wait for handle before initializing WebView2 (same pattern as TasksPanelControl)
            HandleCreated += OnHandleCreated;
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>
        /// Initialise the control with a project database instance.
        /// Call this once after the control is created.
        /// </summary>
        public async void Initialize(ProjectDatabase projectDatabase, ProjectService projectService = null)
        {
            _projectDatabase = projectDatabase;
            _projectService = projectService;
            _initializePending = true;

            // Live-refresh the card grid whenever a project is opened anywhere (launched from
            // another Home tab, or via ProjectService.MarkProjectOpened). Without this, an
            // already-rendered Home screen keeps showing a stale "Last opened" date because
            // RefreshProjects otherwise only runs on init / ShowStartScreen (task 17bf9fae).
            // Unsubscribe-then-subscribe so a repeat Initialize on the same singleton can't
            // double-fire. OnProjectServiceProjectOpened → RefreshProjects marshals to the UI thread.
            if (_projectService != null)
            {
                _projectService.ProjectOpened -= OnProjectServiceProjectOpened;
                _projectService.ProjectOpened += OnProjectServiceProjectOpened;
            }

            if (IsHandleCreated && !_isInitializing && !_isInitialized)
            {
                await InitializeWebView2Async();
            }
            // else: OnHandleCreated will call InitializeWebView2Async when handle is ready
        }

        /// <summary>
        /// ProjectService.ProjectOpened handler — a project's LastOpenedAt was just stamped,
        /// so re-render this Home screen's cards to show the fresh date (task 17bf9fae).
        /// RefreshProjects marshals to the UI thread itself.
        /// </summary>
        private void OnProjectServiceProjectOpened(object sender, ProjectEventArgs e)
        {
            if (IsDisposed || Disposing) return;
            RefreshProjects();
        }

        /// <summary>
        /// Re-queries the database and pushes a fresh project list to the WebView.
        /// Safe to call from any thread.
        /// </summary>
        public void RefreshProjects()
        {
            if (InvokeRequired)
            {
                Invoke(new Action(RefreshProjects));
                return;
            }
            SendProjectsToWebView();
        }

        /// <summary>
        /// Switches the page to its Browse All view, as its own Browse All Projects button does
        /// (the header's button, task 4cac608c). Waits for the page if it is still loading.
        /// </summary>
        public void ShowBrowseAll()
        {
            if (InvokeRequired)
            {
                Invoke(new Action(ShowBrowseAll));
                return;
            }
            if (!_pageReady)
            {
                _browseAllPending = true;
                return;
            }
            PostMessage(ShowBrowseAllMessage);
        }

        /// <summary>
        /// Puts the page on the Home view the preference names (cards or the Browse All list), as when the
        /// start screen is shown again. Before the page is ready this does nothing: its first load opens on
        /// that view anyway.
        /// </summary>
        public void ShowHome()
        {
            if (InvokeRequired)
            {
                Invoke(new Action(ShowHome));
                return;
            }
            if (_pageReady)
                PostMessage(ShowHomeMessage);
        }

        /// <summary>
        /// Apply a dark/light theme. Sends a string message to the HTML layer.
        /// </summary>
        public void ApplyTheme(bool isDark)
        {
            _isDarkTheme = isDark;
            if (!_isInitialized) return;
            PostWebMessage($"theme:{(isDark ? "dark" : "light")}");
        }

        /// <summary>
        /// Set the WebView2 zoom factor. Applies immediately if ready, otherwise deferred.
        /// </summary>
        public void SetZoomFactor(double zoom)
        {
            _pendingZoom = zoom;
            if (_webView?.CoreWebView2 != null)
                _webView.ZoomFactor = zoom;
        }

        /// <summary>Wires the shared debug logging sink. Call once after construction.</summary>
        public void SetDebugLogService(DebugLogService debugLogService) => DebugLogService = debugLogService;

        // ── WebView2 lifecycle ────────────────────────────────────────────────

        private async void OnHandleCreated(object sender, EventArgs e)
        {
            if (!_initializePending || _isInitializing || _isInitialized) return;
            await InitializeWebView2Async();
        }

        private async System.Threading.Tasks.Task InitializeWebView2Async()
        {
            if (_isInitializing || _isInitialized) return;
            _isInitializing = true;

            try
            {
                var env = await WebView2EnvironmentCache.GetEnvironmentAsync();
                await _webView.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"WebView2 init failed: {ex.Message}");
                _isInitializing = false;
            }
        }

        private void OnWebViewInitialized(object sender, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                // CoreWebView2 is null on init failure — log and reset so Initialize() can retry
                DebugLogService?.Error("StartScreen", $"WebView2 init failed: {e.InitializationException?.Message}");
                _isInitializing = false;
                return;
            }

            var htmlPath = GetHtmlPath();
            if (File.Exists(htmlPath))
            {
                _webView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
            }
            else
            {
                DebugLogService?.Warning("StartScreen", $"HTML not found at: {htmlPath}");
                _webView.CoreWebView2.NavigateToString(
                    "<html><body style='background:#1a1a2e;color:#ccc;font-family:sans-serif;padding:2rem'>" +
                    $"<h2>Start screen HTML not found</h2><p>Searched: {System.Net.WebUtility.HtmlEncode(htmlPath)}</p></body></html>");
            }

            _isInitialized = true;

            if (Math.Abs(_pendingZoom - 1.0) > 0.01)
                _webView.ZoomFactor = _pendingZoom;
        }

        private string GetHtmlPath()
        {
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            string path = Path.Combine(assemblyDir, "StartScreen", "start-screen.html");
            if (File.Exists(path)) return path;

            path = Path.Combine(assemblyDir, "start-screen.html");
            if (File.Exists(path)) return path;

            string parentDir = Path.GetDirectoryName(assemblyDir);
            if (parentDir != null)
            {
                path = Path.Combine(parentDir, "StartScreen", "start-screen.html");
                if (File.Exists(path)) return path;
            }

            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "StartScreen", "start-screen.html");
            if (File.Exists(path)) return path;

            return Path.Combine(assemblyDir, "StartScreen", "start-screen.html");
        }

        // ── Message handling ──────────────────────────────────────────────────

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                var json = e.WebMessageAsJson;
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("type", out var typeElement))
                    return;

                switch (typeElement.GetString())
                {
                    case "ready":
                        // JS has finished loading — push initial data
                        ApplyTheme(_isDarkTheme);
                        SendProjectsToWebView();
                        _pageReady = true;
                        if (_browseAllPending)
                        {
                            _browseAllPending = false;
                            PostMessage(ShowBrowseAllMessage);
                        }
                        break;

                    case "launch_project":
                        if (root.TryGetProperty("projectId", out var launchIdEl))
                        {
                            var projectId = launchIdEl.GetString();
                            string clickedName = root.TryGetProperty("projectName", out var nEl) ? nEl.GetString() : "(none)";
                            // Optional per-click terminal override from the split-button dropdown.
                            // Null/empty means use the project's stored DefaultTerminal.
                            string terminalOverride = root.TryGetProperty("terminal", out var tEl) ? tEl.GetString() : null;
                            DebugLogService?.Trace("StartScreen", $"#PROJ# [StartScreenControl.OnWebMessageReceived] launch_project received: id='{projectId}' clickedName='{clickedName}' terminalOverride='{terminalOverride ?? "(none)"}' validLen={(projectId?.Length ?? -1)}");
                            // Cross-check with the cached list we sent to JS
                            try
                            {
                                var all = _projectDatabase?.GetAllRichProjects();
                                var match = all?.FirstOrDefault(p => p.Id == projectId);
                                DebugLogService?.Trace("StartScreen", $"#PROJ# [StartScreenControl.OnWebMessageReceived] DB lookup from same db: id='{match?.Id ?? "NULL"}' name='{match?.Name ?? "NULL"}' path='{match?.SourcePath ?? match?.Path ?? "NULL"}'");
                            }
                            catch (Exception dbgEx) { DebugLogService?.Error("StartScreen", $"#PROJ# [StartScreenControl.OnWebMessageReceived] DB lookup threw: {dbgEx.Message}"); }
                            // Validate: non-empty, GUID-length (36 chars max)
                            if (!string.IsNullOrEmpty(projectId) && projectId.Length <= 36)
                            {
                                DebugLogService?.Trace("StartScreen", $"#PROJ# [StartScreenControl.OnWebMessageReceived] Firing ProjectLaunched event with id='{projectId}' terminalOverride='{terminalOverride ?? "(none)"}'");
                                ProjectLaunched?.Invoke(this, new StartScreenLaunchEventArgs(projectId, terminalOverride));
                            }
                        }
                        break;

                    case "toggle_pin":
                        if (root.TryGetProperty("projectId", out var pinIdEl))
                        {
                            var pinId = pinIdEl.GetString();
                            // Validate: non-empty, GUID-length (36 chars max)
                            if (!string.IsNullOrEmpty(pinId) && pinId.Length <= 36)
                                ToggleProjectPin(pinId);
                        }
                        break;

                    case "set_project_status":
                        if (root.TryGetProperty("projectId", out var stIdEl) &&
                            root.TryGetProperty("status", out var stValEl))
                        {
                            var stId = stIdEl.GetString();
                            var stVal = stValEl.GetString();
                            // Validate: non-empty, GUID-length (36 chars max) — mirrors launch/pin.
                            if (!string.IsNullOrEmpty(stId) && stId.Length <= 36)
                                SetProjectStatus(stId, stVal);
                        }
                        break;

                    case "set_project_terminal":
                        if (root.TryGetProperty("projectId", out var tmIdEl) &&
                            root.TryGetProperty("terminal", out var tmValEl))
                        {
                            var tmId = tmIdEl.GetString();
                            var tmVal = tmValEl.GetString();
                            // Validate: non-empty, GUID-length (36 chars max) — mirrors launch/pin.
                            if (!string.IsNullOrEmpty(tmId) && tmId.Length <= 36)
                                SetProjectTerminal(tmId, tmVal);
                        }
                        break;

                    case "delete_project":
                        if (root.TryGetProperty("projectId", out var delIdEl))
                        {
                            var delId = delIdEl.GetString();
                            // Validate: non-empty, GUID-length (36 chars max) — mirrors launch/pin.
                            if (!string.IsNullOrEmpty(delId) && delId.Length <= 36)
                                ProjectDeleteRequested?.Invoke(this, delId);
                        }
                        break;

                    case "open_project_settings":
                        if (root.TryGetProperty("projectId", out var setIdEl) && setIdEl.ValueKind == JsonValueKind.String)
                        {
                            var setId = setIdEl.GetString();
                            // Same validation as delete_project: non-empty, GUID-length at most.
                            if (!string.IsNullOrEmpty(setId) && setId.Length <= 36)
                                ProjectSettingsRequested?.Invoke(this, setId);
                        }
                        break;

                    case "just_claude":
                        JustClaudeRequested?.Invoke(this, EventArgs.Empty);
                        break;

                    case "launch_monitor":
                        LaunchMonitorRequested?.Invoke(this, EventArgs.Empty);
                        break;

                    case "open_powershell":
                        OpenPowerShellRequested?.Invoke(this, EventArgs.Empty);
                        break;

                    case "new_project":
                        NewProjectRequested?.Invoke(this, EventArgs.Empty);
                        break;

                    case "save_sort":
                        // The Browse All sort changed (a header click). Stored normalized, so a page can
                        // never write a column or direction the list does not have.
                        if (root.TryGetProperty("sort", out var sortEl) && sortEl.ValueKind == JsonValueKind.String)
                            Settings.SetStartScreenSort(sortEl.GetString());
                        break;

                    case "browse_all":
                        // Re-send full list (same as ready — JS uses this to remove any search filter)
                        SendProjectsToWebView();
                        break;

                    case "search":
                        // JS sends search client-side; we just respond with the full list
                        // so JS can apply its own filter. Alternatively re-filter server-side here.
                        SendProjectsToWebView();
                        break;
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"Message handling error: {ex.Message}");
            }
        }

        // ── Data helpers ──────────────────────────────────────────────────────

        private void SendProjectsToWebView()
        {
            if (!_isInitialized || _projectDatabase == null)
                return;

            try
            {
                var projects = _projectDatabase.GetAllRichProjects();
                DebugLogService?.Trace("StartScreen", $"#PROJ# [StartScreenControl.SendProjectsToWebView] Sending {projects?.Count ?? 0} projects to JS");
                if (projects != null)
                {
                    int dbgIdx = 0;
                    foreach (var dp in projects.Take(20))
                    {
                        DebugLogService?.Trace("StartScreen", $"#PROJ# [StartScreenControl.SendProjectsToWebView]   [{dbgIdx++}] id='{dp.Id}' name='{dp.Name}' path='{dp.SourcePath ?? dp.Path}'");
                    }
                }
                var projectDtos = new List<object>();

                foreach (var p in projects)
                {
                    projectDtos.Add(new
                    {
                        id = p.Id,
                        name = p.Name,
                        description = p.Description,
                        path = p.SourcePath ?? p.Path,
                        isPinned = p.IsPinned,
                        status = Project.NormalizeStatus(p.Status),
                        icon = p.Icon,
                        iconGlyph = Services.ProjectIcon.Glyph(p.Icon),
                        iconColor = Services.ProjectIcon.SafeColor(p.IconColor),
                        projectType = p.ProjectType,
                        createdAt = p.CreatedAt == default
                            ? null
                            : p.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        lastOpenedAt = p.LastOpenedAt == default
                            ? null
                            : p.LastOpenedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        currentVersion = p.CurrentVersion,
                        gitDefaultBranch = p.GitDefaultBranch,
                        gitRepoUrl = p.GitRepoUrl,
                        defaultTerminal = TerminalKindHelper.Normalize(p.DefaultTerminal),
                        teamLead = p.TeamLead
                    });
                }

                // The Home view and Browse All sort preferences ride along (ticket e20e2ce0 item 8). The page
                // adopts the sort every time but switches views only on first load and on show_home, so a
                // refresh after a pin or a launch never moves the user between views.
                var payload = JsonSerializer.Serialize(new
                {
                    type = "projects",
                    projects = projectDtos,
                    homeView = Settings.GetStartScreenHomeView(),
                    sort = Settings.GetStartScreenSort(),
                }, JsonOptions.Unicode);

                PostMessage(payload);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"SendProjectsToWebView error: {ex.Message}");
            }
        }

        private void ToggleProjectPin(string projectId)
        {
            if (string.IsNullOrEmpty(projectId) || _projectDatabase == null)
                return;

            try
            {
                // Delegate to ProjectService which writes to both SQLite AND project.json.
                // Without the file write, other code paths that load from project.json
                // (ChangelogService, VersioningService) would overwrite is_pinned back to false.
                if (_projectService != null)
                {
                    _projectService.ToggleProjectPinned(projectId);
                }
                else
                {
                    var project = _projectDatabase.GetRichProject(projectId);
                    if (project == null) return;
                    project.IsPinned = !project.IsPinned;
                    _projectDatabase.SaveRichProject(project);
                }

                // Push refreshed list back to JS
                SendProjectsToWebView();
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"ToggleProjectPin error: {ex.Message}");
            }
        }

        // Persists a new lifecycle status for a project from the card's live status
        // dropdown. Mirrors ToggleProjectPin's else-branch: normalize → load → set →
        // SaveRichProject (COALESCE-guarded so a stale project.json re-save can't wipe
        // it) → re-push the list. Status is DB-only (not in project.json), so unlike pin
        // there's no ProjectService/file-write path to keep in sync.
        private void SetProjectStatus(string projectId, string status)
        {
            if (string.IsNullOrEmpty(projectId) || _projectDatabase == null)
                return;

            try
            {
                var normalized = Project.NormalizeStatus(status);
                var project = _projectDatabase.GetRichProject(projectId);
                if (project == null) return;
                project.Status = normalized;
                _projectDatabase.SaveRichProject(project);

                // Push refreshed list back to JS
                SendProjectsToWebView();
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"SetProjectStatus error: {ex.Message}");
                // The JS updated optimistically before we persisted; re-push DB truth so
                // the card doesn't keep showing a status that never saved.
                SendProjectsToWebView();
            }
        }

        // Persists a new default terminal for a project from the card's live terminal
        // dropdown. UNLIKE SetProjectStatus, DefaultTerminal IS serialized to project.json,
        // so this must dual-write (DB + file) via ProjectService.SetDefaultTerminal —
        // otherwise ChangelogService/VersioningService's LoadProject→SaveProject would
        // re-assert the stale on-disk value through SaveRichProject's COALESCE (which can't
        // guard a non-null field) and silently revert the user's choice. Mirrors ToggleProjectPin.
        private void SetProjectTerminal(string projectId, string terminal)
        {
            if (string.IsNullOrEmpty(projectId) || _projectDatabase == null)
                return;

            try
            {
                if (_projectService != null)
                {
                    // Dual-writes SQLite AND project.json (durable — see method doc).
                    _projectService.SetDefaultTerminal(projectId, terminal);
                }
                else
                {
                    // No ProjectService wired: DB-only fallback (matches ToggleProjectPin's else-branch).
                    var normalized = TerminalKindHelper.Normalize(terminal);
                    var project = _projectDatabase.GetRichProject(projectId);
                    if (project == null) return;
                    project.DefaultTerminal = normalized;
                    _projectDatabase.SaveRichProject(project);
                }

                // Push refreshed list back to JS
                SendProjectsToWebView();
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("StartScreen", $"SetProjectTerminal error: {ex.Message}");
                // The JS updated optimistically before we persisted; re-push DB truth so
                // the card doesn't keep showing a terminal that never saved.
                SendProjectsToWebView();
            }
        }

        // ── Low-level message posting ─────────────────────────────────────────

        /// <summary>Posts a JSON object message to the WebView.</summary>
        private void PostMessage(string jsonMessage)
        {
            _webView?.CoreWebView2?.PostWebMessageAsJson(jsonMessage);
        }

        /// <summary>Posts a plain string message to the WebView (e.g. "theme:dark").</summary>
        private void PostWebMessage(string message)
        {
            _webView?.CoreWebView2?.PostWebMessageAsString(message);
        }

        // ── Cleanup ───────────────────────────────────────────────────────────

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Detach the live-refresh subscription so a disposed Home tab doesn't leak
                // on the long-lived ProjectService singleton (task 17bf9fae).
                if (_projectService != null)
                    _projectService.ProjectOpened -= OnProjectServiceProjectOpened;
                _webView?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
