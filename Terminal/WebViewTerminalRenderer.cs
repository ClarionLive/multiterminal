using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MultiTerminal.Services;

namespace MultiTerminal.Terminal
{
    /// <summary>
    /// Event args for terminal size change.
    /// </summary>
    public class TerminalSizeEventArgs : EventArgs
    {
        public int Columns { get; }
        public int Rows { get; }
        public TerminalSizeEventArgs(int cols, int rows) { Columns = cols; Rows = rows; }
    }

    /// <summary>
    /// Event args for terminal title change.
    /// </summary>
    public class TitleChangedEventArgs : EventArgs
    {
        public string Title { get; }
        public TitleChangedEventArgs(string title) { Title = title; }
    }

    /// <summary>
    /// Event args for font size change.
    /// </summary>
    public class FontSizeChangedEventArgs : EventArgs
    {
        public float FontSize { get; }
        public FontSizeChangedEventArgs(float fontSize) { FontSize = fontSize; }
    }

    /// <summary>
    /// Event args for terminal context menu request.
    /// </summary>
    public class TerminalContextMenuEventArgs : EventArgs
    {
        public Point Location { get; }
        public string SelectedText { get; }
        public TerminalContextMenuEventArgs(Point location, string selectedText)
        {
            Location = location;
            SelectedText = selectedText;
        }
    }

    /// <summary>
    /// Terminal renderer using WebView2 and xterm.js.
    /// Provides a professional terminal experience with GPU-accelerated rendering.
    /// Uses a shared WebView2 environment for memory efficiency.
    /// </summary>
    public class WebViewTerminalRenderer : UserControl
    {
        private WebView2 _webView;
        private bool _isInitialized;
        private bool _isInitializing;

        // Host-side copy of the terminal menu's open state (SetContextMenuOpen), read by the Esc
        // handler below on the UI thread, so it needs no round trip to the page (11edbec4).
        // terminal.html keeps its own mirror of both (contextMenuOpen, swallowEscapeUntilKeyUp).
        private bool _contextMenuOpen;

        // Which Esc events are taken from the page once the menu is dismissed: the dismissing
        // press's auto-repeats and keyup too, with no time-based expiry (see EscapeMenuLatch).
        private readonly EscapeMenuLatch _escapeLatch = new EscapeMenuLatch();
        private TerminalTheme _theme = TerminalTheme.Dark;
        private float _fontSize = 10f;
        private int _cols = 80;
        private int _rows = 24;

        // Queue for data received before WebView2 is ready
        private readonly Queue<byte[]> _pendingData = new Queue<byte[]>();

        // Write batching to reduce WebView2 message flooding
        private readonly ConcurrentQueue<byte[]> _pendingWrites = new ConcurrentQueue<byte[]>();
        private volatile bool _writeScheduled;
        private readonly object _writeLock = new object();

        // Enter-key acknowledgment correlation (task f420feeb, census F2). The decision itself lives
        // in EnterAckRegistry, which is pure and therefore testable — this control cannot be
        // instantiated in a test. See that class for what the single shared field used to get wrong.
        private readonly EnterAckRegistry _enterAcks = new();

        // Output change tracking for Enter key retry mechanism
        private DateTime _lastOutputTime = DateTime.MinValue;
        private readonly object _outputTimeLock = new object();

        // Retry configuration for Enter key (configurable for testing)
        private int _maxEnterRetries = 8; // ~15 seconds total: 500ms + 1s + 2s + 4s + 8s
        private int _initialRetryDelayMs = 500;

        /// <summary>
        /// Debug log sink, wired by the owning TerminalControl. Null until wired, so all
        /// call sites use the null-conditional.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public DebugLogService DebugLogService { get; set; }

        /// <summary>
        /// Event fired when terminal data is received from user input.
        /// </summary>
        public event Action<byte[]> DataReceived;

        /// <summary>
        /// The person typed or pasted: raised only for what the page sends, never for text MT types itself.
        /// </summary>
        public event EventHandler KeyboardInput;

        /// <summary>
        /// Event fired when the terminal is resized (new column/row count).
        /// </summary>
        public event EventHandler<TerminalSizeEventArgs> TerminalResized;

        /// <summary>
        /// Event fired when font size changes.
        /// </summary>
        public event EventHandler<FontSizeChangedEventArgs> FontSizeChanged;

        /// <summary>
        /// Event fired when the terminal title changes.
        /// </summary>
        public event EventHandler<TitleChangedEventArgs> TitleChanged;

        /// <summary>
        /// Event fired when ESC key is pressed.
        /// </summary>
        public event EventHandler EscapeKeyPressed;

        /// <summary>
        /// Event fired when Shift+Tab is pressed.
        /// </summary>
        public event EventHandler ShiftTabKeyPressed;

        /// <summary>
        /// Event fired when Ctrl+Enter is pressed.
        /// </summary>
        public event EventHandler CtrlEnterKeyPressed;

        /// <summary>
        /// Event fired when Alt+V is pressed.
        /// </summary>
        public event EventHandler AltVKeyPressed;

        /// <summary>
        /// Event fired when a context menu is requested (right-click).
        /// </summary>
        public event EventHandler<TerminalContextMenuEventArgs> ContextMenuRequested;

        /// <summary>
        /// Event fired when Esc is pressed while the context menu is open; the host closes it.
        /// </summary>
        public event EventHandler ContextMenuDismissRequested;

        /// <summary>
        /// Event fired when Ctrl+Shift+H is pressed in this terminal; a host that returns this pane to
        /// its start screen sets Handled, and only then is the key kept from the page. See
        /// <see cref="IsReturnToStartScreenKey"/>.
        /// </summary>
        public event EventHandler<System.ComponentModel.HandledEventArgs> ReturnToStartScreenRequested;

        /// <summary>
        /// Event fired when WebView2 initialization completes.
        /// </summary>
        public event EventHandler Initialized;

        /// <summary>
        /// Event fired when the terminal is clicked.
        /// </summary>
        public event EventHandler TerminalClicked;

        /// <summary>
        /// Gets whether the WebView2 control is initialized and ready.
        /// </summary>
        public bool IsInitialized => _isInitialized;

        /// <summary>
        /// Gets the current theme.
        /// </summary>
        public TerminalTheme Theme => _theme;

        /// <summary>
        /// Gets the current font size.
        /// </summary>
        public float FontSize => _fontSize;

        /// <summary>
        /// Gets the number of visible rows.
        /// </summary>
        public int VisibleRows => _rows;

        /// <summary>
        /// Gets the number of visible columns.
        /// </summary>
        public int VisibleCols => _cols;

        public WebViewTerminalRenderer()
        {
            _typer = new PacedTyper(
                SendTypedCharacter,
                isGone: () => _webView == null || _webView.IsDisposed,
                logError: msg => DebugLogService?.Error("WebViewTerminalRenderer", msg));
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            BackColor = _theme.Background;
            Name = "WebViewTerminalRenderer";
            Size = new Size(640, 400);

            // Create WebView2 control
            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                Name = "webView"
            };

