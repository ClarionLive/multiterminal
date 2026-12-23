using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.Terminal;
using MultiTerminal.Services;

namespace MultiTerminal.Controls
{
    /// <summary>
    /// Event args for terminal title change events.
    /// </summary>
    public class TerminalTitleChangedEventArgs : EventArgs
    {
        public string Title { get; private set; }
        public TerminalTitleChangedEventArgs(string title) { Title = title; }
    }

    /// <summary>
    /// A complete terminal emulator control using Windows ConPTY and WebView2/xterm.js.
    /// xterm.js handles all terminal emulation; ConPTY provides the shell backend.
    /// </summary>
    public class TerminalControl : UserControl
    {
        private ConPtyTerminal _terminal;
        private WebViewTerminalRenderer _renderer;

        private int _cols = 80;
        private int _rows = 24;
        private bool _isDisposed;
        private bool _pendingStart;
        private string _pendingWorkingDir;
        private string _pendingDocId;
        private string _pendingTerminalName;
        private string _pendingAutoRunCommand;
        private string _pendingSpawnerName;
        private string _pendingProjectId;
        private bool _pendingIsTeamLead;
        private string _pendingGatewayProfile;
        private string _pendingTaskWorktreePath;
        private string _pendingLaunchNonce;
        private Models.ClaudeProfile _pendingClaudeProfile;
        private MultiTerminal.Terminal.TerminalLaunchKind _pendingLaunchKind;
        private TerminalTheme _pendingTheme = TerminalTheme.Dark;
        private string _terminalTitle = "PowerShell";
        private DebugLogService _debugLogService;

        /// <summary>
        /// Sets the debug log service for this terminal control and propagates it to the
        /// renderer (created up front) and the ConPTY terminal (created lazily in DoStart,
        /// so also set there once it exists).
        /// </summary>
        public void SetDebugLogService(DebugLogService debugLogService)
        {
            _debugLogService = debugLogService;
            if (_renderer != null) _renderer.DebugLogService = debugLogService;
            if (_terminal != null) _terminal.DebugLogService = debugLogService;
        }

        /// <summary>
        /// Logs a trace message to DebugLogService.
        /// </summary>
        private void LogTrace(string message)
        {
            _debugLogService?.Trace("TerminalControl", message);
        }

        /// <summary>
        /// Event fired when the terminal process exits.
        /// </summary>
        public event EventHandler ProcessExited;

        /// <summary>
        /// Event fired when the terminal title changes.
        /// </summary>
        public event EventHandler<TerminalTitleChangedEventArgs> TitleChanged;

        /// <summary>
        /// Event fired when font size changes.
        /// </summary>
        public event EventHandler<FontSizeChangedEventArgs> FontSizeChanged;

        /// <summary>
        /// Event fired when a context menu is requested (right-click).
        /// </summary>
        public event EventHandler<TerminalContextMenuEventArgs> ContextMenuRequested;

        /// <summary>
        /// Event fired when Esc is pressed while the context menu is open; the owner closes the menu.
        /// </summary>
        public event EventHandler ContextMenuDismissRequested;

        /// <summary>
        /// Event fired when Ctrl+Shift+H is pressed in the terminal; an owner that returns the pane to
        /// its start screen sets Handled.
        /// </summary>
        public event EventHandler<System.ComponentModel.HandledEventArgs> ReturnToStartScreenRequested;

        /// <summary>
        /// Event fired when the terminal is clicked.
        /// </summary>
        public event EventHandler TerminalClicked;

        /// <summary>The person typed or pasted here (never text MT types itself).</summary>
        public event EventHandler KeyboardInput;

        /// <summary>
        /// Event fired when the terminal is fully initialized and ready.
        /// </summary>
        public event EventHandler Ready;

        /// <summary>
        /// Event fired when a start was refused over its Claude profile (ticket c8ee0eec): no process
        /// exists and <see cref="Ready"/> is not raised. The owner returns the pane to its start screen
        /// and releases whatever it registered for the launch. Raised after the refusal has been shown,
        /// and posted to the message loop, so a caller still inside its own start sequence finishes
        /// first. NOT raised for any other start failure.
        /// </summary>
        public event EventHandler StartFailed;

        /// <summary>
        /// Event fired when the WebView2/xterm.js renderer is initialized (before shell starts).
        /// </summary>
        public event EventHandler RendererReady;

        /// <summary>
        /// Gets whether the terminal process is currently running.
        /// </summary>
        public bool IsRunning => _terminal != null && _terminal.IsRunning;

        /// <summary>
        /// Gets the underlying ConPTY terminal instance for direct I/O access.
        /// Used by TerminalStreamService for WebSocket streaming.
        /// </summary>
        public ConPtyTerminal ConPty => _terminal;

        /// <summary>
        /// Gets whether the WebView2/xterm.js renderer is initialized and ready for input.
        /// </summary>
        public bool IsRendererReady => _renderer?.IsInitialized ?? false;

        /// <summary>
        /// Gets the current terminal title.
        /// </summary>
        public string TerminalTitle => _terminalTitle;

        public TerminalControl()
        {
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            // Create WebView2-based renderer
            _renderer = new WebViewTerminalRenderer
            {
                Dock = DockStyle.Fill,
                Name = "terminalRenderer"
            };

            // Subscribe to renderer events
            _renderer.Initialized += OnRendererInitialized;
            _renderer.TerminalResized += OnRendererResized;
            _renderer.DataReceived += OnRendererDataReceived;
            _renderer.TitleChanged += OnRendererTitleChanged;
            _renderer.FontSizeChanged += OnRendererFontSizeChanged;
            _renderer.EscapeKeyPressed += OnRendererEscapeKeyPressed;
            _renderer.ShiftTabKeyPressed += OnRendererShiftTabKeyPressed;
            _renderer.CtrlEnterKeyPressed += OnRendererCtrlEnterKeyPressed;
            _renderer.AltVKeyPressed += OnRendererAltVKeyPressed;
            _renderer.ContextMenuRequested += OnRendererContextMenuRequested;
            _renderer.ContextMenuDismissRequested += OnRendererContextMenuDismissRequested;
            _renderer.ReturnToStartScreenRequested += OnRendererReturnToStartScreenRequested;
            _renderer.TerminalClicked += OnRendererTerminalClicked;
            _renderer.KeyboardInput += OnRendererKeyboardInput;

            Controls.Add(_renderer);

            BackColor = Color.FromArgb(30, 30, 30);
            Name = "TerminalControl";
            Size = new Size(640, 400);

            ResumeLayout(false);
        }

