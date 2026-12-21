using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MultiTerminal.Models;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Stops OpenAI Codex plugin broker processes whose working folder is inside a folder MT is
    /// about to delete (a task worktree being pruned, or an orphan worktree dir the janitor sweeps).
    ///
    /// <para>The Codex Claude Code plugin starts one long-lived broker per working folder:
    /// <c>node …\openai-codex\…\scripts\app-server-broker.mjs serve … --cwd &lt;folder&gt;</c>, with
    /// codex.js / codex.exe children. Its SessionEnd hook only tears down the broker for the
    /// session's own cwd, so a broker started with <c>--cwd</c> set to an MT worktree lives
    /// forever. Its process cwd is the worktree, which makes <c>git worktree remove</c> fail
    /// ("Permission denied") and leaves an empty folder that cannot be deleted — a stranded dir.</para>
    ///
    /// <para>Identity comes from the command line, never the pid alone: the executable must be
    /// node, the script must be <c>scripts\app-server-broker.mjs</c> under an <c>openai-codex</c>
    /// plugin folder, followed by <c>serve</c>, and the <c>--cwd</c> value must equal the folder or
    /// lie inside it. Right before stopping, the command line is re-read through a handle that is
    /// then held for the kill, so a pid reused by another process in between is never stopped.
    /// Nothing here throws: a failure is logged and the caller's removal proceeds as it would have
    /// without the reaper.</para>
    ///
    /// <para>A Codex job talks to Codex THROUGH the broker, so stopping the broker ends the job,
    /// and a read-only review leaves the worktree clean. While a plugin job process for the folder
    /// is running (<c>codex-companion.mjs … --cwd &lt;wt&gt;</c>, e.g. the detached
    /// <c>task-worker</c>) no broker there is stopped; if that strands the dir, a later janitor
    /// sweep removes it once the job has ended. A job started without <c>--cwd</c> names no folder
    /// on its command line and cannot be recognised this way.</para>
    /// </summary>
    internal sealed class CodexBrokerReaper
    {
        private const string LogSource = "CodexBrokerReaper";
        private const string BrokerScriptName = "app-server-broker.mjs";
        private const string JobScriptName = "codex-companion.mjs";
        private const string PluginScriptDir = "scripts";
        private const string PluginFolderPrefix = "openai-codex";

        private static DebugLogService _log;

        private readonly ICodexBrokerProcessHost _host;
        private readonly Action<string> _clearBrokerState;

        /// <summary>The production reaper, backed by the real process table and plugin state.</summary>
        public static CodexBrokerReaper Default { get; } =
            new CodexBrokerReaper(new WindowsCodexBrokerProcessHost(), folder => CodexBrokerHealthService.ClearBrokerStateFor(folder));

        /// <param name="host">Process-table seam.</param>
        /// <param name="clearBrokerState">Called with the folder after at least one broker was
        /// stopped, while the folder still exists, to clear the plugin's state that names the dead
        /// broker. Null skips it (tests).</param>
        public CodexBrokerReaper(ICodexBrokerProcessHost host, Action<string> clearBrokerState = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _clearBrokerState = clearBrokerState;
        }

        /// <summary>
        /// Wires the shared <see cref="DebugLogService"/> sink (called once by MainForm). Before
        /// wiring, or in unit tests, output falls back to <see cref="Debug.WriteLine(string)"/>.
        /// </summary>
        public static void SetLogger(DebugLogService logger) => _log = logger;

        /// <summary>
        /// True when <see cref="StopBrokersIn"/> would find a broker to stop: one is running for
        /// the folder and no Codex job is. Read-only. Never throws.
        /// </summary>
        public bool HasStoppableBrokerIn(string folder)
        {
            try
            {
                string target = NormalizeFolder(folder);
                return target != null && FindStoppableBrokers(target).Count > 0;
            }
            catch (Exception ex)
            {
                Log(DebugLogLevel.Error, $"HasStoppableBrokerIn({folder}) failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Stops every Codex broker whose <c>--cwd</c> is <paramref name="folder"/> or inside it,
        /// with its whole process tree, then clears the plugin's broker state for the folder.
        /// Stops nothing while a Codex job for the folder is running.
        /// Returns how many brokers were stopped. Never throws.
        /// </summary>
        public int StopBrokersIn(string folder)
        {
            try
            {
                string target = NormalizeFolder(folder);
                if (target == null)
                {
                    return 0;
                }

                int stopped = 0;
                foreach (int pid in FindStoppableBrokers(target))
                {
                    if (TryStop(pid, target))
                    {
                        stopped++;
                    }
                }

                if (stopped > 0 && _clearBrokerState != null)
                {
                    try
                    {
                        // The plugin's SessionEnd taskkills the pid in broker.json unchecked; with the
                        // broker dead that pid could by then belong to anything. Clear it now.
                        _clearBrokerState(target);
                    }
                    catch (Exception ex)
                    {
                        Log(DebugLogLevel.Warning, $"Clearing Codex broker state for {target} failed: {ex.Message}");
                    }
                }

                return stopped;
            }
            catch (Exception ex)
            {
                Log(DebugLogLevel.Error, $"StopBrokersIn({folder}) failed: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Pids of the brokers for the folder, from one process snapshot; empty while a Codex job
        /// for the folder is running, because the job would die with its broker.
        /// </summary>
        private List<int> FindStoppableBrokers(string target)
        {
            var brokers = new List<int>();
            int jobPid = 0;
            foreach (var candidate in _host.ListCandidates())
            {
                if (!IsNodeProcessName(candidate.ProcessName))
                {
                    continue;
                }

                if (IsBrokerForFolder(candidate.CommandLine, target))
                {
                    brokers.Add(candidate.Pid);
                }
                else if (IsJobForFolder(candidate.CommandLine, target))
                {
                    jobPid = candidate.Pid;
                }
            }

            if (brokers.Count > 0 && jobPid != 0)
            {
                Log(DebugLogLevel.Info, $"Codex job pid {jobPid} is running in {target}; its broker is left running");
                brokers.Clear();
            }

            return brokers;
        }

        private bool TryStop(int pid, string target)
        {
            try
            {
                using var handle = _host.Open(pid);
                if (handle == null)
                {
                    return false; // exited since the snapshot, or not ours to open
                }

                // Pid-reuse guard: re-read the identity through the handle we will kill with.
                // Holding the handle pins the pid, so the process checked is the process stopped.
                string name = handle.ProcessName;
                if (name == null)
                {
                    Log(DebugLogLevel.Warning, $"pid {pid}: image path unreadable; left running");
                    return false;
                }

                string commandLine = handle.ReadCommandLine();
                if (!IsNodeProcessName(name) || !IsBrokerForFolder(commandLine, target))
                {
                    Log(DebugLogLevel.Info, $"pid {pid} no longer a Codex broker for {target}; left running");
                    return false;
                }

                if (handle.KillTree())
                {
                    Log(DebugLogLevel.Info, $"Stopped Codex broker pid {pid} (and its children) holding {target}");
                    return true;
                }

                Log(DebugLogLevel.Warning, $"Codex broker pid {pid} holding {target} did not exit");
                return false;
            }
            catch (Exception ex)
            {
                Log(DebugLogLevel.Error, $"Could not stop Codex broker pid {pid} for {target}: {ex.Message}");
                return false;
            }
        }

        // ---- pure parsing (unit-tested without processes) -------------------------------------

        /// <summary>
        /// True when <paramref name="commandLine"/> is a Codex broker whose <c>--cwd</c> equals
        /// <paramref name="folder"/> or lies inside it. <paramref name="folder"/> may be
        /// un-normalised; an empty, relative or drive-root folder never matches.
        /// </summary>
        internal static bool IsBrokerForFolder(string commandLine, string folder) =>
            IsInsideFolder(TryGetBrokerCwd(commandLine), folder);

        /// <summary>
        /// True when <paramref name="commandLine"/> is a Codex plugin job process
        /// (<c>codex-companion.mjs</c>, any subcommand) whose <c>--cwd</c> equals
        /// <paramref name="folder"/> or lies inside it.
        /// </summary>
        internal static bool IsJobForFolder(string commandLine, string folder) =>
            IsInsideFolder(TryGetPluginScriptCwd(commandLine, JobScriptName, requiredSubcommand: null), folder);

        private static bool IsInsideFolder(string cwd, string folder)
        {
            string target = NormalizeFolder(folder);
            if (target == null || cwd == null)
            {
                return false;
            }

            string normalizedCwd = NormalizeFolder(cwd, allowRoot: true);
            if (normalizedCwd == null)
            {
                return false;
            }

            return string.Equals(normalizedCwd, target, StringComparison.OrdinalIgnoreCase)
                || normalizedCwd.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns the <c>--cwd</c> value of a Codex broker command line, or null when the command
        /// line is not a broker (executable not node, no Codex-plugin <c>app-server-broker.mjs</c>
        /// followed by <c>serve</c>) or names no cwd. Accepts <c>--cwd value</c> and
        /// <c>--cwd=value</c>; when repeated, the last one counts, as in the plugin's own parser.
        /// </summary>
        internal static string TryGetBrokerCwd(string commandLine) =>
            TryGetPluginScriptCwd(commandLine, BrokerScriptName, requiredSubcommand: "serve");

        private static string TryGetPluginScriptCwd(string commandLine, string scriptName, string requiredSubcommand)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
            {
                return null;
            }

            var args = SplitCommandLine(commandLine);
            if (args.Count < 3 || !IsNodeProcessName(FileNameOf(args[0])))
            {
                return null;
            }

            int scriptIndex = -1;
            for (int i = 1; i < args.Count - 1; i++)
            {
                if (IsCodexPluginScript(args[i], scriptName)
                    && (requiredSubcommand == null || string.Equals(args[i + 1], requiredSubcommand, StringComparison.Ordinal)))
                {
                    scriptIndex = i;
                    break;
                }
            }

            if (scriptIndex < 0)
            {
                return null;
            }

            string cwd = null;
            for (int i = scriptIndex + 2; i < args.Count; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--cwd", StringComparison.Ordinal))
                {
                    cwd = i + 1 < args.Count ? args[++i] : null;
                }
                else if (arg.StartsWith("--cwd=", StringComparison.Ordinal))
                {
                    cwd = arg.Substring("--cwd=".Length);
                }
            }

            return string.IsNullOrEmpty(cwd) ? null : cwd;
        }

        /// <summary>
        /// True for <c>…\&lt;openai-codex*&gt;\…\scripts\&lt;scriptName&gt;</c> in either
        /// separator. Real installs are <c>.claude\plugins\cache\openai-codex\codex\&lt;ver&gt;\scripts\</c>
        /// and <c>.claude\plugins\marketplaces\openai-codex\plugins\codex\scripts\</c>; any version or
        /// install root is accepted as long as an ancestor folder is named <c>openai-codex…</c>.
        /// </summary>
        private static bool IsCodexPluginScript(string path, string scriptName)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var segments = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            int n = segments.Length;
            if (n < 3
                || !string.Equals(segments[n - 1], scriptName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(segments[n - 2], PluginScriptDir, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            for (int i = 0; i < n - 2; i++)
            {
                if (segments[i].StartsWith(PluginFolderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Splits a Windows command line the way <c>CommandLineToArgvW</c> does (which is what
        /// libuv uses to build node's argv): whitespace separates arguments outside quotes;
        /// <c>2n</c> backslashes before a quote yield <c>n</c> backslashes and toggle quoting;
        /// <c>2n+1</c> yield <c>n</c> and a literal quote; other backslashes are literal; and
        /// inside quotes <c>""</c> yields a literal quote AND ends the quoted run (measured
        /// against shell32 on Windows 11).
        /// <para>Known differences, none of which affect a broker line: argv[0] is split with the
        /// same rules here, whereas <c>CommandLineToArgvW</c> takes it up to the next quote or
        /// space with no backslash processing (a program path has no quotes or trailing
        /// backslash-quote, so the results agree); and the newer MSVC CRT parser keeps quote mode
        /// after <c>""</c>, which only matters for a process that parses its own line that way.</para>
        /// </summary>
        internal static List<string> SplitCommandLine(string commandLine)
        {
            var args = new List<string>();
            if (string.IsNullOrEmpty(commandLine))
            {
                return args;
            }

            var current = new StringBuilder();
            bool inQuotes = false;
            bool hasArg = false;
            int i = 0;
            while (i < commandLine.Length)
            {
                char c = commandLine[i];
                if (c == '\\')
                {
                    int slashes = 0;
                    while (i < commandLine.Length && commandLine[i] == '\\')
                    {
                        slashes++;
                        i++;
                    }

                    if (i < commandLine.Length && commandLine[i] == '"')
                    {
                        current.Append('\\', slashes / 2);
                        if (slashes % 2 == 1)
                        {
                            current.Append('"');
                            i++;
                        }
                    }
                    else
                    {
                        current.Append('\\', slashes);
                    }

                    hasArg = true;
                    continue;
                }

                if (c == '"')
                {
                    if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                    {
                        current.Append('"');
                        inQuotes = false;
                        i += 2;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                        i++;
                    }

                    hasArg = true;
                    continue;
                }

                if (!inQuotes && (c == ' ' || c == '\t'))
                {
                    if (hasArg)
                    {
                        args.Add(current.ToString());
                        current.Clear();
                        hasArg = false;
                    }

                    i++;
                    continue;
                }

                current.Append(c);
                hasArg = true;
                i++;
            }

            if (hasArg)
            {
                args.Add(current.ToString());
            }

            return args;
        }

        /// <summary>
        /// Full path, backslash separators, no trailing separator. Null for an empty, relative or
        /// unparseable path, and for a drive root unless <paramref name="allowRoot"/> (a root target
        /// would match every broker on the drive).
        /// </summary>
        internal static string NormalizeFolder(string path, bool allowRoot = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                string unified = path.Trim().Replace('/', '\\');
                if (!Path.IsPathFullyQualified(unified))
                {
                    return null;
                }

                string full = Path.GetFullPath(unified);
                string root = Path.GetPathRoot(full);
                string trimmed = full.TrimEnd('\\');
                if (root != null && string.Equals(trimmed, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return allowRoot ? trimmed : null;
                }

                return trimmed;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is PathTooLongException || ex is NotSupportedException)
            {
                return null;
            }
        }

        internal static bool IsNodeProcessName(string name) =>
            string.Equals(name, "node", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "node.exe", StringComparison.OrdinalIgnoreCase);

        private static string FileNameOf(string path)
        {
            int cut = path.LastIndexOfAny(new[] { '\\', '/' });
            return cut >= 0 ? path.Substring(cut + 1) : path;
        }

        internal static void Log(DebugLogLevel level, string message)
        {
            var log = _log;
            if (log != null)
            {
                log.Log(LogSource, level, message);
            }
            else
            {
                Debug.WriteLine($"[{LogSource}] {level}: {message}");
            }
        }
    }

    /// <summary>One process from the snapshot: pid, process name and command line (null when unreadable).</summary>
    internal readonly record struct CodexBrokerCandidate(int Pid, string ProcessName, string CommandLine);

    /// <summary>Process-table seam for <see cref="CodexBrokerReaper"/>, so tests never touch real processes.</summary>
    internal interface ICodexBrokerProcessHost
    {
        /// <summary>Snapshot of processes that could be brokers (production: every node.exe).</summary>
        IReadOnlyList<CodexBrokerCandidate> ListCandidates();

        /// <summary>Opens the process for a re-check and kill, or null when it is gone or inaccessible.</summary>
        ICodexBrokerProcessHandle Open(int pid);
    }

    /// <summary>
    /// An open process. While it is held the pid cannot be reused, so the command line read through
    /// it identifies the process <see cref="KillTree"/> stops.
    /// </summary>
    internal interface ICodexBrokerProcessHandle : IDisposable
    {
        /// <summary>Image name without extension, or null when it cannot be read.</summary>
        string ProcessName { get; }

        string ReadCommandLine();

        /// <summary>
        /// Stops the process and its descendants and waits (bounded) for them to exit. Returns
        /// true when the process behind this handle has exited, however that came about.
        /// </summary>
        bool KillTree();
    }

    /// <summary>
    /// The real process table. Reads command lines with <c>NtQueryInformationProcess</c>
    /// (ProcessCommandLineInformation, Windows 8.1+), which needs only query-limited access to a
    /// same-user process and no WMI / System.Management dependency.
    /// </summary>
    internal sealed class WindowsCodexBrokerProcessHost : ICodexBrokerProcessHost
    {
        /// <summary>Total time a kill waits for the broker and its descendants to exit.</summary>
        private const int KillWaitMs = 3000;

        public IReadOnlyList<CodexBrokerCandidate> ListCandidates()
        {
            var list = new List<CodexBrokerCandidate>();
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName("node");
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
            {
                return list;
            }

            foreach (var p in processes)
            {
                using (p)
                {
                    using var handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, p.Id);
                    if (handle.IsInvalid)
                    {
                        continue;
                    }

                    list.Add(new CodexBrokerCandidate(p.Id, "node", NativeMethods.TryReadCommandLine(handle)));
                }
            }

            return list;
        }

        public ICodexBrokerProcessHandle Open(int pid)
        {
            var handle = NativeMethods.OpenProcess(
                NativeMethods.ProcessQueryLimitedInformation | NativeMethods.ProcessTerminate | NativeMethods.Synchronize,
                false,
                pid);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            return new Handle(pid, handle);
        }

        private sealed class Handle : ICodexBrokerProcessHandle
        {
            private readonly int _pid;
            private readonly SafeProcessHandle _handle;

            public Handle(int pid, SafeProcessHandle handle)
            {
                _pid = pid;
                _handle = handle;
            }

            public string ProcessName
            {
                get
                {
                    string image = NativeMethods.TryReadImagePath(_handle);
                    return image == null ? null : Path.GetFileNameWithoutExtension(image);
                }
            }

            public string ReadCommandLine() => NativeMethods.TryReadCommandLine(_handle);

            public bool KillTree()
            {
                var deadline = Stopwatch.StartNew();

                // Snapshot the descendants first: once the broker is dead their parent link is
                // gone, and their cwd can still pin the folder while they exit. Waiting on them is
                // all we do with these handles — a stale parent link that drags in an unrelated
                // process can only cost wait time, never a kill.
                var descendants = NativeMethods.OpenDescendants(_pid);
                try
                {
                    try
                    {
                        // Our open handle pins the pid, so this resolves to the process just re-checked.
                        using var process = Process.GetProcessById(_pid);
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is AggregateException || ex is Win32Exception || ex is InvalidOperationException || ex is NotSupportedException)
                    {
                        // Already exited (GetProcessById), or the tree walk failed part way: make
                        // sure at least the root goes, through the handle we hold.
                        CodexBrokerReaper.Log(DebugLogLevel.Warning, $"tree kill of pid {_pid} failed ({ex.Message}); stopping the root alone");
                        NativeMethods.TerminateProcess(_handle, 1);
                    }

                    bool exited = NativeMethods.WaitForSingleObject(_handle, Remaining(deadline)) == NativeMethods.WaitObject0;
                    foreach (var child in descendants)
                    {
                        NativeMethods.WaitForSingleObject(child, Remaining(deadline));
                    }

                    return exited;
                }
                finally
                {
                    foreach (var child in descendants)
                    {
                        child.Dispose();
                    }
                }
            }

            public void Dispose() => _handle.Dispose();

            private static int Remaining(Stopwatch sw) => (int)Math.Max(0, KillWaitMs - sw.ElapsedMilliseconds);
        }

        private static class NativeMethods
        {
            internal const int ProcessTerminate = 0x0001;
            internal const int ProcessQueryLimitedInformation = 0x1000;
            internal const int Synchronize = 0x00100000;
            internal const int WaitObject0 = 0;

            private const int ProcessCommandLineInformation = 60;
            private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
            private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
            private const int StatusBufferOverflow = unchecked((int)0x80000005);
            private const int MaxImagePathChars = 32768;
            private const int Th32csSnapProcess = 0x00000002;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct ProcessEntry32
            {
                public int Size;
                public int Usage;
                public int ProcessId;
                public IntPtr DefaultHeapId;
                public int ModuleId;
                public int Threads;
                public int ParentProcessId;
                public int PriClassBase;
                public int Flags;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public string ExeFile;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern SafeProcessHandle OpenProcess(int desiredAccess, bool inheritHandle, int processId);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool TerminateProcess(SafeProcessHandle process, int exitCode);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern int WaitForSingleObject(SafeProcessHandle handle, int milliseconds);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, char[] exeName, ref int size);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern SafeFileHandle CreateToolhelp32Snapshot(int flags, int processId);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry32 entry);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry32 entry);

            [DllImport("ntdll.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int NtQueryInformationProcess(
                SafeProcessHandle processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

            internal static string TryReadImagePath(SafeProcessHandle handle)
            {
                var buffer = new char[MaxImagePathChars];
                int size = buffer.Length;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
            }

            /// <summary>
            /// SYNCHRONIZE handles to every descendant of <paramref name="rootPid"/> (Toolhelp
            /// snapshot, parent links walked breadth-first). Best effort: an empty list on failure.
            /// </summary>
            internal static List<SafeProcessHandle> OpenDescendants(int rootPid)
            {
                var result = new List<SafeProcessHandle>();
                var childrenOf = new Dictionary<int, List<int>>();
                using (var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0))
                {
                    if (snapshot.IsInvalid)
                    {
                        return result;
                    }

                    var entry = new ProcessEntry32 { Size = Marshal.SizeOf<ProcessEntry32>() };
                    bool ok = Process32First(snapshot, ref entry);
                    while (ok)
                    {
                        if (entry.ProcessId != entry.ParentProcessId)
                        {
                            if (!childrenOf.TryGetValue(entry.ParentProcessId, out var list))
                            {
                                list = new List<int>();
                                childrenOf[entry.ParentProcessId] = list;
                            }

                            list.Add(entry.ProcessId);
                        }

                        ok = Process32Next(snapshot, ref entry);
                    }
                }

                var seen = new HashSet<int> { rootPid };
                var queue = new Queue<int>();
                queue.Enqueue(rootPid);
                while (queue.Count > 0)
                {
                    if (!childrenOf.TryGetValue(queue.Dequeue(), out var kids))
                    {
                        continue;
                    }

                    foreach (int kid in kids)
                    {
                        if (!seen.Add(kid))
                        {
                            continue;
                        }

                        queue.Enqueue(kid);
                        var h = OpenProcess(Synchronize, false, kid);
                        if (h.IsInvalid)
                        {
                            h.Dispose();
                        }
                        else
                        {
                            result.Add(h);
                        }
                    }
                }

                return result;
            }

            /// <summary>The process's command line, or null when it cannot be read.</summary>
            internal static string TryReadCommandLine(SafeProcessHandle handle)
            {
                int status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out int needed);
                if (status != StatusInfoLengthMismatch && status != StatusBufferTooSmall && status != StatusBufferOverflow)
                {
                    return null;
                }

                if (needed <= 0 || needed > 1 << 20)
                {
                    return null;
                }

                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, needed, out _);
                    if (status < 0)
                    {
                        return null;
                    }

                    // UNICODE_STRING { USHORT Length; USHORT MaximumLength; PWSTR Buffer; } — the
                    // string data follows it in the same buffer and Buffer points at it.
                    int lengthBytes = (ushort)Marshal.ReadInt16(buffer);
                    IntPtr text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    if (text == IntPtr.Zero || lengthBytes == 0)
                    {
                        return null;
                    }

                    return Marshal.PtrToStringUni(text, lengthBytes / 2);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
    }
}
