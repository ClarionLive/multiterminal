using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using MultiTerminal.Services;

namespace MultiTerminal.Terminal
{
    /// <summary>
    /// Manages a Windows Pseudo Console (ConPTY) for true terminal emulation.
    /// Requires Windows 10 version 1809 or later.
    /// </summary>
    public class ConPtyTerminal : IDisposable
    {
        private IntPtr _pseudoConsoleHandle;
        private IntPtr _processHandle;
        private IntPtr _threadHandle;
        private IntPtr _attributeList;
        private IntPtr _jobHandle;

        private SafeFileHandle _inputReadSide;
        private SafeFileHandle _inputWriteSide;
        private SafeFileHandle _outputReadSide;
        private SafeFileHandle _outputWriteSide;

        private FileStream _inputWriter;
        private FileStream _outputReader;
        private Thread _readThread;
        private Thread _processWaitThread;

        private bool _isDisposed;
        private bool _isRunning;

        // Output throttling to prevent UI thread overload with high-output terminals
        private readonly ConcurrentQueue<byte[]> _outputQueue = new ConcurrentQueue<byte[]>();
        private Timer _outputTimer;
        private const int OUTPUT_INTERVAL_MS = 16; // ~60 fps max update rate

        // Buffer for incomplete UTF-8 multi-byte sequences split across reads
        private byte[] _utf8Remainder = Array.Empty<byte>();

        private int _cols;
        private int _rows;

        /// <summary>
        /// Debug log sink, wired by the owning TerminalControl. Null until wired (e.g. in
        /// tests or before the control propagates it), so all call sites use the null-conditional.
        /// </summary>
        public DebugLogService DebugLogService { get; set; }

        /// <summary>
        /// Fired when output is received from the terminal (VT sequences).
        /// </summary>
        public event Action<byte[]> DataReceived;

        /// <summary>
        /// Fired when the shell process exits.
        /// </summary>
        public event EventHandler ProcessExited;

        /// <summary>
        /// Gets whether the terminal is currently running.
        /// </summary>
        public bool IsRunning => _isRunning && !_isDisposed;

        /// <summary>
        /// Gets the current column count.
        /// </summary>
        public int Columns => _cols;

        /// <summary>
        /// Gets the current row count.
        /// </summary>
        public int Rows => _rows;