        /// <summary>
        /// Called when WebView2/xterm.js is fully initialized and ready.
        /// </summary>
        private void OnRendererInitialized(object sender, EventArgs e)
        {
            // Always fire RendererReady when WebView2 is initialized
            RendererReady?.Invoke(this, EventArgs.Empty);

            if (_pendingStart)
            {
                _pendingStart = false;
                DoStart(_pendingWorkingDir, _pendingDocId, _pendingTerminalName, _pendingAutoRunCommand, _pendingSpawnerName, _pendingProjectId, _pendingIsTeamLead, _pendingGatewayProfile, _pendingTaskWorktreePath, _pendingLaunchNonce, _pendingClaudeProfile, _pendingLaunchKind);
            }
        }

        /// <summary>
        /// Starts the terminal with the specified working directory.
        /// </summary>
        /// <param name="workingDirectory">Initial working directory</param>
        /// <param name="docId">Document ID for MCP push notifications</param>
        /// <param name="terminalName">Pre-registered terminal name for MCP (null if not pre-registered)</param>
        /// <param name="autoRunCommand">Command to run automatically after shell starts (e.g., "claude -r session_id")</param>
        /// <param name="projectId">Project ID for context injection (sets MULTITERMINAL_PROJECT_ID env var)</param>
        /// <param name="isTeamLead">Whether this terminal is a team lead (sets MULTITERMINAL_TEAM_LEAD env var)</param>
        /// <param name="claudeProfile">The resolved Claude Code config profile for this launch (ticket c8ee0eec). Null means Default.</param>
        public void Start(string workingDirectory = null, string docId = null, string terminalName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, string taskWorktreePath = null, string launchNonce = null, Models.ClaudeProfile claudeProfile = null, MultiTerminal.Terminal.TerminalLaunchKind launchKind = MultiTerminal.Terminal.TerminalLaunchKind.Normal)
        {
            if (_terminal != null && _terminal.IsRunning)
            {
                Stop();
            }

            // If renderer is initialized, start immediately
            if (_renderer.IsInitialized)
            {
                DoStart(workingDirectory, docId, terminalName, autoRunCommand, spawnerName, projectId, isTeamLead, gatewayProfile, taskWorktreePath, launchNonce, claudeProfile, launchKind);
            }
            else
            {
                // Defer until WebView2 is initialized
                _pendingStart = true;
                _pendingWorkingDir = workingDirectory;
                _pendingDocId = docId;
                _pendingTerminalName = terminalName;
                _pendingAutoRunCommand = autoRunCommand;
                _pendingSpawnerName = spawnerName;
                _pendingProjectId = projectId;
                _pendingIsTeamLead = isTeamLead;
                _pendingGatewayProfile = gatewayProfile;
                _pendingTaskWorktreePath = taskWorktreePath;
                _pendingLaunchNonce = launchNonce;
                _pendingClaudeProfile = claudeProfile;
                _pendingLaunchKind = launchKind;
            }
        }

        private void OnRendererFontSizeChanged(object sender, FontSizeChangedEventArgs e)
        {
            FontSizeChanged?.Invoke(this, e);
        }