            // Raised by the WinForms WebView2 from CoreWebView2Controller.AcceleratorKeyPressed,
            // with e.Handled passed back (checked in Microsoft.Web.WebView2.WinForms
            // 1.0.3800.47). Escape is always an accelerator, so this sees Esc before the page;
            // so is any key held with Ctrl, which is how Ctrl+Shift+H is caught.
            _webView.KeyDown += OnWebViewKeyDown;
            _webView.KeyUp += OnWebViewKeyUp;
            _webView.LostFocus += OnWebViewLostFocus;

            Controls.Add(_webView);

            ResumeLayout(false);

            // Initialize WebView2 when handle is created
            HandleCreated += OnHandleCreated;
        }

        private async void OnHandleCreated(object sender, EventArgs e)
        {
            if (_isInitializing || _isInitialized) return;
            _isInitializing = true;

            try
            {
                // Use the shared cached environment for memory efficiency
                var environment = await WebView2EnvironmentCache.GetEnvironmentAsync();
                await _webView.EnsureCoreWebView2Async(environment);

                // Configure WebView2 settings
                var settings = _webView.CoreWebView2.Settings;
                settings.IsScriptEnabled = true;
                settings.AreDefaultContextMenusEnabled = false;
                settings.AreDevToolsEnabled = true; // Enable for debugging
                settings.IsStatusBarEnabled = false;
                settings.AreBrowserAcceleratorKeysEnabled = false;

                // Subscribe to message events
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                _webView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;

                // Load terminal HTML
                string htmlPath = GetTerminalHtmlPath();
                DebugLogService?.Info("WebViewTerminalRenderer", "Terminal HTML path: " + htmlPath);
                if (File.Exists(htmlPath))
                {
                    // Append a cache-busting query (file mtime) so WebView2 can never
                    // serve a stale copy of the document on the same file:// URL.
                    string baseUri = new Uri(htmlPath).AbsoluteUri;
                    long bust = File.GetLastWriteTimeUtc(htmlPath).Ticks;
                    string webglRaw = Environment.GetEnvironmentVariable(WebglEnvVar);
                    bool webglOff = IsWebglTurnedOff(webglRaw);
                    if (!webglOff && !IsWebglSwitchValueRecognized(webglRaw))
                        DebugLogService?.Warning("WebViewTerminalRenderer", $"{WebglEnvVar}='{webglRaw.Trim()}' is not a recognized on/off value; treating as off.");
                    string navUri = BuildTerminalPageUri(baseUri, bust, Environment.OSVersion.Version.Build, webglOff);
                    _webView.CoreWebView2.Navigate(navUri);
                }
                else
                {
                    // Fallback: try to load from embedded resource or show error
                    ShowError("Terminal HTML file not found: " + htmlPath);
                    _isInitializing = false;
                }
            }
            catch (Exception ex)
            {
                ShowError("Failed to initialize WebView2: " + ex.Message);
            }
        }

        /// <summary>
        /// The terminal page's URL: <c>?v=</c> busts WebView2's cache (the file's mtime) and
        /// <c>&amp;winbuild=</c> is the Windows build number, which the page hands to xterm.js as
        /// <c>windowsPty.buildNumber</c> so xterm applies its ConPTY-specific handling (GitHub #51).
        /// The page builds the terminal on load, before any host message, so it has to arrive with the URL.
        /// A build of 0 or less (unknown) is left out and the page falls back to xterm's defaults.
        /// <c>&amp;webgl=0</c> keeps the page on xterm's DOM renderer (see <see cref="WebglEnvVar"/>).
        /// </summary>
        internal static string BuildTerminalPageUri(string baseUri, long cacheBust, int windowsBuild, bool webglOff = false)
        {
            string uri = baseUri + "?v=" + cacheBust.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (windowsBuild > 0)
                uri += "&" + WindowsBuildParam + "=" + windowsBuild.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (webglOff)
                uri += "&" + WebglParam + "=0";
            return uri;
        }

        /// <summary>The query parameter terminal.html's <c>readWindowsPty</c> reads. A string contract across files.</summary>
        internal const string WindowsBuildParam = "winbuild";

        /// <summary>The query parameter terminal.html's <c>webglTurnedOff</c> reads. A string contract across files.</summary>
        internal const string WebglParam = "webgl";

        /// <summary>
        /// Switch for the WebGL renderer (GitHub #51 part 2). Off by default (Owner decision, ticket 7fe1ca86)
        /// until it is checked over Remote Desktop and in a VM: only <c>1</c>/<c>true</c>/<c>on</c>/<c>yes</c>/
        /// <c>enabled</c> (any case) turn it on. Set it before starting MT; it then applies to every terminal
        /// in that run. Any other value except the off values (<c>0</c>/<c>false</c>/<c>off</c>/<c>no</c>/
        /// <c>disabled</c>) is logged and treated as off.
        /// </summary>
        internal const string WebglEnvVar = "MULTITERMINAL_TERMINAL_WEBGL";