        /// <summary>
        /// Starts the pseudo console with the specified shell.
        /// </summary>
        /// <param name="cols">Number of columns</param>
        /// <param name="rows">Number of rows</param>
        /// <param name="shellPath">Path to shell executable (default: powershell.exe)</param>
        /// <param name="workingDirectory">Initial working directory</param>
        /// <param name="docId">Document ID for MCP push notifications (sets MULTITERMINAL_DOC_ID env var)</param>
        /// <param name="terminalName">Pre-registered terminal name (sets MULTITERMINAL_NAME env var)</param>
        /// <param name="autoRunCommand">Command to run automatically after shell starts (e.g., "claude -r session_id")</param>
        /// <param name="spawnerName">Name of the terminal that spawned this one (sets MULTITERMINAL_SPAWNER env var)</param>
        /// <param name="projectId">Project ID for context injection (sets MULTITERMINAL_PROJECT_ID env var)</param>
        /// <param name="isTeamLead">Whether this terminal is a team lead (sets MULTITERMINAL_TEAM_LEAD env var)</param>
        /// <param name="gatewayProfile">MCP Gateway profile name (sets MCP_GATEWAY_PROFILE env var)</param>
        /// <param name="taskWorktreePath">Per-task worktree path resolved from the active task (sets MULTITERMINAL_TASK_WORKTREE env var). Empty when no task worktree is in play.</param>
        /// <param name="launchNonce">Per-launch proof-of-origin nonce (sets MULTITERMINAL_LAUNCH_NONCE env var). The child echoes it back through register_terminal so the broker/MainForm can verify a placeholder adoption comes from the terminal MT actually launched, not a foreign process that leaked the docId (task fd3437e6).</param>
        /// <param name="claudeProfile">The Claude Code config profile this launch runs under (sets or removes CLAUDE_CONFIG_DIR; ticket c8ee0eec). Null means the Default profile. Already resolved by the caller with <see cref="Services.ClaudeProfileResolver"/>.</param>
        public void Start(int cols, int rows, string shellPath = null, string workingDirectory = null, string docId = null, string terminalName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, string taskWorktreePath = null, string launchNonce = null, Models.ClaudeProfile claudeProfile = null, TerminalLaunchKind launchKind = TerminalLaunchKind.Normal)
        {
            if (_isRunning)
                throw new InvalidOperationException("Terminal is already running");

            _cols = cols;
            _rows = rows;

            if (string.IsNullOrEmpty(shellPath))
            {
                shellPath = FindPowerShell();
            }

            if (string.IsNullOrEmpty(workingDirectory))
            {
                workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            try
            {
                // Note: UTF-8 encoding is set inside the child PowerShell process via -Command string
                // (see envSetup below). We do NOT call SetConsoleCP/SetConsoleOutputCP here because
                // those APIs mutate the parent process's console state, which can corrupt
                // the console subsystem when multiple ConPTY instances are created/destroyed.

                // Create pipes for I/O
                CreatePipes();

                // Create the pseudo console
                CreatePseudoConsole(cols, rows);

                // Start the shell process
                StartProcess(shellPath, workingDirectory, docId, terminalName, autoRunCommand, spawnerName, projectId, isTeamLead, gatewayProfile, taskWorktreePath, launchNonce, claudeProfile, launchKind);

                // Close the pipe ends that belong to the pseudo console.
                // CreatePseudoConsole() duplicates these handles internally, so our
                // originals are no longer needed.  Keeping them open is the root cause
                // of the "stuck terminal" bug: when ClosePseudoConsole() runs later,
                // it releases ConPTY's copies, but if _outputWriteSide is still open
                // there is still a writer on the pipe and _outputReader.Read() blocks
                // forever instead of returning 0 (EOF).
                _inputReadSide?.Dispose();
                _inputReadSide = null;
                _outputWriteSide?.Dispose();
                _outputWriteSide = null;

                // Set running flag BEFORE starting timer/reader (prevents race condition)
                _isRunning = true;

                // Start output flush timer (throttles events to ~60fps max)
                _outputTimer = new Timer(FlushOutputQueue, null, 0, OUTPUT_INTERVAL_MS);

                // Start reading output
                StartReading();

                // Monitor the process for exit — when the process ends, close the
                // pseudoconsole so the output pipe breaks and ReadLoop can detect EOF.
                // ConPTY keeps the pipe open even after the attached process exits,
                // so without this the ReadLoop blocks forever on Read().
                StartProcessWait();
            }
            catch
            {
                Cleanup();
                throw;
            }
        }

        /// <summary>
        /// Writes data to the terminal input.
        /// </summary>
        public void Write(byte[] data)
        {
            if (!_isRunning || _inputWriter == null)
                return;

            try
            {
                _inputWriter.Write(data, 0, data.Length);
                _inputWriter.Flush();
            }
            catch (IOException ex)
            {
                // Pipe broken - process likely exited. Logged, not silent: a write that fails
                // here drops the whole input, which is indistinguishable from a truncated paste
                // (GH #24.3) unless it leaves a trace.
                DebugLogService?.Error("ConPtyTerminal", $"Input write of {data.Length} bytes failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Writes a string to the terminal input.
        /// </summary>
        public void Write(string text)
        {
            Write(Encoding.UTF8.GetBytes(text));
        }

        /// <summary>
        /// Sends a single key to the terminal.
        /// </summary>
        public void SendKey(char key)
        {
            Write(Encoding.UTF8.GetBytes(new char[] { key }));
        }

        /// <summary>
        /// Sends Ctrl+C to interrupt the current process.
        /// </summary>
        public void SendCtrlC()
        {
            Write(new byte[] { 0x03 }); // ETX - Ctrl+C
        }

        /// <summary>
        /// Resizes the terminal.
        /// </summary>
        public void Resize(int cols, int rows)
        {
            if (!_isRunning || _pseudoConsoleHandle == IntPtr.Zero)
                return;

            _cols = cols;
            _rows = rows;

            var size = new NativeMethods.COORD((short)cols, (short)rows);
            NativeMethods.ResizePseudoConsole(_pseudoConsoleHandle, size);
        }

        private string FindPowerShell()
        {
            // Check for PowerShell 7+ (pwsh) first
            string[] pwshPaths = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7-preview", "pwsh.exe"),
            };

            foreach (string path in pwshPaths)
            {
                if (File.Exists(path)) return path;
            }

            // Check PATH for pwsh
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (!string.IsNullOrEmpty(dir))
                {
                    string pwshPath = Path.Combine(dir.Trim(), "pwsh.exe");
                    if (File.Exists(pwshPath)) return pwshPath;
                }
            }

            // Fall back to Windows PowerShell
            return "powershell.exe";
        }

        private void CreatePipes()
        {
            var security = new NativeMethods.SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf(typeof(NativeMethods.SECURITY_ATTRIBUTES)),
                bInheritHandle = true
            };

            // Create input pipe (we write, console reads)
            if (!NativeMethods.CreatePipe(out _inputReadSide, out _inputWriteSide, ref security, 0))
                throw new InvalidOperationException("Failed to create input pipe: " + Marshal.GetLastWin32Error());

            // Create output pipe (console writes, we read)
            if (!NativeMethods.CreatePipe(out _outputReadSide, out _outputWriteSide, ref security, 0))
                throw new InvalidOperationException("Failed to create output pipe: " + Marshal.GetLastWin32Error());

            // Don't inherit our ends of the pipes
            NativeMethods.SetHandleInformation(_inputWriteSide, NativeMethods.HANDLE_FLAG_INHERIT, 0);
            NativeMethods.SetHandleInformation(_outputReadSide, NativeMethods.HANDLE_FLAG_INHERIT, 0);
        }

        private void CreatePseudoConsole(int cols, int rows)
        {
            var size = new NativeMethods.COORD((short)cols, (short)rows);

            int result = NativeMethods.CreatePseudoConsole(
                size,
                _inputReadSide,
                _outputWriteSide,
                0,
                out _pseudoConsoleHandle);

            if (result != 0)
                throw new InvalidOperationException("Failed to create pseudo console. Error: " + result +
                    ". Make sure you're running Windows 10 version 1809 or later.");
        }

        /// <summary>
        /// Builds the <c>MULTITERMINAL_PROJECT_PM</c> assignment for a launch (task 760827ad): <c>'true'</c>
        /// when the terminal has a project and no spawner, otherwise the <c>$null</c> clear form so a stale
        /// value is never inherited. The session-start hook reads it to give the Owner's terminal the
        /// project-manager role. It is deliberately NOT <c>MULTITERMINAL_TEAM_LEAD</c>: that flag follows
        /// <c>isTeamLead</c>, which also picks the terminal's name and permanently sets the profile's team-lead
        /// flag, and is off for a project with no team lead configured — which the Owner ruled is still a PM.
        /// It uses the same <c>string.IsNullOrEmpty</c> tests as the <c>MULTITERMINAL_PROJECT_ID</c> and
        /// <c>MULTITERMINAL_SPAWNER</c> branches in <see cref="Start"/>; change them together, or a
        /// whitespace-only value would be a project for one variable and not the other.
        ///
        /// <para>The decision itself lives in <see cref="TerminalRoles"/> (task ad7f6721), because the tab
        /// title labels the same role. One resolver, two renderings — a private copy here would let the
        /// tab say PM for a terminal this method never gave the role to.</para>
        /// </summary>
        internal static string BuildProjectPmEnvAssignment(string projectId, string spawnerName, TerminalLaunchKind launchKind = TerminalLaunchKind.Normal) =>
            TerminalRoles.IsProjectManager(projectId, spawnerName, launchKind)
                ? ProjectPmSetAssignment
                : ProjectPmClearAssignment;

        internal const string ProjectPmSetAssignment = "$env:MULTITERMINAL_PROJECT_PM = 'true'; ";
        internal const string ProjectPmClearAssignment = "$env:MULTITERMINAL_PROJECT_PM = $null; ";

        /// <summary>
        /// Whether the session in this terminal starts quietly (GitHub #34, task e0fa9d90). Set by the
        /// owner BEFORE <see cref="Start"/>; the caller has already applied
        /// <see cref="TerminalRoles.IsQuietStart"/>. Emitted as <c>MULTITERMINAL_QUIET_START</c>, which
        /// the plugin's SessionStart hook reads to skip the session-start auto-run and prefetch.
        /// </summary>
        public bool QuietStart { get; set; }

        /// <summary>
        /// The model for subagents that name none (ticket b0d2f090), set by the owner BEFORE
        /// <see cref="Start"/> from <see cref="Services.ClaudeModelLaunchPolicy"/>'s decision. Emitted as
        /// <c>CLAUDE_CODE_SUBAGENT_MODEL</c> beside the Claude profile prologue. Null clears the variable.
        /// </summary>
        public string SubagentModel { get; set; }

        /// <summary>
        /// The <c>CLAUDE_CODE_SUBAGENT_MODEL</c> assignment. For null or a name the allow-pattern rejects (the
        /// value is spliced into a PowerShell line, so nothing else may reach it) it is the <c>$null</c> clear
        /// form, like <see cref="BuildQuietStartEnvAssignment"/>: MT's own environment is inherited, so a value
        /// the Owner set at User scope would otherwise leak into a launch that decided on none.
        /// Separate from <see cref="BuildClaudeEnvSetup"/> on purpose: that helper is not given the launch
        /// command (invariant 6 in claude-profiles.md), and this one is not given it either.
        /// </summary>
        internal static string BuildSubagentModelAssignment(string model) =>
            Services.ClaudeModelLaunchPolicy.IsValidModelName(model)
                ? $"$env:CLAUDE_CODE_SUBAGENT_MODEL = '{model}'; "
                : "$env:CLAUDE_CODE_SUBAGENT_MODEL = $null; ";

        /// <summary>
        /// The <c>MULTITERMINAL_QUIET_START</c> assignment: <c>'true'</c> for a quiet start, otherwise the
        /// <c>$null</c> clear form, so a shell started inside a quiet terminal (or an MT launched from
        /// one) can never pass the flag on to a terminal that is not quiet.
        /// </summary>
        internal static string BuildQuietStartEnvAssignment(bool quietStart) =>
            quietStart ? QuietStartSetAssignment : QuietStartClearAssignment;

        internal const string QuietStartSetAssignment = "$env:MULTITERMINAL_QUIET_START = 'true'; ";
        internal const string QuietStartClearAssignment = "$env:MULTITERMINAL_QUIET_START = $null; ";

        /// <summary>
        /// The longest session name Claude Code accepts. A name at this cap was once rejected by
        /// <c>SendMessage</c> even when copied straight out of <c>ListAgents</c> (CLI 2.1.234).
        /// </summary>
        internal const int MaxSessionNameLength = 200;

        /// <summary>
        /// Adds <c>-n '&lt;terminalName&gt;'</c> to a Claude Code launch so the agent's MT name IS the address
        /// other sessions message it by (task 0ff1b520). Returns <paramref name="autoRunCommand"/> unchanged
        /// when the name cannot be used verbatim, or when the command is not a Claude launch.
        ///
        /// <para>WHY HERE, AND NOT IN <c>LaunchCommandBuilder</c>. The name does not exist when the command is
        /// built: <c>MainForm.OnStartScreenJustClaude</c> calls <c>BuildClaudeCommand(null)</c> BEFORE
        /// <c>IdentityPickerDialog</c> runs, and consumes the returned working directory as that picker's
        /// fallback folder, so the call cannot simply move later. <see cref="StartProcess"/> is the one place
        /// that holds BOTH the command and the chosen name, and every launch path funnels through it —
        /// including the hand-rolled sites <c>LaunchFlagContractTests</c> exists to police, which is the
        /// point: a site that forgets a flag cannot forget this one.</para>
        ///
        /// <para>NEVER EMIT A NAME THAT DIFFERS FROM <c>MULTITERMINAL_NAME</c>. Truncating an over-long name,
        /// or rewriting an unusable one, would make a terminal answer to an address its board identity does not
        /// use — the same two-values-drifting-apart fault <see cref="TerminalRoles"/> was extracted to prevent,
        /// reached from the other side. So an unusable name skips the flag entirely and is logged: an
        /// unaddressable terminal is a visible gap, while a silently renamed one routes real messages to the
        /// wrong place. A leading <c>/</c> is refused for the same reason — such names were unaddressable and
        /// displayed as "(untitled)" before CLI 2.1.239, so the name would not be the address even though we
        /// asked for it.</para>
        /// </summary>
        /// <param name="autoRunCommand">The launch command, e.g. <c>claude --mcp-config … ; exit</c>.</param>
        /// <param name="terminalName">The agent's MT name, exactly as <c>MULTITERMINAL_NAME</c> receives it.</param>
        internal static string ApplySessionName(string autoRunCommand, string terminalName)
        {
            if (string.IsNullOrEmpty(autoRunCommand) || string.IsNullOrEmpty(terminalName))
                return autoRunCommand;

            if (!IsClaudeLaunch(autoRunCommand))
                return autoRunCommand;

            // Refuse rather than repair — see the drift note above.
            if (terminalName.Length > MaxSessionNameLength || terminalName.StartsWith('/'))
                return autoRunCommand;

            string safeName = terminalName.Replace("'", "''");
            int claudeTokenEnd = autoRunCommand.IndexOf("claude", StringComparison.Ordinal) + "claude".Length;
            return autoRunCommand.Insert(claudeTokenEnd, $" -n '{safeName}'");
        }

        /// <summary>
        /// Adds a bare <c>--remote-control</c> right after the <c>claude</c> token when <paramref name="enabled"/>
        /// (ticket d096464f, the "Remote Control for every Claude terminal" setting). Returns the command
        /// unchanged when disabled, when it is not a Claude launch (Codex, a plain shell), or when it already
        /// asks for Remote Control.
        /// <para>BARE, NOT <c>--remote-control '&lt;name&gt;'</c>: the remote session's title comes from
        /// <c>-n</c>, which <see cref="ApplySessionName"/> adds in front of this flag, so the terminal's name is
        /// stated once and cannot drift. The flag takes an OPTIONAL name, so whatever follows it must not be a
        /// bare word it would swallow as one. When the code was written (review of ticket d096464f), every
        /// builder of a Claude launch (LaunchCommandBuilder, OracleService.BuildAutoRunCommand, the Claude
        /// Commands setting) followed <c>claude</c> with a <c>-</c> flag; no test feeds their output through
        /// here, so a new builder must keep that true. A command starting with a bare word gets the flag at
        /// the end instead. Not handled, as in <see cref="ApplySessionName"/>: a <c>;</c> or <c>--rc</c>
        /// inside a quoted argument of a hand-written command.</para>
        /// </summary>
        internal static string ApplyRemoteControl(string autoRunCommand, bool enabled)
        {
            if (!enabled || !IsClaudeLaunch(autoRunCommand))
                return autoRunCommand;

            if (System.Text.RegularExpressions.Regex.IsMatch(autoRunCommand, @"(^|\s)--(remote-control|rc)(\s|=|;|$)"))
                return autoRunCommand;

            int claudeTokenEnd = autoRunCommand.IndexOf("claude", StringComparison.Ordinal) + "claude".Length;
            string rest = autoRunCommand.Substring(claudeTokenEnd);
            string next = rest.TrimStart();

            // Followed by a bare word (e.g. a hand-written "claude myprompt"): the flag would take it as the
            // session name. Put the flag at the end of the claude arguments instead, before any "; ...".
            if (next.Length > 0 && next[0] != '-' && next[0] != ';')
            {
                int semicolon = autoRunCommand.IndexOf(';', claudeTokenEnd);
                return semicolon < 0
                    ? autoRunCommand.TrimEnd() + " --remote-control"
                    : autoRunCommand.Insert(semicolon, " --remote-control");
            }

            return autoRunCommand.Insert(claudeTokenEnd, " --remote-control");
        }

        /// <summary>
        /// True when the command's FIRST token is exactly <c>claude</c>. Deliberately not a
        /// <c>Contains("claude")</c>: the Codex launch resolves paths that can contain the word, and a
        /// substring match would splice a Claude-only flag into a Codex command line.
        /// </summary>
        private static bool IsClaudeLaunch(string autoRunCommand)
        {
            if (string.IsNullOrEmpty(autoRunCommand))
                return false;

            string trimmed = autoRunCommand.TrimStart();
            if (!trimmed.StartsWith("claude", StringComparison.Ordinal))
                return false;

            // "claude" alone, or followed by a separator — never "claudette".
            return trimmed.Length == "claude".Length || !char.IsLetterOrDigit(trimmed["claude".Length]);
        }

        internal const string NoFlickerAssignment = "$env:CLAUDE_CODE_NO_FLICKER = '1'; ";

        /// <summary>
        /// The Claude Code part of the launch environment, appended last to <c>envSetup</c>: the
        /// flicker-free renderer flag, then the Claude profile prologue (ticket c8ee0eec).
        /// <para>EVERY pane MT starts gets the prologue, whatever its auto-run command is. This method
        /// is deliberately not given the command, so it cannot make the prologue depend on it. It once
        /// did (only a command whose first token was <c>claude</c>, or a plain shell, got one), and a
        /// pane started through a full path to <c>claude.exe</c> or a wrapper script then ran Claude
        /// under whatever CLAUDE_CONFIG_DIR the shell already had: another profile, with nothing on
        /// screen to say so. A command that does not read the two variables (the Codex launcher) is
        /// unaffected by having them set, so there is nothing to protect by leaving them out.</para>
        /// <para>An exception from <paramref name="getProfilePrologue"/> (normally
        /// <see cref="Services.ClaudeProfileResolver.GetPrologue(Models.ClaudeProfile)"/>) is NOT
        /// caught: a launch whose profile cannot be applied does not start. The same rule as a headless
        /// agent, where <c>GetEnvironment</c> throws out of <c>AgentProcess.SpawnAsync</c> before any
        /// process exists.</para>
        /// </summary>
        internal static string BuildClaudeEnvSetup(Func<string> getProfilePrologue) =>
            NoFlickerAssignment + (getProfilePrologue() ?? "");

        /// <summary>
        /// Redacts the <c>MULTITERMINAL_LAUNCH_NONCE</c> assignment from a launch command line before it
        /// is written to <see cref="DebugLogService"/> (task fd3437e6). The launch nonce is a live secret;
        /// debug-log output is readable by agents via the <c>debug_logs</c> MCP tool, so logging the raw
        /// value would let any agent recover and replay it. Only the single-quoted nonce value is replaced
        /// with a placeholder — the non-secret <c>MULTITERMINAL_*</c> assignments (docId, name, dirs) are
        /// left intact, and the <c>= $null</c> clear form (no quoted value) is not matched. Pure + internal
        /// so it is unit-tested (InternalsVisibleTo → MultiTerminal.Tests) without launching a process.
        /// </summary>
        internal static string RedactLaunchNonceForLog(string commandLine) =>
            string.IsNullOrEmpty(commandLine)
                ? commandLine
                : System.Text.RegularExpressions.Regex.Replace(
                    commandLine,
                    @"(\$env:MULTITERMINAL_LAUNCH_NONCE = ')[^']*(')",
                    "$1***REDACTED***$2");

        private void StartProcess(string shellPath, string workingDirectory, string docId, string terminalName = null, string autoRunCommand = null, string spawnerName = null, string projectId = null, bool isTeamLead = false, string gatewayProfile = null, string taskWorktreePath = null, string launchNonce = null, Models.ClaudeProfile claudeProfile = null, TerminalLaunchKind launchKind = TerminalLaunchKind.Normal)
        {
            DebugLogService?.Info("ConPtyTerminal", $"StartProcess ===== START =====");
            DebugLogService?.Trace("ConPtyTerminal", $"shellPath: '{shellPath}'");
            DebugLogService?.Trace("ConPtyTerminal", $"workingDirectory: '{workingDirectory}'");
            DebugLogService?.Trace("ConPtyTerminal", $"docId: '{docId ?? "null"}'");
            DebugLogService?.Trace("ConPtyTerminal", $"terminalName: '{terminalName ?? "null"}'");
            DebugLogService?.Trace("ConPtyTerminal", $"autoRunCommand: '{autoRunCommand ?? "null"}'");

            // Initialize attribute list
            IntPtr attrListSize = IntPtr.Zero;
            NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);

            _attributeList = Marshal.AllocHGlobal(attrListSize);

            if (!NativeMethods.InitializeProcThreadAttributeList(_attributeList, 1, 0, ref attrListSize))
                throw new InvalidOperationException("Failed to initialize attribute list: " + Marshal.GetLastWin32Error());

            // Set pseudo console attribute
            if (!NativeMethods.UpdateProcThreadAttribute(
                _attributeList,
                0,
                NativeMethods.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                _pseudoConsoleHandle,
                (IntPtr)IntPtr.Size,
                IntPtr.Zero,
                IntPtr.Zero))
            {
                throw new InvalidOperationException("Failed to update attribute list: " + Marshal.GetLastWin32Error());
            }

            // Create startup info
            var startupInfo = new NativeMethods.STARTUPINFOEX
            {
                StartupInfo = new NativeMethods.STARTUPINFO
                {
                    cb = Marshal.SizeOf(typeof(NativeMethods.STARTUPINFOEX))
                },
                lpAttributeList = _attributeList
            };

            // Build command line with execution policy bypass
            // Include prompt function that sets window title to current directory (for recent folders tracking)
            // Set MULTITERMINAL_DOC_ID and MULTITERMINAL_NAME environment variables for MCP
            DebugLogService?.Trace("ConPtyTerminal", $"Building environment setup...");
            // Force UTF-8 encoding in the child PowerShell process for correct international character handling
            string envSetup = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; [Console]::InputEncoding = [System.Text.Encoding]::UTF8; ";

            // Escape single quotes in all values before interpolating into the PowerShell -Command string.
            // In PowerShell single-quoted strings, a literal single quote is represented as ''.
            // Without escaping, a value like abc'; Start-Process calc; $x=' would break out of the string.
            // Never launch a terminal MCP-invisible: a missing docId means our
            // statusline.js early-exits (it requires MULTITERMINAL_DOC_ID) and the HUD
            // has no per-terminal file to read. Auto-generate a fallback docId rather than
            // silently launching without one (task 1ba59334 defense-in-depth). All current
            // interactive callers pass a populated docId, so this only guards future/edge
            // callers — but it makes "unidentified terminal" structurally impossible.
            if (string.IsNullOrEmpty(docId))
            {
                docId = Guid.NewGuid().ToString("N").Substring(0, 8);
                DebugLogService?.Warning("ConPtyTerminal", $"NO docId supplied - generated fallback MULTITERMINAL_DOC_ID = '{docId}'");
            }
            string safeDocId = docId.Replace("'", "''");
            envSetup += $"$env:MULTITERMINAL_DOC_ID = '{safeDocId}'; ";
            DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_DOC_ID = '{docId}'");

            // Per-launch proof-of-origin nonce (fd3437e6): a fresh secret MT injects into THIS
            // child only and also seeds on the broker placeholder. The child echoes it back via
            // register_terminal; the broker/MainForm require it to match before letting the
            // registration adopt+promote an "Unassigned" placeholder — so a foreign process that
            // merely leaked MULTITERMINAL_DOC_ID (but not this nonce) can't claim the identity.
            // Clear-when-absent for the same anti-inheritance reason as the vars below.
            if (!string.IsNullOrEmpty(launchNonce))
            {
                string safeLaunchNonce = launchNonce.Replace("'", "''");
                envSetup += $"$env:MULTITERMINAL_LAUNCH_NONCE = '{safeLaunchNonce}'; ";
                DebugLogService?.Trace("ConPtyTerminal", "Setting MULTITERMINAL_LAUNCH_NONCE (proof-of-origin)");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_LAUNCH_NONCE = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MULTITERMINAL_LAUNCH_NONCE");
            }

            // When a value is NOT supplied, explicitly CLEAR the variable instead of leaving
            // it to be inherited from this process's environment (ab50355f). If MT.exe itself
            // carries stale MULTITERMINAL_* values (launched from a dev shell, or a shell
            // inside a prior MT), an un-named child would inherit a FOREIGN identity and
            // register against another terminal's docId/name — the statusline-migration /
            // header-cross vector. In PowerShell, assigning $null removes the env var.
            if (!string.IsNullOrEmpty(terminalName))
            {
                string safeTerminalName = terminalName.Replace("'", "''");
                envSetup += $"$env:MULTITERMINAL_NAME = '{safeTerminalName}'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_NAME = '{terminalName}'");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_NAME = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", $"NO terminalName - clearing MULTITERMINAL_NAME (no inheritance)");
            }