        private void DoStart(string workingDirectory, string docId = null, string terminalName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, string taskWorktreePath = null, string launchNonce = null, Models.ClaudeProfile claudeProfile = null, MultiTerminal.Terminal.TerminalLaunchKind launchKind = MultiTerminal.Terminal.TerminalLaunchKind.Normal)
        {
            // Reset Claude Code detection so the event fires again for this new session. Only a pane
            // whose launch command starts Claude is armed now; a plain shell arms when `claude` is typed.
            _startupDetector.Reset(ClaudeStartupDetector.IsClaudeLaunchLine(autoRunCommand));

            // Use size from renderer. Trust xterm.js as the source of truth — the post-fit
            // `ready` message has already populated VisibleCols/VisibleRows by the time
            // OnRendererInitialized fires. The Math.Max(1, ...) guard is only against 0/negative;
            // an earlier Math.Max(80, ...) / Math.Max(24, ...) floor here lied to ConPTY when
            // xterm.js had fitted to <80 cols, producing a permanent col-mismatch that surfaced as
            // stray characters in the rendered output until a layout reflow forced a real resize.
            _cols = Math.Max(1, _renderer.VisibleCols);
            _rows = Math.Max(1, _renderer.VisibleRows);

            _debugLogService?.Info("TerminalControl", $"DoStart: launching ConPTY at {_cols}x{_rows} (renderer reported {_renderer.VisibleCols}x{_renderer.VisibleRows})");

            // Apply theme
            _renderer.SetTheme(_pendingTheme);

            // Create and start terminal
            _terminal = new ConPtyTerminal { DebugLogService = _debugLogService, QuietStart = QuietStart, SubagentModel = SubagentModel };
            _terminal.DataReceived += OnTerminalDataReceived;
            _terminal.ProcessExited += OnTerminalProcessExited;

            try
            {
                _terminal.Start(_cols, _rows, null, workingDirectory, docId, terminalName, autoRunCommand, spawnerName, projectId, isTeamLead, gatewayProfile, taskWorktreePath, launchNonce, claudeProfile, launchKind);
            }
            catch (Exception ex)
            {
                var failure = TerminalStartFailure.Describe(ex);
                if (failure.IsClaudeProfileRefusal)
                {
                    // Nothing was started. Drop the half-built terminal so it cannot be written to.
                    try { Stop(); }
                    catch (Exception stopEx) { _debugLogService?.Error("TerminalControl", $"Cleanup after a refused start failed: {stopEx.Message}"); }
                }

                MessageBox.Show(failure.Message, failure.Title, MessageBoxButtons.OK, failure.IsClaudeProfileRefusal ? MessageBoxIcon.Warning : MessageBoxIcon.Error);

                if (!failure.RaisesReady)
                {
                    // Posted, not raised inline: DoStart can run inside the owner's own StartTerminal,
                    // which must finish before the pane is taken back to its start screen.
                    if (IsHandleCreated && !IsDisposed)
                        BeginInvoke(new Action(() => StartFailed?.Invoke(this, EventArgs.Empty)));
                    else
                        StartFailed?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            if (IsInActivePane())
                _renderer.Focus();
            Ready?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Whether this terminal's pane is the dock panel's active pane, decided when the start runs
        /// (task 2be35d18). A new pane's start is deferred until its WebView2 is ready, about a second
        /// later; focusing it unconditionally then moved the cursor out of whatever pane the Owner was
        /// typing in by that time. A terminal outside a dock panel (the Oracle window) always focuses.
        /// A pane in a floating window counts when it is the active content: a floated pane is never
        /// the active document (GH #74).
        /// </summary>
        private bool IsInActivePane()
        {
            var content = FindForm() as WeifenLuo.WinFormsUI.Docking.DockContent;
            var dockPanel = content?.DockPanel;
            return dockPanel == null
                || ReferenceEquals(MultiTerminal.Docking.GridLayoutManager.ActiveTerminalOrDocument(dockPanel), content);
        }

        /// <summary>
        /// Stops the terminal process.
        /// </summary>
        public void Stop()
        {
            if (_terminal != null)
            {
                _terminal.DataReceived -= OnTerminalDataReceived;
                _terminal.ProcessExited -= OnTerminalProcessExited;
                _terminal.Dispose();
                _terminal = null;
            }
        }

        /// <summary>
        /// Sends text to the terminal.
        /// </summary>
        public void Write(string text)
        {
            _terminal?.Write(text);
        }

        /// <summary>
        /// Sends raw bytes to the terminal.
        /// </summary>
        public void Write(byte[] data)
        {
            _terminal?.Write(data);
        }

        /// <summary>
        /// Pastes the clipboard through xterm.js (bracketed paste) — the same path as Ctrl+V and
        /// right-click. Use this, not <see cref="Write(string)"/>, for a user paste (GH #24).
        /// </summary>
        public void PasteFromClipboard()
        {
            _renderer?.PasteFromClipboard();
        }

        /// <summary>
        /// Tells the renderer the context menu is open/closed so Esc dismisses it without reaching
        /// the app.
        /// </summary>
        public void SetContextMenuOpen(bool open)
        {
            _renderer?.SetContextMenuOpen(open);
        }

        /// <summary>
        /// Injects text input into the terminal and submits it.
        /// Uses xterm.js JavaScript injection for the Enter key to work with apps
        /// like Claude Code that detect programmatic input differently.
        /// Returns a Task that completes when the Enter key has been acknowledged by JS.
        /// Large messages (>500 bytes) are chunked with markers to prevent PowerShell paste mode,
        /// except a slash command, which is one submission cut to 500 bytes (see <see cref="InjectionChunking"/>).
        /// </summary>
        /// <param name="text">The text to inject.</param>
        /// <returns>A Task that completes when injection is finished. Returns true if successful.</returns>
        public async Task<bool> InjectInputAsync(string text)
        {
            LogTrace($"InjectInputAsync called, text length={text?.Length ?? 0}");

            if (string.IsNullOrEmpty(text) || _terminal == null)
            {
                LogTrace("InjectInputAsync: early return (text empty or terminal null)");
                return false;
            }

            List<string> submissions = InjectionChunking.Plan(text, out int? truncatedFromBytes);
            if (truncatedFromBytes is int originalBytes)
            {
                _debugLogService?.Warning("TerminalControl",
                    $"InjectInputAsync: slash command of {originalBytes} bytes cut to {InjectionChunking.MaxChunkBytes} and sent as one submission (a chunked command would not run)");
            }

            if (submissions.Count == 1)
            {
                LogTrace("InjectInputAsync: using single mode");
                return await InjectSingleInputAsync(submissions[0]);
            }

            LogTrace($"InjectInputAsync: using chunked mode ({Encoding.UTF8.GetByteCount(text)} bytes into {submissions.Count} chunks)");
            return await InjectChunkedInputAsync(submissions);
        }

        /// <summary>
        /// Injects a single chunk of text (no chunking).
        /// </summary>
        private async Task<bool> InjectSingleInputAsync(string text)
        {
            LogTrace("InjectSingleInputAsync called");

            if (string.IsNullOrEmpty(text) || _terminal == null)
            {
                LogTrace("InjectSingleInputAsync: early return (text empty or terminal null)");
                return false;
            }

            // Write text WITHOUT newline (text appears in prompt field)
            LogTrace("Writing text to ConPTY pipe (no newline)...");
            _terminal.Write(text);
            LogTrace("Text written, now triggering Enter via xterm.js...");

            // Small delay to let text appear in prompt
            try
            {
                await System.Threading.Tasks.Task.Delay(50);
                LogTrace("Delay completed, checking terminal state...");
            }
            catch (Exception ex)
            {
                LogTrace($"Task.Delay failed: {ex.Message}");
                return false;
            }

            if (IsDisposed)
            {
                LogTrace("InjectSingleInputAsync: early return (disposed)");
                return false;
            }

            if (_renderer == null)
            {
                LogTrace("InjectSingleInputAsync: early return (renderer is null)");
                return false;
            }

            // Trigger Enter key through xterm.js to submit the input to Claude Code
            try
            {
                LogTrace("Calling SendEnterViaXtermAsync...");
                bool enterSuccess = await _renderer.SendEnterViaXtermAsync();
                LogTrace($"SendEnterViaXtermAsync completed with result: {enterSuccess}");

                // Check if Enter key was successfully sent
                if (!enterSuccess)
                {
                    LogTrace("InjectSingleInputAsync: Enter key failed (terminal not initialized)");
                    return false;
                }
            }
            catch (Exception ex)
            {
                LogTrace($"SendEnterViaXtermAsync threw exception: {ex.Message}");
                return false;
            }

            // Small delay to let Enter key be processed
            await System.Threading.Tasks.Task.Delay(100);

            LogTrace("InjectSingleInputAsync completed successfully");
            return true;
        }

        /// <summary>
        /// Sends only the Enter key via xterm.js without writing any text.
        /// Used to retry Enter submission when text was already written to the terminal.
        /// </summary>
        public async Task<bool> SendEnterAsync()
        {
            LogTrace("SendEnterAsync called");

            if (IsDisposed || _renderer == null)
            {
                LogTrace("SendEnterAsync: early return (disposed or renderer null)");
                return false;
            }

            try
            {
                bool enterSuccess = await _renderer.SendEnterViaXtermAsync();
                LogTrace($"SendEnterAsync completed with result: {enterSuccess}");

                if (enterSuccess)
                {
                    await System.Threading.Tasks.Task.Delay(100);
                }

                return enterSuccess;
            }
            catch (Exception ex)
            {
                LogTrace($"SendEnterAsync threw exception: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Types text into the terminal character-by-character via xterm.js.
        /// Mimics real keyboard typing to avoid paste detection.
        /// </summary>
        /// <returns>Completes when the text has been typed (ticket f7b472c9); MT paces it, not a page timer.</returns>
        public Task TypeInput(string text, string lineEnding = "cr", int charDelayMs = 15)
        {
            LogTrace($"TypeInput: charDelay={charDelayMs}ms, lineEnding={lineEnding}, text=\"{text}\"");
            return _renderer?.TypeInputViaXterm(text, lineEnding, charDelayMs) ?? Task.CompletedTask;
        }

        /// <summary>
        /// Injects large text already split by <see cref="InjectionChunking.Plan"/>.
        /// Each chunk (carrying its [n/total] prefix) is sent as a separate message.
        /// </summary>
        private async Task<bool> InjectChunkedInputAsync(List<string> chunks)
        {
            var totalChunks = chunks.Count;

            for (int i = 0; i < totalChunks; i++)
            {
                var success = await InjectSingleInputAsync(chunks[i]);
                if (!success)
                {
                    LogTrace($"Chunk {i + 1}/{totalChunks} failed to inject");
                    return false;
                }

                // Delay between chunks to allow processing
                if (i < totalChunks - 1)
                {
                    await System.Threading.Tasks.Task.Delay(100);
                }
            }

            return true;
        }

        /// <summary>
        /// Injects text input into the terminal and submits it (fire-and-forget version).
        /// For backward compatibility - prefer InjectInputAsync for new code.
        /// </summary>
        /// <param name="text">The text to inject.</param>
        /// <returns>True for backward compatibility (actual result is discarded).</returns>
        /// <summary>
        /// Sends Ctrl+C to interrupt the current process.
        /// </summary>
        public void SendCtrlC()
        {
            _terminal?.SendCtrlC();
        }

        /// <summary>
        /// Clears the terminal screen.
        /// </summary>
        public void Clear()
        {
            _renderer?.Clear();
        }

        /// <summary>
        /// Called when xterm.js receives user input (keyboard data).
        /// Forwards the input to the ConPTY terminal.
        /// </summary>
        private void OnRendererDataReceived(byte[] data)
        {
            if (_terminal != null && _terminal.IsRunning)
            {
                _terminal.Write(data);
            }

            if (CountsAsUserInput(data))
            {
                LastUserInputUtc = DateTime.UtcNow;
            }

            // Buffer input characters to detect slash commands
            BufferInputForSlashDetection(data);

            try
            {
                for (int n = _promptSubmit.Feed(data); n > 0; n--)
                    PromptSubmitted?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalControl", $"PromptSubmitted handler error: {ex.Message}");
            }
        }

        /// <summary>
        /// Whether <paramref name="data"/> could put text in the input line: anything but a terminal
        /// report (<see cref="IsTerminalReport"/>) or a lone carriage return. A lone Enter submits what is
        /// already there; on an empty line it does nothing. Excluding it is what lets MT's own injected
        /// Enters (the /compact's, the continue prompt's) pass without a timing window, while a single
        /// typed character still counts (pipeline runs 3-4).
        /// </summary>
        internal static bool CountsAsUserInput(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            if (data.Length == 1 && data[0] == 0x0D) return false;
            return !IsTerminalReport(data);
        }

        /// <summary>
        /// True for data xterm.js sends on its own rather than for a key or a paste: focus reports
        /// (ESC [ I, ESC [ O) and mouse reports (ESC [ &lt;, ESC [ M).
        /// </summary>
        internal static bool IsTerminalReport(byte[] data)
        {
            if (data.Length < 3 || data[0] != 0x1B || data[1] != (byte)'[') return false;
            byte kind = data[2];
            return (data.Length == 3 && (kind == (byte)'I' || kind == (byte)'O')) || kind == (byte)'<' || kind == (byte)'M';
        }

        /// <summary>
        /// Event fired when Claude Code is detected running in this terminal.
        /// </summary>
        public event EventHandler ClaudeCodeDetected;

        private readonly ClaudeStartupDetector _startupDetector = new ClaudeStartupDetector();

        // Slash command interception: buffer user input to detect commands like /clear
        private readonly StringBuilder _inputLineBuffer = new StringBuilder();
        private bool _inEscapeSequence; // true immediately after ESC, before we know the sequence type
        private bool _inCsiSequence;    // true inside a CSI sequence (ESC[ ... final_byte)

        // Separate from _inputLineBuffer on purpose (task 3d51315b): that buffer is for slash-command
        // matching and is cleared by every escape sequence (an arrow key, a bracketed paste's own
        // markers) and past 200 characters, so it reads empty for a pasted or long reply.
        private readonly PromptSubmitDetector _promptSubmit = new PromptSubmitDetector();

        /// <summary>
        /// The person submitted a prompt (task 3d51315b); the rules are <see cref="PromptSubmitDetector"/>'s.
        /// </summary>
        public event EventHandler PromptSubmitted;

        /// <summary>
        /// Buffers user input characters and checks for slash commands on Enter.
        /// Skips CSI escape sequences (e.g. mouse tracking: ESC[&lt;35;27;15M) so they
        /// don't pollute the buffer and break slash command matching.
        /// </summary>
        private void BufferInputForSlashDetection(byte[] data)
        {
            try
            {
                for (int i = 0; i < data.Length; i++)
                {
                    byte b = data[i];

                    // While inside a CSI sequence (ESC[...), consume until final byte (0x40-0x7E)
                    if (_inCsiSequence)
                    {
                        if (b >= 0x40 && b <= 0x7E) // Final byte terminates CSI
                            _inCsiSequence = false;
                        continue;
                    }

                    // After ESC, determine sequence type
                    if (_inEscapeSequence)
                    {
                        _inEscapeSequence = false;
                        if (b == 0x5B) // '[' — CSI introducer, enter CSI mode
                        {
                            _inCsiSequence = true;
                            continue;
                        }
                        continue; // Two-byte escape (e.g., ESC O), just skip
                    }

                    if (b == 0x0D) // Enter (CR)
                    {
                        string line = _inputLineBuffer.ToString().Trim();
                        _inputLineBuffer.Clear();

                        string disarmLog = _startupDetector.NotifyLineSubmitted(line);
                        if (disarmLog != null) LogTrace(disarmLog);

                        if (line.Equals("/clear", StringComparison.OrdinalIgnoreCase))
                        {
                            OnSlashClearDetected();
                        }
                    }
                    else if (b == 0x7F || b == 0x08) // Backspace / DEL
                    {
                        if (_inputLineBuffer.Length > 0)
                            _inputLineBuffer.Length--;
                    }
                    else if (b == 0x1B) // ESC — start of escape sequence
                    {
                        _inEscapeSequence = true;
                        _inputLineBuffer.Clear();
                    }
                    else if (b == 0x03) // Ctrl+C — reset buffer
                    {
                        _inputLineBuffer.Clear();
                    }
                    else if (b >= 0x20 && b < 0x7F) // Printable ASCII
                    {
                        _inputLineBuffer.Append((char)b);
                        // Safety: don't let buffer grow unbounded
                        if (_inputLineBuffer.Length > 200)
                            _inputLineBuffer.Clear();
                    }
                }
            }
            catch (Exception ex)
            {
                _debugLogService?.Error("TerminalControl", $"Input buffer error: {ex.Message}");
            }
        }

        /// <summary>
        /// Quiet start for the NEXT <see cref="Start"/> and for /clear in this session (GitHub #34, task
        /// e0fa9d90). Set by TerminalDocument.StartTerminal from <see cref="TerminalRoles.IsQuietStart"/>
        /// before every launch, so a reused pane never keeps a previous project's value.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool QuietStart { get; set; }

        /// <summary>
        /// The subagent model for the NEXT <see cref="Start"/> (ticket b0d2f090); set by
        /// TerminalDocument.StartTerminal before every launch, null for none.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string SubagentModel { get; set; }

        private readonly CompactContinueGate _compactContinueGate = new CompactContinueGate();

        /// <summary>
        /// Marks this pane's next compaction as agent-requested, so it is followed by a continue prompt
        /// (ticket c0ebcfd4). Called when MT submits a <c>compact_my_context</c> request.
        /// </summary>
        public void ArmCompactContinue()
        {
            CompactArmedUtc = DateTime.UtcNow;
            _compactContinueGate.Arm(CompactArmedUtc.Value);
            LogTrace("compact-continue armed");
        }

        /// <summary>Withdraws the request because its /compact submission failed.</summary>
        public void DisarmCompactContinue()
        {
            _compactContinueGate.Disarm();
            LogTrace("compact-continue disarmed (the /compact submission failed)");
        }

        /// <summary>
        /// When the latest continue request was armed, just before its <c>/compact</c> was injected, or
        /// null. Keystrokes after it mean someone is using the input line, which accepts typing during
        /// the compaction. The injected Enter is a lone carriage return, which
        /// <see cref="CountsAsUserInput"/> excludes, so no timing window is needed to step over it.
        /// </summary>
        public DateTime? CompactArmedUtc { get; private set; }

        /// <summary>
        /// True while MT's record of the input line holds characters someone typed since the last
        /// Enter, Esc or Ctrl+C (<see cref="BufferInputForSlashDetection"/>). A heuristic: it does not
        /// see Ctrl+U or a recalled history entry. UI thread.
        /// </summary>
        public bool InputLineHasTypedText => _inputLineBuffer.Length > 0;

        /// <summary>The plugin's PreCompact hook reported a compaction starting in this pane.</summary>
        public void NoteCompactionStarting(bool manual)
        {
            LastCompactionStartingUtc = DateTime.UtcNow;
            _compactContinueGate.NoteCompactionStarting(manual);
        }

        /// <summary>
        /// When the plugin's PreCompact hook last reported a compaction starting in this pane (manual or
        /// automatic), or null. Proof that an injected /compact went in (ticket 354f1efa).
        /// </summary>
        public DateTime? LastCompactionStartingUtc { get; private set; }

        /// <summary>
        /// Types an agent-requested slash command and presses Enter ONLY if nobody typed in the pane since just
        /// before the text was written (ticket 354f1efa; the sequence is <see cref="GuardedSubmit"/>'s). The
        /// check and the Enter are one step in the page (<c>terminalSendEnterIfNoInputSince</c>), so a keystroke
        /// cannot slip between them: an Owner who starts typing during the settle keeps their text unsent.
        /// UI thread.
        /// </summary>
        internal async Task<GuardedSubmitResult> InjectAndSubmitUnlessTypedAsync(string text, int enterSettleMs)
        {
            if (IsDisposed || _terminal == null || _renderer == null || string.IsNullOrEmpty(text))
            {
                return new GuardedSubmitResult(GuardedSubmitOutcome.Failed, null);
            }

            List<string> submissions = InjectionChunking.Plan(text, out int? truncatedFromBytes);
            if (truncatedFromBytes is int originalBytes)
            {
                _debugLogService?.Warning("TerminalControl",
                    $"InjectAndSubmitUnlessTypedAsync: slash command of {originalBytes} bytes cut to {InjectionChunking.MaxChunkBytes}");
            }

            if (submissions.Count != 1)
            {
                return new GuardedSubmitResult(GuardedSubmitOutcome.Failed, null);
            }

            return await GuardedSubmit.RunAsync(
                submissions[0],
                enterSettleMs,
                ReadInputEpochAsync,
                written => _terminal.Write(written),
                ms => Task.Delay(ms),
                SendEnterUnlessTypedSinceAsync);
        }

        /// <summary>The page's count of keystrokes and pastes a person sent (ticket 354f1efa), or null when it cannot be read.</summary>
        private async Task<long?> ReadInputEpochAsync()
        {
            if (IsDisposed || _renderer == null)
            {
                return null;
            }

            return await _renderer.ReadInputEpochAsync();
        }

        /// <summary>
        /// Presses Enter only if nobody typed in the pane since <paramref name="epoch"/> was read (ticket 354f1efa):
        /// true sent, false withheld (someone typed), null unknown (the page could not be asked). UI thread.
        /// </summary>
        internal async Task<bool?> SendEnterUnlessTypedSinceAsync(long epoch)
        {
            if (IsDisposed || _renderer == null)
            {
                return null;
            }

            return await _renderer.SendEnterIfNoInputSinceAsync(epoch);
        }

        /// <summary>
        /// The screen text from <paramref name="rowsAbove"/> rows above the cursor down to the cursor row, one
        /// line per row, or null when it cannot be read (ticket 354f1efa). UI thread.
        /// </summary>
        public async Task<string> ReadScreenNearCursorAsync(int rowsAbove)
        {
            if (IsDisposed || _renderer == null)
            {
                return null;
            }

            try
            {
                return await _renderer.ReadRowsNearCursorAsync(rowsAbove);
            }
            catch (Exception ex)
            {
                LogTrace($"ReadScreenNearCursorAsync failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// True once per <see cref="ArmCompactContinue"/>, within <see cref="CompactContinueGate.Expiry"/>,
        /// after a manual compaction. False for a compaction nobody asked MT to follow up.
        /// </summary>
        public bool TryConsumeCompactContinue() => _compactContinueGate.TryConsume(DateTime.UtcNow);

        /// <summary>
        /// When a person last typed into this pane (any keyboard data from xterm.js, pastes and arrow
        /// keys included, except focus and mouse reports), or null. Text MT types through
        /// <see cref="TypeInput"/> and the Enter of <see cref="SendEnterAsync"/> also arrive this way, so a
        /// caller must read it relative to its own typing; a prompt whose typing outlasts
        /// <see cref="TypeAndSubmitAsync"/>'s estimate reads as later input.
        /// </summary>
        public DateTime? LastUserInputUtc { get; private set; }

        /// <summary>
        /// Types <paramref name="text"/> and Enter through xterm.js's typing queue, the same path the
        /// post-/clear "initializing..." uses, and waits for the typing to finish.
        /// </summary>
        public async Task TypeAndSubmitAsync(string text, int charDelayMs = 20)
        {
            // Waits for the typing itself (ticket f7b472c9), so a caller timing what follows starts from the Enter,
            // not from the first character; the old length x delay estimate ran short once MT paced the typing.
            await TypeInput(text, "cr", charDelayMs);
        }

        /// <summary>True while the pane has a running process and a live renderer.</summary>
        public bool IsLiveForInjection => !_isDisposed && _terminal != null && _terminal.IsRunning && IsRendererReady;

        // Dedupe window so the hook-driven path and the keystroke fallback can't both
        // inject "initializing..." for a single /clear (task be599e08).
        private const int ClearInjectDedupeWindowMs = 5000;
        private DateTime _lastClearInjectUtc = DateTime.MinValue;
        private readonly object _clearInjectLock = new object();

        // What clear_my_context asked to carry into the fresh session (ticket cc2e51ff). Guarded by _clearInjectLock.
        private readonly ClearContinueNote _clearContinue = new ClearContinueNote();

        /// <summary>
        /// Whether MT holds its own messages to this pane because an agent's <c>/clear</c> is on the way (ticket
        /// f7b472c9). MainForm begins it at the request; the clear and its post-clear prompt end it.
        /// </summary>
        public ClearMessageHold MessageHold { get; } = new ClearMessageHold();

        /// <summary>
        /// Keystroke fallback: called when BufferInputForSlashDetection sees the user type
        /// "/clear". The PRIMARY trigger is now the SessionStart(source=clear) hook →
        /// POST /api/terminals/inject → TriggerClearSessionStart("hook") (task be599e08),
        /// because sniffing the raw keystroke stream is fragile (slash-menu autocomplete,
        /// mouse-mode CSI sequences, chunk/parser desync). Both routes funnel through the
        /// same deduped trigger so they cannot double-inject.
        /// </summary>
        private void OnSlashClearDetected()
        {
            TriggerClearSessionStart("keystroke", "initializing...");
        }

        /// <summary>
        /// Single entry point for the post-/clear injection that gives the cleared Claude
        /// session a turn so it auto-runs /multiterminal:session-start. Called by BOTH the
        /// hook-driven REST path (source "hook") and the keystroke fallback (source
        /// "keystroke"); deduped within <see cref="ClearInjectDedupeWindowMs"/> so the two
        /// can't double-fire for one /clear (task be599e08).
        /// </summary>
        public void TriggerClearSessionStart(string source, string text = "initializing...")
        {
            string note;
            lock (_clearInjectLock)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastClearInjectUtc).TotalMilliseconds < ClearInjectDedupeWindowMs)
                {
                    LogTrace($"/clear session-start injection skipped (dedupe, source={source})");
                    return;
                }

                _lastClearInjectUtc = now;
                // The note clear_my_context left for this clear (ticket cc2e51ff), taken once, here, so the two
                // paths cannot both carry it. Only the hook path delivers it: an agent's /clear is written to the
                // ConPTY directly and never reaches the keystroke detector, so a keystroke trigger is a /clear
                // somebody TYPED, which is not the clear the note was left for. It drops the note.
                note = _clearContinue.TryTake(now);
                if (note != null && !ClearContinueNote.SourceMayDeliver(source))
                {
                    LogTrace("/clear continue note dropped: this /clear was typed in the pane, not the agent's");
                    note = null;
                }
            }

            MessageHold.ClearRan(DateTime.UtcNow);
            LogTrace($"/clear session-start injection triggered (source={source}{(note == null ? string.Empty : $", with a continue note of {note.Length} chars")})");
            _ = InjectInitializingAfterClearAsync(text, note);
        }

        /// <summary>
        /// Holds the text an agent passed to <c>clear_my_context</c> as <c>continueWith</c>, for this pane's next
        /// post-clear prompt (ticket cc2e51ff). Called just before its <c>/clear</c> is typed. Blank clears it.
        /// </summary>
        public void ArmClearContinue(string text)
        {
            lock (_clearInjectLock)
            {
                _clearContinue.Arm(text, DateTime.UtcNow);
            }
        }

        /// <summary>The held continue note's <c>/clear</c> was typed; only from now may a trigger take it (ticket cc2e51ff).</summary>
        public void NoteClearContinueTyped()
        {
            lock (_clearInjectLock)
            {
                _clearContinue.NoteClearTyped(DateTime.UtcNow);
            }
        }

        /// <summary>Drops a held continue note: its <c>/clear</c> could not be typed (ticket cc2e51ff).</summary>
        public void DisarmClearContinue()
        {
            lock (_clearInjectLock)
            {
                _clearContinue.Arm(null, DateTime.UtcNow);
            }
        }

        /// <summary>
        /// Flushes the now-frozen session's memory/lineage, waits for the renderer to settle
        /// after the /clear transition, then injects <paramref name="text"/> to trigger the
        /// session-start flow. Funneled through <see cref="TriggerClearSessionStart"/>.
        /// </summary>
        private async Task InjectInitializingAfterClearAsync(string text, string note = null)
        {
            // Flush session memory for this project (old session file is now frozen)
            FlushSessionMemoryAsync();

            // Also sync the old session into session_lineage immediately
            // (don't wait 30 seconds for the periodic timer)
            SyncSessionLineageAsync();

            // Wait for Claude Code to process /clear (it's instant, but give the UI a moment)
            await Task.Delay(1500);

            if (_isDisposed || _terminal == null || !_terminal.IsRunning)
            {
                LogTrace($"/clear injection aborted: terminal not running (disposed={_isDisposed}, terminal={(_terminal == null ? "null" : "ok")}, running={_terminal?.IsRunning ?? false}){(note == null ? string.Empty : "; its continue note was lost")}");
                return;
            }

            // Wait for renderer to be ready (may be briefly unavailable during /clear transition)
            int waitedMs = 0;
            while (!IsRendererReady && waitedMs < 3000)
            {
                await Task.Delay(100);
                waitedMs += 100;
            }

            if (!IsRendererReady)
            {
                LogTrace($"/clear injection failed: renderer not ready after {waitedMs}ms (renderer={(_renderer == null ? "null" : "not initialized")}){(note == null ? string.Empty : "; its continue note was lost")}");
                return;
            }

            // Quiet start (GitHub #34): the session/lineage flush above still runs, but nothing is typed and no
            // session-start runs, EXCEPT an agent's continue note (ticket cc2e51ff), typed on its own with a plain
            // "your context was cleared" head instead of the hook's text.
            text = ClearContinueNote.PromptAfterClear(text, note, QuietStart);
            if (text == null)
            {
                MessageHold.Typed(DateTime.UtcNow, TimeSpan.Zero);
                LogTrace("/clear injection skipped: quiet start");
                return;
            }

            LogTrace($"Injecting '{text}' after /clear to trigger session-start (renderer ready after {waitedMs}ms)");
            // Held messages wait until the whole prompt and its Enter are in (ticket f7b472c9): an upper bound now (a
            // .NET 20 ms delay can take ~31 ms), then the real end once the typing task completes.
            MessageHold.Typed(DateTime.UtcNow, TimeSpan.FromMilliseconds(60.0 * text.Length));
            await TypeInput(text, "cr", 20);
            MessageHold.Typed(DateTime.UtcNow, TimeSpan.Zero);
        }

        /// <summary>
        /// Calls the REST API to index session memory for this terminal's project.
        /// Fire-and-forget — does not block the /clear flow.
        /// </summary>
        private async void FlushSessionMemoryAsync()
        {
            if (string.IsNullOrEmpty(_pendingWorkingDir)) return;

            try
            {
                using var client = new System.Net.Http.HttpClient();
                client.Timeout = TimeSpan.FromSeconds(30);
                var json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    projectPath = _pendingWorkingDir,
                    terminalName = _pendingTerminalName ?? "Unknown"
                });
                using var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var response = await client.PostAsync("http://localhost:5050/api/session-memory/index-project", content);
                LogTrace($"Session memory flush after /clear: {(int)response.StatusCode}");
            }
            catch (Exception ex)
            {
                LogTrace($"Session memory flush failed (non-fatal): {ex.Message}");
            }
        }

        /// <summary>
        /// Calls the REST API to sync session lineage for this terminal's project.
        /// Fire-and-forget — ensures the previous session's lineage record is imported
        /// before the new session's session-start skill queries for it.
        /// </summary>
        private async void SyncSessionLineageAsync()
        {
            if (string.IsNullOrEmpty(_pendingWorkingDir)) return;

            try
            {
                using var client = new System.Net.Http.HttpClient();
                client.Timeout = TimeSpan.FromSeconds(30);
                var json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    projectPath = _pendingWorkingDir,
                    terminalName = _pendingTerminalName ?? "Unknown"
                });
                using var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var response = await client.PostAsync("http://localhost:5050/api/session-lineage/sync-project", content);
                LogTrace($"Session lineage sync after /clear: {(int)response.StatusCode}");
            }
            catch (Exception ex)
            {
                LogTrace($"Session lineage sync failed (non-fatal): {ex.Message}");
            }
        }

        /// <summary>
        /// Called when ConPTY terminal outputs data.
        /// Forwards the data to xterm.js for display.
        /// </summary>
        private void OnTerminalDataReceived(byte[] data)
        {
            if (_isDisposed) return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(() => OnTerminalDataReceived(data)));
                }
                catch { }
                return;
            }