        private static readonly HashSet<string> WebglOffValues =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0", "false", "off", "no", "disabled" };
        private static readonly HashSet<string> WebglOnValues =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "1", "true", "on", "yes", "enabled" };

        /// <summary>Pure. True unless <paramref name="raw"/> is one of the on values of <see cref="WebglEnvVar"/>.</summary>
        internal static bool IsWebglTurnedOff(string raw)
            => string.IsNullOrWhiteSpace(raw) || !WebglOnValues.Contains(raw.Trim());

        /// <summary>Pure. True when <paramref name="raw"/> is unset, an on value or an off value.</summary>
        internal static bool IsWebglSwitchValueRecognized(string raw)
            => string.IsNullOrWhiteSpace(raw) || WebglOffValues.Contains(raw.Trim()) || WebglOnValues.Contains(raw.Trim());

        private string GetTerminalHtmlPath()
        {
            // Try to find terminal.html relative to the assembly location
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            // Check in Terminal subfolder
            string path = Path.Combine(assemblyDir, "Terminal", "terminal.html");
            if (File.Exists(path)) return path;

            // Check in same folder as assembly
            path = Path.Combine(assemblyDir, "terminal.html");
            if (File.Exists(path)) return path;

            // Check in parent folder's Terminal subfolder (for development)
            string parentDir = Path.GetDirectoryName(assemblyDir);
            if (parentDir != null)
            {
                path = Path.Combine(parentDir, "Terminal", "terminal.html");
                if (File.Exists(path)) return path;
            }

            return Path.Combine(assemblyDir, "Terminal", "terminal.html");
        }

        private void ShowError(string message)
        {
            // Create a simple error display
            var errorLabel = new Label
            {
                Text = message,
                ForeColor = Color.Red,
                BackColor = Color.Black,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter
            };
            Controls.Clear();
            Controls.Add(errorLabel);
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            DebugLogService?.Info("WebViewTerminalRenderer", "Navigation completed, success: " + e.IsSuccess);
            if (!e.IsSuccess)
            {
                ShowError("Failed to load terminal: " + e.WebErrorStatus);
                _isInitializing = false;
            }
            // The JavaScript will send "ready" message when xterm.js is initialized
        }

        /// <summary>
        /// Any window.open() from the terminal page. Never let WebView2 open its own pop-up: that
        /// window runs on MT's browser profile (no sign-ins, history or extensions). A web link goes
        /// to the default browser instead; anything else is dropped.
        /// </summary>
        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            OpenInDefaultBrowser(e.Uri);
        }

        /// <summary>
        /// True only for an absolute http or https URL. Everything else (file:, javascript:, a custom
        /// protocol handler, a relative path) is refused, so a link printed into the terminal cannot
        /// launch a program or open a local file.
        /// </summary>
        internal static bool IsOpenableWebLink(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        private void OpenInDefaultBrowser(string url)
        {
            if (!IsOpenableWebLink(url))
            {
                // Log only the scheme: a URL can carry a token.
                string scheme = url != null && url.IndexOf(':') > 0 ? url.Substring(0, Math.Min(url.IndexOf(':'), 32)) : "(none)";
                DebugLogService?.Warning("WebViewTerminalRenderer", "Link not opened (not http/https), scheme: " + scheme);
                return;
            }
            try
            {
                string target = new Uri(url.Trim()).AbsoluteUri;
                using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                DebugLogService?.Warning("WebViewTerminalRenderer", "Could not open link in the default browser: " + ex.Message);
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string json = e.WebMessageAsJson;
                DebugLogService?.Trace("WebViewTerminalRenderer", "WebView message: " + json);

                // Parse the JSON message
                var message = ParseJsonMessage(json);

                switch (message.Type)
                {
                    case "ready":
                        OnTerminalReady(message);
                        break;

                    case "input":
                        OnTerminalInput(message.Data);
                        break;

                    case "resize":
                        OnTerminalResize(message.Cols, message.Rows);
                        break;

                    case "title":
                        OnTerminalTitleChange(message.Title);
                        break;

                    case "fontSizeChanged":
                        OnFontSizeChanged(message.FontSize);
                        break;

                    case "contextmenu":
                        OnContextMenuRequested(message.X, message.Y, message.SelectedText);
                        break;

                    case "terminalclick":
                        TerminalClicked?.Invoke(this, EventArgs.Empty);
                        break;

                    case "paste":
                        PasteFromClipboard();
                        break;

                    case "log":
                        OnPageLog(message.Level, message.Message);
                        break;

                    case "dismissContextMenu":
                        // Esc pressed while the Shift+Right-click menu was open (GH #24). The page's
                        // path: normally OnWebViewKeyDown has already taken the Esc (11edbec4).
                        DebugLogService?.Trace("WebViewTerminalRenderer", "dismissContextMenu from page (host-side menu flag: " + _contextMenuOpen + ")");
                        ContextMenuDismissRequested?.Invoke(this, EventArgs.Empty);
                        break;

                    case "copy":
                        OnCopyRequested(message.SelectedText);
                        break;

                    case "enterAck":
                        // Complete ONLY the waiter that asked for this Enter (task f420feeb).
                        OnEnterAcknowledged(message.EnterJobId);
                        break;

                    case "openLink":
                        OpenInDefaultBrowser(message.Url);
                        break;
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("WebViewTerminalRenderer", "WebView message error: " + ex.Message);
            }
        }

        private void OnTerminalReady(TerminalMessage message)
        {
            _isInitialized = true;
            _isInitializing = false;
            _cols = message.Cols;
            _rows = message.Rows;

            // Apply initial theme
            SetTheme(_theme);

            // Apply initial font size
            if (_webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("fontSize:" + _fontSize.ToString());
            }

            // Send any queued data
            while (_pendingData.Count > 0)
            {
                var data = _pendingData.Dequeue();
                WriteToTerminalInternal(data);
            }

            // Notify that initialization is complete
            Initialized?.Invoke(this, EventArgs.Empty);

            // Fire initial resize event
            TerminalResized?.Invoke(this, new TerminalSizeEventArgs(_cols, _rows));
        }

        /// <summary>Inputs at least this long (a paste, not a keystroke) are logged with their size.</summary>
        private const int LargeInputLogThreshold = 1024;

        private static readonly byte[] BracketedPasteStart = Encoding.ASCII.GetBytes("\x1b[200~");
        private static readonly byte[] BracketedPasteEnd = Encoding.ASCII.GetBytes("\x1b[201~");

        private static bool StartsWith(byte[] data, byte[] prefix) =>
            data.Length >= prefix.Length && data.AsSpan(0, prefix.Length).SequenceEqual(prefix);

        private static bool EndsWith(byte[] data, byte[] suffix) =>
            data.Length >= suffix.Length && data.AsSpan(data.Length - suffix.Length).SequenceEqual(suffix);

        private void OnTerminalInput(string base64Data)
        {
            if (string.IsNullOrEmpty(base64Data)) return;

            try
            {
                byte[] data = Convert.FromBase64String(base64Data);

                // Check for special key sequences
                if (data.Length == 1)
                {
                    if (data[0] == 0x1B) // ESC
                    {
                        EscapeKeyPressed?.Invoke(this, EventArgs.Empty);
                    }
                }
                else if (data.Length == 3 && data[0] == 0x1B && data[1] == '[' && data[2] == 'Z')
                {
                    // Shift+Tab (backtab)
                    ShiftTabKeyPressed?.Invoke(this, EventArgs.Empty);
                }
                else if (data.Length == 2 && data[0] == 0x1B && data[1] == 'v')
                {
                    // Alt+V
                    KeyboardInput?.Invoke(this, EventArgs.Empty);
                    AltVKeyPressed?.Invoke(this, EventArgs.Empty);
                    return; // Don't send to terminal
                }

                if (!MultiTerminal.Controls.TerminalControl.IsTerminalReport(data)) KeyboardInput?.Invoke(this, EventArgs.Empty);

                bool bracketed = StartsWith(data, BracketedPasteStart);
                if (bracketed || data.Length >= LargeInputLogThreshold)
                {
                    // A paste arrives as one input message. Logging its size lets a truncated
                    // paste (GH #24.3) be told apart: was it short here, or lost after ConPTY?
                    // For a bracketed paste, also whether the closing ESC[201~ is present — a
                    // lost closer leaves the app stuck inside the paste. Sizes and flags only,
                    // never content.
                    string bracketInfo = bracketed
                        ? $" (bracketed: starts=true, ends={EndsWith(data, BracketedPasteEnd).ToString().ToLowerInvariant()})"
                        : string.Empty;
                    DebugLogService?.Info("WebViewTerminalRenderer", $"Input: {data.Length} bytes forwarded to ConPTY{bracketInfo}");
                }

                DataReceived?.Invoke(data);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("WebViewTerminalRenderer", "Input decode error: " + ex.Message);
            }
        }

        private void OnTerminalResize(int cols, int rows)
        {
            if (cols > 0 && rows > 0)
            {
                _cols = cols;
                _rows = rows;
                TerminalResized?.Invoke(this, new TerminalSizeEventArgs(cols, rows));
            }
        }

        private void OnTerminalTitleChange(string title)
        {
            TitleChanged?.Invoke(this, new TitleChangedEventArgs(title));
        }

        private void OnFontSizeChanged(int fontSize)
        {
            if (fontSize >= 6 && fontSize <= 32)
            {
                _fontSize = fontSize;
                FontSizeChanged?.Invoke(this, new FontSizeChangedEventArgs(fontSize));
            }
        }

        private void OnContextMenuRequested(int x, int y, string selectedText)
        {
            var location = new Point(x, y);
            try
            {
                ContextMenuRequested?.Invoke(this, new TerminalContextMenuEventArgs(location, selectedText));
            }
            finally
            {
                // The page marked its menu open when it asked (terminal.html requestContextMenu). Only
                // a shown menu ever clears that (Closed -> contextMenu:0), so a host with no
                // subscriber (the Oracle pane) or a handler that threw before showing would leave
                // every later Esc swallowed. ContextMenuStrip.Show does not block, so the flag is
                // set here only if a menu really is up. An exception still reaches the caller's
                // catch and is logged there.
                if (!_contextMenuOpen && _isInitialized && _webView?.CoreWebView2 != null)
                {
                    DebugLogService?.Trace("WebViewTerminalRenderer", "Menu requested but none shown; clearing the page's menu flag");
                    _webView.CoreWebView2.PostWebMessageAsString("contextMenu:0");
                }
            }
        }

        /// <summary>Longest page log message written to the debug log; the text comes from the page.</summary>
        private const int MaxPageLogLength = 500;

        private void OnPageLog(string level, string text)
        {
            if (DebugLogService == null) return;
            text ??= string.Empty;
            if (text.Length > MaxPageLogLength) text = text.Substring(0, MaxPageLogLength) + "...";

            switch (level)
            {
                case "info": DebugLogService.Info("terminal.html", text); break;
                case "warning": DebugLogService.Warning("terminal.html", text); break;
                case "error": DebugLogService.Error("terminal.html", text); break;
                default: DebugLogService.Trace("terminal.html", text); break;
            }
        }

        /// <summary>
        /// Pastes the clipboard into the terminal (GH #24). The ONE paste path: Ctrl+V,
        /// right-click and the context menu's Paste all end here. The text goes back to xterm.js
        /// as <c>paste:&lt;base64&gt;</c> and through <c>term.paste()</c>, which applies bracketed
        /// paste when the app enabled it — writing the text straight to ConPTY, as this used to,
        /// made the app see it as typed keys. Must run on the UI thread (clipboard is STA).
        /// </summary>
        public void PasteFromClipboard()
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                DebugLogService?.Info("WebViewTerminalRenderer", "Paste ignored: terminal view not ready");
                return;
            }

            string text;
            try
            {
                text = ClipboardPaste.ResolvePasteText(
                    System.Windows.Forms.Clipboard.GetDataObject(),
                    ClipboardPaste.DefaultImageDirectory,
                    DateTime.Now);
            }
            catch (Exception ex)
            {
                // Clipboard locked by another process, or the bitmap could not be saved.
                DebugLogService?.Error("WebViewTerminalRenderer", "Paste failed: " + ex.Message);
                return;
            }

            if (string.IsNullOrEmpty(text)) return;

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            DebugLogService?.Info("WebViewTerminalRenderer", $"Paste: {text.Length} chars, {utf8.Length} UTF-8 bytes sent to xterm.js");
            _webView.CoreWebView2.PostWebMessageAsString("paste:" + Convert.ToBase64String(utf8));
        }

        /// <summary>
        /// Tells xterm.js whether the Shift+Right-click menu is showing, so an Esc meant for the
        /// menu is swallowed there instead of reaching the app (GH #24).
        /// </summary>
        public void SetContextMenuOpen(bool open)
        {
            _contextMenuOpen = open;
            DebugLogService?.Trace("WebViewTerminalRenderer", "SetContextMenuOpen(" + open + "), posted to page: " + (_isInitialized && _webView?.CoreWebView2 != null));
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString(open ? "contextMenu:1" : "contextMenu:0");
            }
        }

        /// <summary>
        /// Esc while the terminal menu is open closes it, and the page never sees the key (11edbec4).
        /// The ContextMenuStrip cannot do this itself: keyboard focus stays in WebView2's
        /// browser-process window, outside the WinForms message loop its menu filter watches, so
        /// the dropdown never receives the key. Handling it here does not depend on the page
        /// knowing the menu is open, which the page-side swallow in terminal.html does.
        /// Ctrl+Shift+H is handed to the host (<see cref="ReturnToStartScreenRequested"/>) and kept
        /// from the page only when a host handled it.
        /// </summary>
        private void OnWebViewKeyDown(object sender, KeyEventArgs e)
        {
            if (_escapeLatch.OnKeyDown(e.KeyCode == Keys.Escape, _contextMenuOpen, out bool dismiss))
            {
                e.Handled = true;
            }

            if (dismiss)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", "Esc with the terminal menu open: handled host-side, dismissing");
                ContextMenuDismissRequested?.Invoke(this, EventArgs.Empty);
            }

            // Only a host that resets the pane marks the key handled. The Oracle terminal has no
            // start screen and does not subscribe, so there the key still reaches the page, as it
            // did in every terminal before. Not covered by a test.
            if (IsReturnToStartScreenKey(e.KeyData))
            {
                var request = new System.ComponentModel.HandledEventArgs();
                ReturnToStartScreenRequested?.Invoke(this, request);
                if (request.Handled)
                {
                    e.Handled = true;
                    DebugLogService?.Info("WebViewTerminalRenderer", "Ctrl+Shift+H in a terminal: handled by its pane (return to start screen)");
                }
            }
        }

        /// <summary>
        /// Pure. Ctrl+Shift+H (GH #74 live check 3). It has to be caught HERE, from the WebView2's
        /// accelerator KeyDown: the WinForms WebView2 (1.0.3800.47, decompiled) turns
        /// <c>AcceleratorKeyPressed</c> into <c>OnKeyDown</c> only and never calls <c>ProcessCmdKey</c>,
        /// so a key pressed inside a terminal never reached MainForm's or a floating window's
        /// shortcut handler, docked or floating. Caught here, it can only ever reset the pane it was
        /// pressed in.
        /// </summary>
        public static bool IsReturnToStartScreenKey(Keys keyData)
            => keyData == (Keys.Control | Keys.Shift | Keys.H);

        private void OnWebViewKeyUp(object sender, KeyEventArgs e)
        {
            if (_escapeLatch.OnKeyUp(e.KeyCode == Keys.Escape))
            {
                e.Handled = true;
            }
        }

        // A keyup that lands elsewhere (focus moved, app deactivated) must not leave the latch set.
        private void OnWebViewLostFocus(object sender, EventArgs e)
        {
            _escapeLatch.OnLostFocus();
        }

        private void OnCopyRequested(string text)
        {
            // Write the selection to the Windows clipboard on the UI thread.
            // Mirrors PasteFromClipboard: the WebView2 page is hosted from a file://
            // URL where navigator.clipboard.writeText silently fails, so Ctrl-C
            // (and right-click Copy) must route the copy through the host instead.
            if (!string.IsNullOrEmpty(text))
            {
                try
                {
                    System.Windows.Forms.Clipboard.SetText(text);
                }
                catch (Exception ex)
                {
                    // Clipboard can be locked by another process; copy is best-effort.
                    DebugLogService?.Error("WebViewTerminalRenderer", "Clipboard.SetText failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Writes terminal data to xterm.js for display.
        /// Uses batching to reduce WebView2 message frequency and prevent UI overload.
        /// </summary>
        public void WriteToTerminal(byte[] data)
        {
            if (!_isInitialized)
            {
                // Queue data until WebView2 is ready
                _pendingData.Enqueue(data);
                return;
            }

            // Track output for Enter key retry mechanism
            lock (_outputTimeLock)
            {
                _lastOutputTime = DateTime.UtcNow;
            }

            // Queue for batched write
            _pendingWrites.Enqueue(data);
            ScheduleWrite();
        }

        /// <summary>
        /// Schedules a batched write to WebView2 on the next UI cycle.
        /// </summary>
        private void ScheduleWrite()
        {
            lock (_writeLock)
            {
                if (_writeScheduled) return;
                _writeScheduled = true;
            }

            // Use BeginInvoke to batch writes on next UI cycle
            if (InvokeRequired)
            {
                BeginInvoke(new Action(FlushWrites));
            }
            else
            {
                FlushWrites();
            }
        }

        /// <summary>
        /// Flushes all pending writes to WebView2 as a single message.
        /// </summary>
        private void FlushWrites()
        {
            lock (_writeLock)
            {
                _writeScheduled = false;
            }

            // Combine all pending data into a single batch
            var allData = new List<byte>();
            while (_pendingWrites.TryDequeue(out byte[] data))
            {
                allData.AddRange(data);
            }

            if (allData.Count > 0)
            {
                WriteToTerminalInternal(allData.ToArray());
            }
        }

        private void WriteToTerminalInternal(byte[] data)
        {
            if (_webView?.CoreWebView2 == null) return;

            try
            {
                string base64 = Convert.ToBase64String(data);
                _webView.CoreWebView2.PostWebMessageAsString("data:" + base64);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("WebViewTerminalRenderer", "Write error: " + ex.Message);
            }
        }

        /// <summary>
        /// Sets the terminal color theme.
        /// </summary>
        public void SetTheme(TerminalTheme theme)
        {
            _theme = theme;
            BackColor = theme.Background;

            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                string themeName = theme.IsDark ? "dark" : "light";
                _webView.CoreWebView2.PostWebMessageAsString("theme:" + themeName);
            }
        }

        /// <summary>
        /// Sets the font size.
        /// </summary>
        public void SetFontSize(float size)
        {
            size = Math.Max(6f, Math.Min(32f, size));
            if (Math.Abs(_fontSize - size) < 0.1f) return;

            _fontSize = size;

            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("fontSize:" + size.ToString());
            }

            FontSizeChanged?.Invoke(this, new FontSizeChangedEventArgs(size));
        }

        /// <summary>
        /// Types text into the terminal character-by-character via xterm.js input path.
        /// Mimics real keyboard typing to avoid Claude Code's paste detection.
        /// Used for injecting text like the "initializing..." banner and prompt auto-answers.
        /// </summary>
        /// <param name="text">Text to type (without line ending - it will be appended)</param>
        /// <param name="lineEnding">Line ending to append: "cr" (\r), "lf" (\n), "crlf" (\r\n), "none"</param>
        /// <param name="charDelayMs">Delay between characters in milliseconds (default: 15ms)</param>
        /// <returns>Completes when the last character has been typed (ticket f7b472c9); at once when not initialized.</returns>
        public System.Threading.Tasks.Task TypeInputViaXterm(string text, string lineEnding = "cr", int charDelayMs = 15)
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", "TypeInputViaXterm: Not initialized");
                return System.Threading.Tasks.Task.CompletedTask;
            }

            string ending = lineEnding switch
            {
                "cr" => "\r",
                "lf" => "\n",
                "crlf" => "\r\n",
                "none" => "",
                _ => "\r"
            };

            string fullText = text + ending;

            DebugLogService?.Trace("WebViewTerminalRenderer", $"TypeInputViaXterm: charDelay={charDelayMs}ms, text=\"{text}\", bytes={fullText.Length}");

            // Paced by .NET timers, not the page's (ticket f7b472c9): see PacedTyper.
            return _typer.TypeAsync(fullText, charDelayMs);
        }

        // Built in the constructor, not on first use, so two first callers cannot get two typers and two gates.
        private readonly PacedTyper _typer;

        /// <summary>
        /// One typed character to <see cref="DataReceived"/>. A subscriber's failure is logged and the next character
        /// still goes, as when each character arrived as its own page message (OnTerminalInput's catch); stopping
        /// would leave a half-typed line, with no Enter, for the next job to type onto.
        /// </summary>
        private void SendTypedCharacter(byte[] bytes)
        {
            try
            {
                DataReceived?.Invoke(bytes);
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("WebViewTerminalRenderer", "Typed character not delivered: " + ex.Message);
            }
        }

        /// <summary>
        /// Configures Enter key retry parameters for testing.
        /// </summary>
        /// <param name="maxRetries">Maximum number of retry attempts (default: 8)</param>
        /// <param name="initialDelayMs">Initial retry delay in milliseconds (default: 500ms)</param>
        public void ConfigureEnterRetry(int maxRetries, int initialDelayMs)
        {
            _maxEnterRetries = Math.Max(1, Math.Min(20, maxRetries)); // Clamp to reasonable range
            _initialRetryDelayMs = Math.Max(100, Math.Min(5000, initialDelayMs)); // Clamp to 100ms-5s
            DebugLogService?.Info("WebViewTerminalRenderer", $"Enter retry configured: maxRetries={_maxEnterRetries}, initialDelay={_initialRetryDelayMs}ms");
        }

        /// <summary>
        /// Gets the last output time for diagnostics.
        /// </summary>
        public DateTime GetLastOutputTime()
        {
            lock (_outputTimeLock)
            {
                return _lastOutputTime;
            }
        }

        /// <summary>
        /// Scrolls to the bottom of the terminal.
        /// </summary>
        public void ScrollToBottom()
        {
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("scrollToBottom:");
            }
        }

        /// <summary>
        /// Clears the terminal screen.
        /// </summary>
        public void Clear()
        {
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("clear:");
            }
        }

        /// <summary>
        /// Resets the terminal.
        /// </summary>
        public void Reset()
        {
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("reset:");
            }
        }

        /// <summary>
        /// Focuses the terminal.
        /// </summary>
        public new void Focus()
        {
            base.Focus();
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("focus:");
            }
        }

        /// <summary>
        /// The text of the screen rows from <paramref name="rowsAbove"/> above the cursor down to the cursor
        /// row (xterm.js buffer, trailing spaces trimmed), joined by newlines; null when the page is not
        /// ready or the read fails (ticket 354f1efa). UI thread.
        /// </summary>
        public async System.Threading.Tasks.Task<string> ReadRowsNearCursorAsync(int rowsAbove)
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                return null;
            }

            try
            {
                int rows = Math.Clamp(rowsAbove, 0, 200);
                string json = await _webView.CoreWebView2.ExecuteScriptAsync(
                    "window.terminalReadNearCursor ? window.terminalReadNearCursor(" + rows.ToString(System.Globalization.CultureInfo.InvariantCulture) + ") : null");
                if (string.IsNullOrEmpty(json) || json == "null")
                {
                    return null;
                }

                return System.Text.Json.JsonSerializer.Deserialize<string>(json);
            }
            catch (Exception ex)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"ReadRowsNearCursorAsync failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// The page's count of keystrokes and pastes a person sent (<c>terminalInputEpoch</c>; terminal reports
        /// and MT's own typing are not counted), or null when the page cannot be asked (ticket 354f1efa).
        /// </summary>
        public async System.Threading.Tasks.Task<long?> ReadInputEpochAsync()
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                return null;
            }

            try
            {
                string json = await _webView.CoreWebView2.ExecuteScriptAsync("window.terminalInputEpoch ? window.terminalInputEpoch() : null");
                return long.TryParse(json, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long epoch) ? epoch : null;
            }
            catch (Exception ex)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"ReadInputEpochAsync failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Sends a CR only if the page's input count still equals <paramref name="epoch"/>, checked and sent in one
        /// step in the page (<c>terminalSendEnterIfNoInputSince</c>), so no keystroke can come between them
        /// (ticket 354f1efa). True sent, false withheld, null when the page cannot be asked.
        /// </summary>
        public async System.Threading.Tasks.Task<bool?> SendEnterIfNoInputSinceAsync(long epoch)
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                return null;
            }

            try
            {
                string json = await _webView.CoreWebView2.ExecuteScriptAsync(
                    "window.terminalSendEnterIfNoInputSince ? window.terminalSendEnterIfNoInputSince(" + epoch.ToString(System.Globalization.CultureInfo.InvariantCulture) + ") : null");
                return json switch
                {
                    "true" => true,
                    "false" => false,
                    _ => null,
                };
            }
            catch (Exception ex)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"SendEnterIfNoInputSinceAsync failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Sends Enter key via xterm.js input path and waits for acknowledgment.
        /// Includes retry mechanism with output monitoring for busy terminals.
        /// This routes through the same channel as physical keypresses.
        /// Returns a Task that completes when Enter is processed by Claude.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> SendEnterViaXtermAsync()
        {
            return await SendEnterViaXtermAsync(System.Threading.CancellationToken.None);
        }

        /// <summary>
        /// Sends Enter key with cancellation token support.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> SendEnterViaXtermAsync(System.Threading.CancellationToken cancellationToken)
        {
            return await SendEnterWithRetryAsync(_maxEnterRetries, _initialRetryDelayMs, cancellationToken);
        }

        /// <summary>
        /// Sends Enter key with configurable retry parameters for testing.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> SendEnterViaXtermAsync(int maxRetries, int initialDelayMs, System.Threading.CancellationToken cancellationToken)
        {
            return await SendEnterWithRetryAsync(maxRetries, initialDelayMs, cancellationToken);
        }

        /// <summary>
        /// Sends Enter by escalating through three send methods, retrying for as long as the SEND
        /// itself reports failure.
        ///
        /// <para>⚠️ WHAT IT DOES NOT DO (task 8b270b37). This comment used to say it "detects if
        /// Claude is busy by monitoring terminal output changes" and "retries with exponential
        /// backoff". Neither was ever true: the output time was copied into a local nothing read, and
        /// no delay is taken between attempts. A retry happens ONLY when a send fails — an attempt
        /// whose acknowledgment did not arrive within 3s, or which threw. An acknowledged attempt is
        /// reported as success whether or not a prompt was submitted, because the acknowledgment
        /// cannot tell the two apart (see the <c>sendEnter</c> case in <c>Terminal/terminal.html</c>).
        /// Nothing in MT checks that a typed prompt was submitted; a spawned helper's job avoids the
        /// question: the helper collects it with <c>get_my_spawn_job</c>, so it is never typed.</para>
        /// </summary>
        /// <param name="maxRetries">Maximum number of attempts, across all three methods.</param>
        /// <param name="initialDelayMs">Currently UNUSED: threaded in from <c>ConfigureEnterRetry</c> and the public overloads, read by nothing. Left in place because removing it is an API change.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>True when one attempt's send was acknowledged (Method 1) or completed without throwing (Methods 2 and 3) — the keypress was delivered, NOT that a prompt was submitted.</returns>
        private async System.Threading.Tasks.Task<bool> SendEnterWithRetryAsync(int maxRetries, int initialDelayMs, System.Threading.CancellationToken cancellationToken)
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", "SendEnterWithRetryAsync: Not initialized");
                return false;
            }

            DebugLogService?.Trace("WebViewTerminalRenderer", $"SendEnterWithRetryAsync starting (maxRetries={maxRetries})");

            // Progressive escalation: Try different methods based on attempt number
            // Attempts 1-2: Method 1 (JS without focus) - handles 87% case
            // Attempts 3-5: Method 2 (focus + JS) - fallback for focus-dependent scenarios
            // Attempts 6-8: Method 3 (SendInput API) - ultimate fallback
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"SendEnterWithRetryAsync cancelled at attempt {attempt}");
                    return false;
                }

                // Determine which method to use based on attempt number
                string methodName;
                bool enterSent = false;

                if (attempt < 2)
                {
                    // Method 1: JS without focus (attempts 0-1)
                    methodName = "Method 1 (JS without focus)";
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"Attempt {attempt + 1}/{maxRetries}: {methodName}");
                    enterSent = await TrySendEnterViaJsAsync();
                }
                else if (attempt < 5)
                {
                    // Method 2: Focus + JS (attempts 2-4)
                    methodName = "Method 2 (focus + JS)";
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"Attempt {attempt + 1}/{maxRetries}: {methodName}");

                    try
                    {
                        await FocusTerminalWindowAsync();
                        await System.Threading.Tasks.Task.Delay(100);
                        enterSent = await TrySendEnterViaJsAsync();
                    }
                    catch (Exception ex)
                    {
                        DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 2 exception: {ex.Message}");
                        enterSent = false;
                    }
                }
                else
                {
                    // Method 3: SendInput API (attempts 5-7)
                    methodName = "Method 3 (SendInput API)";
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"Attempt {attempt + 1}/{maxRetries}: {methodName}");

                    try
                    {
                        enterSent = await SendEnterViaSendInputAsync();
                    }
                    catch (Exception ex)
                    {
                        DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 3 exception: {ex.Message}");
                        enterSent = false;
                    }
                }

                if (!enterSent)
                {
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"Attempt {attempt + 1}: {methodName} failed to send Enter");
                    // Continue to next attempt
                    continue;
                }

                // The send was acknowledged (Method 1) or completed without throwing (Methods 2 and 3).
                // ⚠️ NOT "the Enter was processed", which this used to claim (task 8b270b37): the
                // page acks on ANY cursor movement — including a CR the composer took as a newline —
                // and acks again when its own 500ms poll expires.
                DebugLogService?.Trace("WebViewTerminalRenderer", $"{methodName} send acknowledged (not a submission guarantee).");
                return true;
            }

            DebugLogService?.Error("WebViewTerminalRenderer", $"❌ All {maxRetries} attempts failed with progressive escalation");
            return false;
        }

        /// <summary>
        /// Sends Enter key with multiple fallback methods for reliability (legacy method).
        /// Method 1: JS sendEnter (works ~87% of time)
        /// Method 2: Focus window + JS retry
        /// Method 3: Windows SendInput API (OS-level keyboard simulation)
        /// </summary>
        /// <returns>True if Enter was successfully sent.</returns>
        [Obsolete("Use SendEnterWithRetryAsync instead for better busy terminal handling")]
        public async System.Threading.Tasks.Task<bool> SendEnterWithFallbackAsync()
        {
            if (!_isInitialized || _webView?.CoreWebView2 == null)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", "SendEnterWithFallbackAsync: Not initialized");
                return false;
            }

            DebugLogService?.Trace("WebViewTerminalRenderer", $"SendEnterWithFallbackAsync starting");

            // Method 1: Try JS sendEnter (current approach)
            if (await TrySendEnterViaJsAsync())
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 1 (JS sendEnter) succeeded");
                return true;
            }
            DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 1 (JS sendEnter) failed, trying Method 2");

            // Method 2: Focus window explicitly, then JS retry
            await FocusTerminalWindowAsync();
            await System.Threading.Tasks.Task.Delay(100);

            if (await TrySendEnterViaJsAsync())
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 2 (focus + JS) succeeded");
                return true;
            }
            DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 2 (focus + JS) failed, trying Method 3");

            // Method 3: Windows SendInput API (OS-level keyboard simulation)
            var sendInputResult = await SendEnterViaSendInputAsync();
            if (sendInputResult)
            {
                DebugLogService?.Trace("WebViewTerminalRenderer", $"Method 3 (SendInput) succeeded");
                return true;
            }

            DebugLogService?.Error("WebViewTerminalRenderer", $"All Enter key methods failed!");
            return false;
        }

        /// <summary>
        /// Completes the waiter for one acknowledged Enter, and REPORTS WHICH PATH IT TOOK.
        /// <para>⚠️ The compatibility path logs at Warning on success, which reads like an
        /// over-reaction and is not. If the page's id echo were broken — a mistyped field, or an
        /// echo added to only one of terminal.html's two ack sites — every ack would arrive id-less
        /// and be silently rescued here. Enters would complete promptly, the suite would stay green,
        /// and the correlation this exists to provide would never run once. So routine firing of
        /// that path is not compatibility working; it is the fix not working, and this log is the
        /// only thing that can tell the two apart at runtime.</para>
        /// </summary>
        /// <param name="jobId">Job id carried by the ack; null/empty only from a page predating it.</param>
        private void OnEnterAcknowledged(string jobId)
        {
            switch (_enterAcks.Complete(jobId))
            {
                case EnterAckOutcome.Correlated:
                    break;

                case EnterAckOutcome.NoWaiter:
                    // Worded for BOTH shapes. It used to name a job id unconditionally, which read as
                    // nonsense for an id-less ack arriving when nothing was outstanding — the case
                    // that used to be misreported as "multiple waiters" (see EnterAckOutcome).
                    DebugLogService?.Trace(
                        "WebViewTerminalRenderer",
                        string.IsNullOrEmpty(jobId)
                            ? "enterAck carried no job id and nothing was waiting — dropped"
                            : $"enterAck for job '{jobId}' has no waiter (already timed out) — dropped");
                    break;

                case EnterAckOutcome.CompatibilitySingleWaiter:
                    DebugLogService?.Warning("WebViewTerminalRenderer", "enterAck carried NO job id — released the single outstanding waiter via the compatibility path. If this is routine, terminal.html is not echoing the id and per-job correlation is NOT in effect.");
                    break;

                case EnterAckOutcome.AmbiguousDropped:
                    DebugLogService?.Warning("WebViewTerminalRenderer", "enterAck carried NO job id while multiple waiters were outstanding — dropped rather than guess which caller it belonged to.");
                    break;
            }
        }

        /// <summary>
        /// Try sending Enter via JS with acknowledgment wait.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> TrySendEnterViaJsAsync()
        {
            if (_webView?.CoreWebView2 == null) return false;

            // Identity per request (task f420feeb).
            var (jobId, ack) = _enterAcks.Register();

            try
            {
                _webView.CoreWebView2.PostWebMessageAsString("sendEnter:" + jobId);

                // Increased timeout for reliability under high load (3s instead of 1.5s)
                var timeout = System.Threading.Tasks.Task.Delay(3000);
                var completed = await System.Threading.Tasks.Task.WhenAny(ack, timeout);

                // Log TaskCompletionSource timeout explicitly for monitoring
                if (completed == timeout)
                {
                    DebugLogService?.Trace("WebViewTerminalRenderer", $"⚠️ TaskCompletionSource TIMEOUT after 3000ms - Enter acknowledgment not received (job {jobId})");
                    return false;
                }

                // ⚠️ AWAIT THE TASK THIS CALL CREATED. The previous version re-read the shared field
                // here and called .Result on it, so a concurrent injection that had replaced the field
                // turned this line into a blocking wait on an incomplete TaskCompletionSource — on the
                // UI thread. `ack` is a local and cannot be swapped out from under it.
                bool result = await ack;
                DebugLogService?.Trace("WebViewTerminalRenderer", $"TaskCompletionSource completed successfully (job {jobId}, result={result})");
                return result;
            }
            finally
            {
                // Timed-out and faulted attempts must not accumulate: this runs up to 5 times per
                // failed injection and the renderer outlives every one of them.
                _enterAcks.Release(jobId);
            }
        }

        /// <summary>
        /// Focus the terminal window to prepare for SendInput.
        /// </summary>
        private async System.Threading.Tasks.Task FocusTerminalWindowAsync()
        {
            if (_webView?.CoreWebView2 == null) return;

            DebugLogService?.Trace("WebViewTerminalRenderer", "🎯 Focus state change: Requesting terminal focus");

            // Get the parent form's handle
            var form = FindForm();
            if (form != null)
            {
                var handle = form.Handle;
                NativeMethods.FocusWindow(handle);
                DebugLogService?.Trace("WebViewTerminalRenderer", $"Focus state change: Form window focused (handle={handle})");
            }
            else
            {
                DebugLogService?.Warning("WebViewTerminalRenderer", "⚠️ Focus state change: Parent form not found");
            }

            // Also focus xterm.js via JS message
            _webView.CoreWebView2.PostWebMessageAsString("focus:");
            DebugLogService?.Trace("WebViewTerminalRenderer", "Focus state change: xterm.js focus message sent");

            // Small delay to let focus settle
            await System.Threading.Tasks.Task.Delay(50);
            DebugLogService?.Trace("WebViewTerminalRenderer", "✅ Focus state change complete (50ms settle time)");
        }

        /// <summary>
        /// Send Enter key using Windows SendInput API (OS-level keyboard simulation).
        /// This is the most reliable fallback but requires window focus.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> SendEnterViaSendInputAsync()
        {
            // Ensure terminal window is focused
            await FocusTerminalWindowAsync();
            await System.Threading.Tasks.Task.Delay(50);

            // Use Windows SendInput API
            return NativeMethods.SendEnterKey();
        }

        /// <summary>
        /// Sends Enter key via xterm.js input path (synchronous, no acknowledgment).
        /// Use SendEnterViaXtermAsync for reliable synchronization.
        /// <para>Sends the sentinel job id <c>fire-and-forget</c> rather than an empty one (task
        /// f420feeb). It has no waiter by definition, and the sentinel makes the resulting ack match
        /// nothing instead of arriving id-less and tripping OnEnterAcknowledged's single-waiter
        /// shim — which would complete a REAL concurrent injection's wait with this method's ack.</para>
        /// </summary>
        public void SendEnterViaXterm()
        {
            if (_isInitialized && _webView?.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString("sendEnter:fire-and-forget");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_webView != null)
                {
                    if (_webView.CoreWebView2 != null)
                    {
                        _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                        _webView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                    }
                    _webView.KeyDown -= OnWebViewKeyDown;
                    _webView.KeyUp -= OnWebViewKeyUp;
                    _webView.LostFocus -= OnWebViewLostFocus;
                    _webView.Dispose();
                    _webView = null;
                }
            }
            base.Dispose(disposing);
        }

        #region JSON Message Parsing

        private class TerminalMessage
        {
            public string Type { get; set; }
            public string Data { get; set; }
            public int Cols { get; set; }
            public int Rows { get; set; }
            public string Title { get; set; }
            public int FontSize { get; set; }
            public int X { get; set; }
            public int Y { get; set; }
            public string SelectedText { get; set; }

            /// <summary>
            /// Job id echoed back on an <c>enterAck</c> (task f420feeb). Carried as a STRING, not a
            /// number: ParseJsonMessage's number branch reads digits only, so a wrapped (negative)
            /// counter would parse as garbage. A string round-trips whatever the counter produces.
            /// </summary>
            public string EnterJobId { get; set; }

            /// <summary>The link the user clicked, from an <c>openLink</c> message.</summary>
            public string Url { get; set; }

            /// <summary>Level and text of a <c>log</c> message from the page.</summary>
            public string Level { get; set; }

            public string Message { get; set; }
        }

        /// <summary>
        /// Simple JSON parser for terminal messages.
        /// Avoids dependency on Newtonsoft.Json.
        /// </summary>
        private TerminalMessage ParseJsonMessage(string json)
        {
            var msg = new TerminalMessage();

            // Remove outer braces and quotes
            json = json.Trim();
            if (json.StartsWith("{")) json = json.Substring(1);
            if (json.EndsWith("}")) json = json.Substring(0, json.Length - 1);

            // Parse key-value pairs
            int pos = 0;
            while (pos < json.Length)
            {
                // Skip whitespace and commas
                while (pos < json.Length && (json[pos] == ' ' || json[pos] == ',' || json[pos] == '\n' || json[pos] == '\r'))
                    pos++;

                if (pos >= json.Length) break;

                // Parse key
                string key = ParseJsonString(json, ref pos);
                if (string.IsNullOrEmpty(key)) break;

                // Skip colon
                while (pos < json.Length && (json[pos] == ' ' || json[pos] == ':'))
                    pos++;

                // Parse value
                if (pos < json.Length && json[pos] == '"')
                {
                    string value = ParseJsonString(json, ref pos);
                    SetMessageProperty(msg, key, value);
                }
                else
                {
                    // Parse number
                    int start = pos;
                    while (pos < json.Length && char.IsDigit(json[pos]))
                        pos++;
                    if (pos > start)
                    {
                        string numStr = json.Substring(start, pos - start);
                        if (int.TryParse(numStr, out int num))
                        {
                            SetMessageProperty(msg, key, num);
                        }
                    }
                }
            }

            return msg;
        }

        private string ParseJsonString(string json, ref int pos)
        {
            // Skip to opening quote
            while (pos < json.Length && json[pos] != '"')
                pos++;

            if (pos >= json.Length) return null;
            pos++; // Skip opening quote

            var sb = new StringBuilder();
            while (pos < json.Length && json[pos] != '"')
            {
                if (json[pos] == '\\' && pos + 1 < json.Length)
                {
                    pos++;
                    switch (json[pos])
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        default: sb.Append(json[pos]); break;
                    }
                }
                else
                {
                    sb.Append(json[pos]);
                }
                pos++;
            }

            if (pos < json.Length) pos++; // Skip closing quote

            return sb.ToString();
        }

        private void SetMessageProperty(TerminalMessage msg, string key, string value)
        {
            switch (key.ToLowerInvariant())
            {
                case "type": msg.Type = value; break;
                case "data": msg.Data = value; break;
                case "title": msg.Title = value; break;
                case "selectedtext": msg.SelectedText = value; break;
                case "enterjobid": msg.EnterJobId = value; break;
                case "level": msg.Level = value; break;
                case "message": msg.Message = value; break;
                case "url": msg.Url = value; break;
            }
        }

        private void SetMessageProperty(TerminalMessage msg, string key, int value)
        {
            switch (key.ToLowerInvariant())
            {
                case "cols": msg.Cols = value; break;
                case "rows": msg.Rows = value; break;
                case "fontsize": msg.FontSize = value; break;
                case "x": msg.X = value; break;
                case "y": msg.Y = value; break;
            }
        }

        #endregion
    }
}