            if (!string.IsNullOrEmpty(spawnerName))
            {
                string safeSpawnerName = spawnerName.Replace("'", "''");
                envSetup += $"$env:MULTITERMINAL_SPAWNER = '{safeSpawnerName}'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_SPAWNER = '{spawnerName}'");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_SPAWNER = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MULTITERMINAL_SPAWNER");
            }

            if (!string.IsNullOrEmpty(projectId))
            {
                string safeProjectId = projectId.Replace("'", "''");
                envSetup += $"$env:MULTITERMINAL_PROJECT_ID = '{safeProjectId}'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_PROJECT_ID = '{projectId}'");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_PROJECT_ID = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MULTITERMINAL_PROJECT_ID");
            }

            if (isTeamLead)
            {
                envSetup += "$env:MULTITERMINAL_TEAM_LEAD = 'true'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_TEAM_LEAD = 'true'");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_TEAM_LEAD = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MULTITERMINAL_TEAM_LEAD");
            }

            string projectPmAssignment = BuildProjectPmEnvAssignment(projectId, spawnerName, launchKind);
            envSetup += projectPmAssignment;
            DebugLogService?.Trace("ConPtyTerminal", projectPmAssignment == ProjectPmSetAssignment
                ? "Setting MULTITERMINAL_PROJECT_PM = 'true'"
                : "Clearing inherited MULTITERMINAL_PROJECT_PM");

            envSetup += BuildQuietStartEnvAssignment(QuietStart);
            DebugLogService?.Trace("ConPtyTerminal", QuietStart
                ? "Setting MULTITERMINAL_QUIET_START = 'true'"
                : "Clearing inherited MULTITERMINAL_QUIET_START");

            if (!string.IsNullOrEmpty(gatewayProfile))
            {
                string safeGatewayProfile = gatewayProfile.Replace("'", "''");
                envSetup += $"$env:MCP_GATEWAY_PROFILE = '{safeGatewayProfile}'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MCP_GATEWAY_PROFILE = '{gatewayProfile}'");
            }
            else
            {
                envSetup += "$env:MCP_GATEWAY_PROFILE = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MCP_GATEWAY_PROFILE");
            }

            if (!string.IsNullOrEmpty(taskWorktreePath))
            {
                string safeWorktreePath = taskWorktreePath.Replace("'", "''");
                envSetup += $"$env:MULTITERMINAL_TASK_WORKTREE = '{safeWorktreePath}'; ";
                DebugLogService?.Trace("ConPtyTerminal", $"Setting MULTITERMINAL_TASK_WORKTREE = '{taskWorktreePath}'");
            }
            else
            {
                envSetup += "$env:MULTITERMINAL_TASK_WORKTREE = $null; ";
                DebugLogService?.Trace("ConPtyTerminal", "Clearing inherited MULTITERMINAL_TASK_WORKTREE");
            }

            // Point git and gh at the bot identity (task b42b1883, item 6). Everything added here is a
            // file path or a git config KEY — no credential — so nothing new needs redacting before
            // this command line is logged. That is asserted by AgentGitIdentityWiringTests rather than
            // promised; if it ever stops being true, the design has drifted back toward a credential in
            // the environment and must be re-examined instead of gaining another redaction rule.
            string scriptsDirectory = Services.AgentGitIdentityWiring.ResolveScriptsDirectory();
            if (Services.AgentGitIdentityWiring.ScriptsArePresent(scriptsDirectory))
            {
                string shimDirectory = Services.AgentGitIdentityWiring.EnsureGhLauncher(
                    scriptsDirectory,
                    Services.AgentGitIdentityWiring.ResolveShimDirectory(),
                    message => DebugLogService?.Trace("ConPtyTerminal", message));

                envSetup += Services.AgentGitIdentityWiring.BuildEnvironmentSetup(scriptsDirectory, shimDirectory);
                DebugLogService?.Trace(
                    "ConPtyTerminal",
                    shimDirectory != null
                        ? "Wired git credential helper + gh shim for the bot identity"
                        : "Wired git credential helper; gh launcher unavailable");
            }
            else
            {
                // Same anti-inheritance rule the MULTITERMINAL_* variables follow: rather than let a
                // child inherit MT's own GIT_CONFIG_* and end up pointed at a helper that is not
                // there, clear them.
                envSetup += Services.AgentGitIdentityWiring.BuildEnvironmentClear();
                DebugLogService?.Trace("ConPtyTerminal", "Bot-identity scripts not found; cleared inherited git wiring");
            }

            // Enable flicker-free alternate-screen renderer for Claude Code, then put the launch under
            // its Claude profile (ticket c8ee0eec), whatever the pane runs: a plain shell, `claude`, a
            // full path to claude.exe, a wrapper script or Codex. The prologue comes from the resolver and nowhere
            // else: it is what keeps the Default profile from ever pointing CLAUDE_CONFIG_DIR at
            // %USERPROFILE%\.claude. A profile whose prologue cannot be built REFUSES the launch (Owner
            // decision 2026-10-10): running on the shell's own environment would be a silent move to
            // another profile. MainForm refuses such a profile before it gets here; this is the backstop.
            try
            {
                envSetup += BuildClaudeEnvSetup(() => Services.ClaudeProfileResolver.GetPrologue(claudeProfile));
            }
            catch (ArgumentException ex)
            {
                DebugLogService?.Error("ConPtyTerminal", $"Launch refused: Claude profile '{claudeProfile?.Name}' cannot be applied: {ex.Message}");
                throw new Services.ClaudeProfileRefusedException(
                    $"Claude profile '{claudeProfile?.Name}' cannot be applied, so nothing was started. Fix its folder in Settings > Claude Profiles. ({ex.Message})",
                    ex);
            }

            // The model subagents use when they name none (ticket b0d2f090), beside the profile prologue. Per the
            // docs it does not reach the built-in Explore and Plan agents, and an agent's own frontmatter or the
            // Agent tool's model parameter outrank it.
            envSetup += BuildSubagentModelAssignment(SubagentModel);

            string promptFunc = "function prompt { $Host.UI.RawUI.WindowTitle = $PWD.Path; return \\\"PS $($PWD.Path)> \\\" }";

            // If autoRunCommand is specified, append it after the prompt function setup
            // IMPORTANT: Add cd command before autoRunCommand so Claude Code runs from correct directory.
            //
            // Launch-at-root strategy (task 0134ec2f, supersedes AC7 c6ed236c):
            // we emit a SINGLE cd to repoRoot (the caller passes repo root as
            // workingDirectory) and DO NOT narrow into the task worktree here.
            // The old second `cd '<worktree>'` pinned the harness cwd to the
            // worktree — when the task completed and the worktree was pruned, the
            // shell was stranded inside a deleted dir and `git worktree remove`
            // could not remove its own cwd. Instead the session-start skill now
            // calls EnterWorktree(path=.claude/worktrees/<id>) to switch the
            // process into the worktree (CLI >= 2.1.157), and ExitWorktree(keep)
            // returns to repoRoot before prune. MULTITERMINAL_TASK_WORKTREE is
            // still exported above so the skill + MCP tools resolve the path.
            // CWD STRATEGY (ExitWorktree-compatibility experiment): do NOT pass a
            // native working directory to CreateProcess (lpCurrentDirectory=null below,
            // so the child inherits the host's cwd). Instead `cd` into the project
            // folder in the shell itself, then run the autoRunCommand. Passing an
            // explicit native working directory is suspected of making the Claude Code
            // harness classify the session as a cwd-overridden / isolated agent, which
            // makes ExitWorktree refuse to run and breaks the EnterWorktree/ExitWorktree
            // worktree lifecycle (task 0134ec2f follow-up). The shell `cd` lands the
            // session in the project folder the "normal interactive" way instead.
            string cdPrefix = "";
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                // Escape single quotes to prevent PowerShell injection via path names.
                string safeWorkDir = workingDirectory.Replace("'", "''");
                cdPrefix = $"cd '{safeWorkDir}'; ";
            }

            string autoRun = "";
            if (!string.IsNullOrEmpty(autoRunCommand))
            {
                // Name the Claude session after the agent, so the MT name IS the address peers use
                // (task 0ff1b520). Applied here because this is the only place holding both the
                // command and the chosen name — see ApplySessionName for why not LaunchCommandBuilder.
                // Remote Control (ticket d096464f): when the setting is on, every Claude pane is also reachable
                // from claude.ai/code and the Claude app. Added first so -n lands in front of it; the remote
                // session takes its title from -n, so it carries the terminal's name.
                bool remoteControl = Services.SettingsService.Default.GetRemoteControlAllTerminals();
                string remoteCommand = ApplyRemoteControl(autoRunCommand, remoteControl);
                if (!string.Equals(remoteCommand, autoRunCommand, StringComparison.Ordinal))
                {
                    DebugLogService?.Trace("ConPtyTerminal", "Remote Control on for this Claude session (setting)");
                }

                autoRunCommand = remoteCommand;
                string namedCommand = ApplySessionName(autoRunCommand, terminalName);
                if (!string.Equals(namedCommand, autoRunCommand, StringComparison.Ordinal))
                {
                    DebugLogService?.Trace("ConPtyTerminal", $"Naming Claude session -n '{terminalName}'");
                }
                else if (!string.IsNullOrEmpty(terminalName) && IsClaudeLaunch(autoRunCommand))
                {
                    // Refused rather than repaired: the name would not have survived verbatim, and an
                    // address that differs from MULTITERMINAL_NAME is worse than none.
                    DebugLogService?.Trace(
                        "ConPtyTerminal",
                        $"NOT naming Claude session - terminalName unusable verbatim (length {terminalName.Length}, leading slash {terminalName.StartsWith('/')})");
                }

                autoRun = $"; {namedCommand}";
            }
            else
            {
                DebugLogService?.Trace("ConPtyTerminal", $"NO autoRunCommand - terminal will start with prompt only");
            }

            // Use -NoExit only for plain shells (no autoRunCommand). When an autoRunCommand is
            // specified (e.g. Claude Code), PowerShell should exit after the command finishes so
            // that ProcessExited fires and the terminal returns to the Start Screen.
            string noExit = string.IsNullOrEmpty(autoRunCommand) ? "-NoExit " : "";
            string commandLine = $"\"{shellPath}\" -NoLogo -ExecutionPolicy Bypass {noExit}-Command \"{envSetup}{cdPrefix}{promptFunc}{autoRun}\"";
            // fd3437e6: the command line embeds $env:MULTITERMINAL_LAUNCH_NONCE = '<secret>', and
            // DebugLogService output is readable by agents via the debug_logs MCP tool — logging the
            // raw value would let any agent recover a LIVE nonce and replay the placeholder adoption
            // this ticket exists to block (codex-security-auditor A01/CWE-200). Redact ONLY the nonce
            // assignment before logging; the real value still goes to CreateProcess unchanged.
            string loggedCommandLine = RedactLaunchNonceForLog(commandLine);
            DebugLogService?.Trace("ConPtyTerminal", $"Final command line:");
            DebugLogService?.Trace("ConPtyTerminal", $"{loggedCommandLine}");

            // Create process
            DebugLogService?.Trace("ConPtyTerminal", $"Calling CreateProcess...");
            if (!NativeMethods.CreateProcess(
                null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                NativeMethods.EXTENDED_STARTUPINFO_PRESENT,
                IntPtr.Zero,
                null, // lpCurrentDirectory: NULL => inherit host cwd. The shell `cd`'s into
                      // the project folder (cdPrefix above) so the session is NOT launched
                      // with a native cwd override (ExitWorktree-compatibility experiment).
                ref startupInfo,
                out var processInfo))
            {
                DebugLogService?.Error("ConPtyTerminal", $"CreateProcess FAILED: {Marshal.GetLastWin32Error()}");
                throw new InvalidOperationException("Failed to create process: " + Marshal.GetLastWin32Error());
            }

            DebugLogService?.Trace("ConPtyTerminal", $"CreateProcess succeeded!");
            DebugLogService?.Trace("ConPtyTerminal", $"Process handle: {processInfo.hProcess}");
            DebugLogService?.Trace("ConPtyTerminal", $"Thread handle: {processInfo.hThread}");

            _processHandle = processInfo.hProcess;
            _threadHandle = processInfo.hThread;

            // Assign the process to a Job Object so that all child processes (Claude Code,
            // McpGateway, node.js MCP server) are terminated when we kill the job.
            // Without this, TerminateProcess only kills the immediate PowerShell child,
            // leaving orphaned grandchildren that hold ConPTY pipe handles open and can
            // corrupt the console driver state.
            CreateJobAndAssignProcess();

            // Create streams for I/O
            _inputWriter = new FileStream(_inputWriteSide, FileAccess.Write);
            _outputReader = new FileStream(_outputReadSide, FileAccess.Read);

            DebugLogService?.Info("ConPtyTerminal", $"StartProcess ===== COMPLETE =====");
        }

        /// <summary>
        /// Creates a Windows Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE and assigns
        /// the shell process to it. When the job handle is closed (during Cleanup), Windows
        /// terminates the entire process tree — shell, Claude Code, McpGateway, node.js, etc.
        /// </summary>
        private void CreateJobAndAssignProcess()
        {
            try
            {
                _jobHandle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
                if (_jobHandle == IntPtr.Zero)
                {
                    DebugLogService?.Error("ConPtyTerminal", $"CreateJobObject failed: {Marshal.GetLastWin32Error()}");
                    return;
                }

                // Configure the job to kill all processes when the job handle is closed
                var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };

                int infoSize = Marshal.SizeOf(typeof(NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr infoPtr = Marshal.AllocHGlobal(infoSize);
                try
                {
                    Marshal.StructureToPtr(info, infoPtr, false);
                    if (!NativeMethods.SetInformationJobObject(_jobHandle, NativeMethods.JobObjectExtendedLimitInformation, infoPtr, (uint)infoSize))
                    {
                        DebugLogService?.Error("ConPtyTerminal", $"SetInformationJobObject failed: {Marshal.GetLastWin32Error()}");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(infoPtr);
                }

                if (!NativeMethods.AssignProcessToJobObject(_jobHandle, _processHandle))
                {
                    DebugLogService?.Error("ConPtyTerminal", $"AssignProcessToJobObject failed: {Marshal.GetLastWin32Error()}");
                }
                else
                {
                    DebugLogService?.Info("ConPtyTerminal", "Process assigned to job object — entire tree will be killed on cleanup");
                }
            }
            catch (Exception ex)
            {
                DebugLogService?.Error("ConPtyTerminal", $"Job object setup failed: {ex.Message}");
            }
        }

        private void StartReading()
        {
            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "ConPTY Read Thread"
            };
            _readThread.Start();
        }

        /// <summary>
        /// Waits for the shell process to exit, then closes the pseudoconsole.
        /// ConPTY keeps its output pipe open independently of the process lifetime,
        /// so ReadLoop would block on Read() forever without this.
        /// Closing the pseudoconsole breaks the pipe, allowing ReadLoop to detect
        /// EOF and fire the ProcessExited event.
        /// </summary>
        private void StartProcessWait()
        {
            _processWaitThread = new Thread(() =>
            {
                try
                {
                    NativeMethods.WaitForSingleObject(_processHandle, NativeMethods.INFINITE);
                    DebugLogService?.Info("ConPtyTerminal", "Process exited, closing pseudoconsole to unblock ReadLoop");

                    if (!_isDisposed && _pseudoConsoleHandle != IntPtr.Zero)
                    {
                        NativeMethods.ClosePseudoConsole(_pseudoConsoleHandle);
                        _pseudoConsoleHandle = IntPtr.Zero;
                    }
                }
                catch (Exception ex)
                {
                    DebugLogService?.Error("ConPtyTerminal", $"ProcessWait error: {ex.Message}");
                }
            })
            {
                IsBackground = true,
                Name = "ConPTY Process Wait"
            };
            _processWaitThread.Start();
        }

        private void ReadLoop()
        {
            byte[] buffer = new byte[4096];

            try
            {
                while (!_isDisposed && _isRunning)
                {
                    int bytesRead = _outputReader.Read(buffer, 0, buffer.Length);
                    if (bytesRead > 0)
                    {
                        byte[] data = new byte[bytesRead];
                        Array.Copy(buffer, data, bytesRead);
                        // Queue data instead of firing event directly (throttling)
                        _outputQueue.Enqueue(data);
                    }
                    else
                    {
                        // End of stream - process exited
                        break;
                    }
                }
            }
            catch (IOException)
            {
                // Pipe closed
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
            finally
            {
                if (_isRunning)
                {
                    _isRunning = false;
                    try
                    {
                        ProcessExited?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        DebugLogService?.Error("ConPtyTerminal", $"ProcessExited handler error: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Timer callback that flushes queued output data.
        /// Batches multiple reads into a single event to reduce UI thread load.
        /// Handles UTF-8 multi-byte sequences that may be split across reads by
        /// holding trailing incomplete bytes until the next flush.
        /// </summary>
        private void FlushOutputQueue(object state)
        {
            if (_isDisposed || !_isRunning) return;

            // Dequeue all pending data and combine into a single batch
            var allData = new List<byte>();

            // Prepend any incomplete UTF-8 sequence held from the previous flush
            if (_utf8Remainder.Length > 0)
            {
                allData.AddRange(_utf8Remainder);
                _utf8Remainder = Array.Empty<byte>();
            }

            while (_outputQueue.TryDequeue(out byte[] data))
            {
                allData.AddRange(data);
            }

            if (allData.Count > 0)
            {
                // Detect trailing incomplete UTF-8 sequence and hold it back
                byte[] complete = StripIncompleteUtf8Tail(allData.ToArray(), out byte[] remainder);
                _utf8Remainder = remainder;

                if (complete.Length > 0)
                {
                    try
                    {
                        DataReceived?.Invoke(complete);
                    }
                    catch (Exception ex)
                    {
                        DebugLogService?.Error("ConPtyTerminal", $"DataReceived handler error: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Splits a byte array at the boundary of any incomplete trailing UTF-8 sequence.
        /// Returns the complete portion and sets remainder to the incomplete tail bytes.
        /// </summary>
        private static byte[] StripIncompleteUtf8Tail(byte[] data, out byte[] remainder)
        {
            int splitAt = data.Length;

            // Walk backwards from end to find start of last potential multi-byte sequence
            for (int i = data.Length - 1; i >= 0 && i >= data.Length - 4; i--)
            {
                byte b = data[i];

                if (b >= 0xF0) // 4-byte sequence leader: needs 3 more bytes
                {
                    int needed = 4;
                    if (data.Length - i < needed) { splitAt = i; }
                    break;
                }
                else if (b >= 0xE0) // 3-byte sequence leader: needs 2 more bytes
                {
                    int needed = 3;
                    if (data.Length - i < needed) { splitAt = i; }
                    break;
                }
                else if (b >= 0xC0) // 2-byte sequence leader: needs 1 more byte
                {
                    int needed = 2;
                    if (data.Length - i < needed) { splitAt = i; }
                    break;
                }
                else if (b < 0x80)
                {
                    // ASCII byte — sequence boundary is clear, nothing incomplete
                    break;
                }
                // 0x80–0xBF: continuation byte — keep scanning backwards
            }

            if (splitAt == data.Length)
            {
                remainder = Array.Empty<byte>();
                return data;
            }

            remainder = new byte[data.Length - splitAt];
            Array.Copy(data, splitAt, remainder, 0, remainder.Length);

            byte[] complete = new byte[splitAt];
            Array.Copy(data, 0, complete, 0, splitAt);
            return complete;
        }

        private void Cleanup()
        {
            _isRunning = false;

            // Stop output timer
            try { _outputTimer?.Dispose(); } catch { }
            _outputTimer = null;

            // === CRITICAL: Terminate the process tree FIRST ===
            // This must happen before closing handles, because _processWaitThread is blocked
            // on WaitForSingleObject(_processHandle). Killing the process unblocks the wait,
            // which allows us to safely join _processWaitThread before closing handles.

            // Use the Job Object to kill the entire process tree (shell + Claude Code +
            // McpGateway + node.js). This prevents orphaned grandchildren that hold ConPTY
            // pipe handles open and can corrupt the console driver state.
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.TerminateJobObject(_jobHandle, 0);
                DebugLogService?.Info("ConPtyTerminal", "Terminated job object (entire process tree)");
            }
            else if (_processHandle != IntPtr.Zero)
            {
                // Fallback: no job object, terminate just the immediate child
                uint exitCode;
                if (NativeMethods.GetExitCodeProcess(_processHandle, out exitCode) && exitCode == NativeMethods.STILL_ACTIVE)
                {
                    NativeMethods.TerminateProcess(_processHandle, 0);
                }
            }

            // === Join _processWaitThread BEFORE closing handles ===
            // Now that the process is dead, WaitForSingleObject will return and the thread
            // can exit. We MUST join it before closing _processHandle / _pseudoConsoleHandle
            // to prevent handle-use-after-close (which can corrupt the console driver).
            if (_processWaitThread != null && _processWaitThread.IsAlive)
            {
                _processWaitThread.Join(2000);
            }
            _processWaitThread = null;

            // Close pseudo console (safe now — _processWaitThread is done)
            if (_pseudoConsoleHandle != IntPtr.Zero)
            {
                NativeMethods.ClosePseudoConsole(_pseudoConsoleHandle);
                _pseudoConsoleHandle = IntPtr.Zero;
            }

            // Close streams
            try { _inputWriter?.Dispose(); } catch { }
            try { _outputReader?.Dispose(); } catch { }
            _inputWriter = null;
            _outputReader = null;

            // Close pipe handles
            try { _inputReadSide?.Dispose(); } catch { }
            try { _inputWriteSide?.Dispose(); } catch { }
            try { _outputReadSide?.Dispose(); } catch { }
            try { _outputWriteSide?.Dispose(); } catch { }
            _inputReadSide = null;
            _inputWriteSide = null;
            _outputReadSide = null;
            _outputWriteSide = null;

            // Close process and thread handles (safe now — all threads are done)
            if (_processHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_processHandle);
                _processHandle = IntPtr.Zero;
            }

            if (_threadHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_threadHandle);
                _threadHandle = IntPtr.Zero;
            }

            // Close job handle
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }

            // Clean up attribute list
            if (_attributeList != IntPtr.Zero)
            {
                NativeMethods.DeleteProcThreadAttributeList(_attributeList);
                Marshal.FreeHGlobal(_attributeList);
                _attributeList = IntPtr.Zero;
            }

            // Wait for read thread
            if (_readThread != null && _readThread.IsAlive)
            {
                _readThread.Join(1000);
            }
            _readThread = null;
        }

        /// <summary>
        /// Stops the running terminal process and cleans up resources, but keeps the terminal
        /// reusable (Start() can be called again). Use this for "return to Home" scenarios
        /// where the tab stays open but the shell session ends.
        /// </summary>
        public void Stop()
        {
            if (_isDisposed || !_isRunning) return;
            Cleanup();
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            if (disposing)
            {
                // Full teardown — safe to touch managed disposables + join threads.
                Cleanup();
            }
            else
            {
                // Finalizer path — only release unmanaged OS handles. Managed disposables
                // and threads are finalized separately by the GC; touching them here is
                // undefined behavior.
                CloseUnmanagedHandles();
            }
        }

        // Unmanaged-only handle release. Safe from both Dispose(true) via Cleanup and
        // Dispose(false) from the finalizer. Idempotent — each handle is nulled after close.
        private void CloseUnmanagedHandles()
        {
            if (_pseudoConsoleHandle != IntPtr.Zero)
            {
                NativeMethods.ClosePseudoConsole(_pseudoConsoleHandle);
                _pseudoConsoleHandle = IntPtr.Zero;
            }
            if (_processHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_processHandle);
                _processHandle = IntPtr.Zero;
            }
            if (_threadHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_threadHandle);
                _threadHandle = IntPtr.Zero;
            }
            if (_jobHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
            if (_attributeList != IntPtr.Zero)
            {
                NativeMethods.DeleteProcThreadAttributeList(_attributeList);
                Marshal.FreeHGlobal(_attributeList);
                _attributeList = IntPtr.Zero;
            }
        }

        // Required by CA2216: owning unmanaged handles obliges us to release them even if
        // Dispose() was never called. Finalizer path only runs CloseUnmanagedHandles().
        ~ConPtyTerminal()
        {
            Dispose(false);
        }
    }
}