            _renderer?.WriteToTerminal(data);

            // Startup detection (the Claude Code banner) scans the
            // ACCUMULATED output buffer, NOT the current chunk: ConPTY delivers output in ~16ms
            // batches (ConPtyTerminal.FlushOutputQueue), so a multi-line TUI box routinely
            // straddles two chunks. Matching rules, buffer bounds and when detection stops all
            // live in ClaudeStartupDetector (task 00cdd389).
            if (_startupDetector.IsWatching)
            {
                try
                {
                    StartupScan scan = _startupDetector.Append(System.Text.Encoding.UTF8.GetString(data));

                    if (scan.DisarmLog != null)
                    {
                        LogTrace(scan.DisarmLog);
                    }

                    if (scan.BannerAnchor != null)
                    {
                        LogTrace("Claude Code banner detected (" + scan.BannerAnchor + ")");
                        ClaudeCodeDetected?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch { }
            }
        }

        private void OnTerminalProcessExited(object sender, EventArgs e)
        {
            if (_isDisposed) return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(() => OnTerminalProcessExited(sender, e)));
                }
                catch { }
                return;
            }

            // Only the CURRENT process's exit ends this control's session (task 19a26090, pipeline
            // Run 2: Codex security-auditor and cross-model adversary, same HIGH). The marshal above
            // is a BeginInvoke, and Stop() can only unsubscribe FUTURE events — it cannot recall one
            // already queued. So when the old process exits just before a relaunch ("Launch as…"
            // stops and restarts in one UI-thread pass), its exit arrives here AFTER Start() created
            // the replacement. Delivering it would send the NEW session home, unregister it, and
            // rotate its launch nonce away from the one its broker row and child already hold.
            // After Stop() _terminal is null or a newer instance, so an exit from any other instance
            // is stale and dropped. The rule lives in PaneLaunchLifecycle so it is tested (5e1dea4c).
            if (!MultiTerminal.Docking.PaneLaunchLifecycle.AcceptsExit(sender, _terminal))
            {
                _debugLogService?.Info("TerminalControl", "Dropped a queued exit from a terminal instance that has since been stopped or replaced (task 19a26090).");
                return;
            }

            ProcessExited?.Invoke(this, EventArgs.Empty);
        }

        private void OnRendererTitleChanged(object sender, TitleChangedEventArgs e)
        {
            if (_isDisposed) return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(() => OnRendererTitleChanged(sender, e)));
                }
                catch { }
                return;
            }

            _terminalTitle = e.Title;
            TitleChanged?.Invoke(this, new TerminalTitleChangedEventArgs(e.Title));
        }

        private void OnRendererResized(object sender, TerminalSizeEventArgs e)
        {
            if (e.Columns != _cols || e.Rows != _rows)
            {
                _cols = e.Columns;
                _rows = e.Rows;
                _terminal?.Resize(_cols, _rows);
            }
        }

        /// <summary>
        /// Handles ESC key from the renderer.
        /// </summary>
        private void OnRendererEscapeKeyPressed(object sender, EventArgs e)
        {
            // ESC is sent to terminal via DataReceived
        }

        /// <summary>
        /// Handles Shift+Tab from the renderer.
        /// </summary>
        private void OnRendererShiftTabKeyPressed(object sender, EventArgs e)
        {
            // Shift+Tab is sent to terminal via DataReceived
        }

        /// <summary>
        /// Handles Ctrl+Enter from the renderer.
        /// </summary>
        private void OnRendererCtrlEnterKeyPressed(object sender, EventArgs e)
        {
            // Send newline to terminal for Ctrl+Enter
            if (_terminal != null && _terminal.IsRunning)
            {
                _terminal.Write(new byte[] { 0x0A }); // LF
            }
        }

        /// <summary>
        /// Handles Alt+V from the renderer.
        /// Used for pasting images.
        /// </summary>
        private void OnRendererAltVKeyPressed(object sender, EventArgs e)
        {
            if (_terminal != null && _terminal.IsRunning)
            {
                // Alt+key in terminal is typically ESC followed by the key
                _terminal.Write(Encoding.ASCII.GetBytes("\x1bv"));
            }
        }

        /// <summary>
        /// Handles context menu request from the renderer.
        /// </summary>
        private void OnRendererContextMenuRequested(object sender, TerminalContextMenuEventArgs e)
        {
            ContextMenuRequested?.Invoke(this, e);
        }

        private void OnRendererContextMenuDismissRequested(object sender, EventArgs e)
        {
            ContextMenuDismissRequested?.Invoke(this, e);
        }

        private void OnRendererReturnToStartScreenRequested(object sender, System.ComponentModel.HandledEventArgs e)
        {
            ReturnToStartScreenRequested?.Invoke(this, e);
        }

        /// <summary>
        /// Handles terminal click from the renderer.
        /// </summary>
        private void OnRendererTerminalClicked(object sender, EventArgs e)
        {
            TerminalClicked?.Invoke(this, EventArgs.Empty);
        }

        private void OnRendererKeyboardInput(object sender, EventArgs e) => KeyboardInput?.Invoke(this, EventArgs.Empty);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _isDisposed = true;

                // Unsubscribe from renderer events
                if (_renderer != null)
                {
                    _renderer.Initialized -= OnRendererInitialized;
                    _renderer.TerminalResized -= OnRendererResized;
                    _renderer.DataReceived -= OnRendererDataReceived;
                    _renderer.TitleChanged -= OnRendererTitleChanged;
                    _renderer.FontSizeChanged -= OnRendererFontSizeChanged;
                    _renderer.EscapeKeyPressed -= OnRendererEscapeKeyPressed;
                    _renderer.ShiftTabKeyPressed -= OnRendererShiftTabKeyPressed;
                    _renderer.CtrlEnterKeyPressed -= OnRendererCtrlEnterKeyPressed;
                    _renderer.AltVKeyPressed -= OnRendererAltVKeyPressed;
                    _renderer.ContextMenuRequested -= OnRendererContextMenuRequested;
                    _renderer.ContextMenuDismissRequested -= OnRendererContextMenuDismissRequested;
                    _renderer.ReturnToStartScreenRequested -= OnRendererReturnToStartScreenRequested;
                    _renderer.TerminalClicked -= OnRendererTerminalClicked;
                    _renderer.KeyboardInput -= OnRendererKeyboardInput;
                }

                Stop();
                _renderer?.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Sets focus to the terminal renderer.
        /// </summary>
        public void FocusTerminal()
        {
            _renderer?.Focus();
        }

        /// <summary>
        /// Sets the font size.
        /// </summary>
        public void SetFontSize(float size)
        {
            _renderer?.SetFontSize(size);
        }

        /// <summary>
        /// Gets the current font size.
        /// </summary>
        public float GetFontSize()
        {
            return _renderer != null ? _renderer.FontSize : 10f;
        }

        /// <summary>
        /// Sets the terminal color theme.
        /// </summary>
        public void SetTheme(TerminalTheme theme)
        {
            _pendingTheme = theme;

            if (_renderer != null)
            {
                _renderer.SetTheme(theme);
            }
            BackColor = theme.Background;
        }

        /// <summary>
        /// Gets the current theme.
        /// </summary>
        public TerminalTheme CurrentTheme
        {
            get { return _renderer?.Theme ?? TerminalTheme.Dark; }
        }
    }

    /// <summary>
    /// What a failed terminal start tells the user and whether the pane still counts as started
    /// (ticket c8ee0eec). A Claude profile refusal (<see cref="Services.ClaudeProfileRefusedException"/>)
    /// shows its own message and nothing else, and the pane is NOT ready. Every other failure keeps the
    /// pseudo-console text with its Windows-version hint and, as before, still raises Ready.
    /// </summary>
    internal sealed record TerminalStartFailure(string Message, string Title, bool IsClaudeProfileRefusal)
    {
        /// <summary>Whether <c>TerminalControl.Ready</c> is still raised after this failure.</summary>
        public bool RaisesReady => !IsClaudeProfileRefusal;

        internal static TerminalStartFailure Describe(Exception ex) =>
            ex is Services.ClaudeProfileRefusedException
                ? new TerminalStartFailure(ex.Message, "Claude Profile", true)
                : new TerminalStartFailure(
                    "Failed to start terminal: " + ex?.Message + "\r\n\r\n" +
                    "Make sure you're running Windows 10 version 1809 or later.",
                    "Terminal Error",
                    false);
    }
}
