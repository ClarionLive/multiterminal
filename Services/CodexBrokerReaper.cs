using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Stops OpenAI Codex plugin broker processes whose working folder is inside a folder MT is
    /// about to delete (a task worktree being pruned, or an orphan worktree dir the janitor sweeps).
    ///
    /// <para>The Codex Claude Code plugin starts one long-lived broker per working folder:
    /// <c>node …\app-server-broker.mjs serve … --cwd &lt;folder&gt;</c>, with codex.js / codex.exe
    /// children. Its SessionEnd hook only tears down the broker for the session's own cwd, so a
    /// broker started with <c>--cwd</c> set to an MT worktree lives forever. Its process cwd is the
    /// worktree, which makes <c>git worktree remove</c> fail ("Permission denied") and leaves an
    /// empty folder that cannot be deleted ("being used by another process") — a stranded dir.</para>
    ///
    /// <para>Identity comes from the command line, never the pid alone: the executable must be
    /// node, the arguments must contain <c>app-server-broker.mjs</c> followed by <c>serve</c>, and
    /// the <c>--cwd</c> value must equal the folder or lie inside it. Right before stopping, the
    /// command line is re-read through a handle that is then held for the kill, so a pid that was
    /// reused by another process in between is never stopped. Nothing here throws: a failure is
    /// logged and the caller's removal proceeds as it would have without the reaper.</para>
    /// </summary>
    internal sealed class CodexBrokerReaper
    {
        private static DebugLogService _log;

        private readonly ICodexBrokerProcessHost _host;

        /// <summary>The production reaper, backed by the real process table.</summary>
        public static CodexBrokerReaper Default { get; } = new CodexBrokerReaper(new WindowsCodexBrokerProcessHost());

        public CodexBrokerReaper(ICodexBrokerProcessHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>
        /// Wires the shared <see cref="DebugLogService"/> sink (called once by MainForm). Before
        /// wiring, or in unit tests, output falls back to <see cref="Debug.WriteLine(string)"/>.
        /// </summary>
        public static void SetLogger(DebugLogService logger) => _log = logger;

        /// <summary>
        /// Stops every Codex broker whose <c>--cwd</c> is <paramref name="folder"/> or inside it,
        /// with its whole process tree. Returns how many brokers were stopped. Never throws.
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

                // Find: a snapshot of node processes whose command line names a broker for the folder.
                var matches = new List<int>();
                foreach (var candidate in _host.ListCandidates())
                {
                    if (IsNodeProcessName(candidate.ProcessName) && IsBrokerForFolder(candidate.CommandLine, target))
                    {
                        matches.Add(candidate.Pid);
                    }
                }

                int stopped = 0;
                foreach (int pid in matches)
                {
                    if (TryStop(pid, target))
                    {
                        stopped++;
                    }
                }

                return stopped;
            }
            catch (Exception ex)
            {
                Error($"StopBrokersIn({folder}) failed: {ex.Message}");
                return 0;
            }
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
                string commandLine = handle.ReadCommandLine();
                if (!IsNodeProcessName(handle.ProcessName) || !IsBrokerForFolder(commandLine, target))
                {
                    Info($"pid {pid} no longer a Codex broker for {target}; left running");
                    return false;
                }

                handle.KillTree();
                Info($"Stopped Codex broker pid {pid} (and its children) holding {target}");
                return true;
            }
            catch (Exception ex)
            {
                Error($"Could not stop Codex broker pid {pid} for {target}: {ex.Message}");
                return false;
            }
        }

        // ---- pure parsing (unit-tested without processes) -------------------------------------

        /// <summary>
        /// True when <paramref name="commandLine"/> is a Codex broker (<c>node … app-server-broker.mjs
        /// serve</c>) whose <c>--cwd</c> equals <paramref name="folder"/> or lies inside it.
        /// <paramref name="folder"/> may be un-normalised; an empty, relative or drive-root folder never
        /// matches.
        /// </summary>
        internal static bool IsBrokerForFolder(string commandLine, string folder)
        {
            string target = NormalizeFolder(folder);
            if (target == null)
            {
                return false;
            }

            string cwd = TryGetBrokerCwd(commandLine);
            if (cwd == null)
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
        /// line is not a broker (executable not node, no <c>app-server-broker.mjs serve</c>) or names
        /// no cwd. Accepts <c>--cwd value</c> and <c>--cwd=value</c>.
        /// </summary>
        internal static string TryGetBrokerCwd(string commandLine)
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

            int brokerIndex = -1;
            for (int i = 1; i < args.Count - 1; i++)
            {
                if (string.Equals(FileNameOf(args[i]), "app-server-broker.mjs", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(args[i + 1], "serve", StringComparison.Ordinal))
                {
                    brokerIndex = i;
                    break;
                }
            }

            if (brokerIndex < 0)
            {
                return null;
            }

            for (int i = brokerIndex + 2; i < args.Count; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--cwd", StringComparison.Ordinal))
                {
                    return i + 1 < args.Count && args[i + 1].Length > 0 ? args[i + 1] : null;
                }

                if (arg.StartsWith("--cwd=", StringComparison.Ordinal))
                {
                    string value = arg.Substring("--cwd=".Length);
                    return value.Length > 0 ? value : null;
                }
            }

            return null;
        }

        /// <summary>
        /// Splits a Windows command line by the <c>CommandLineToArgvW</c> rules: whitespace separates
        /// arguments outside quotes; <c>2n</c> backslashes before a quote yield <c>n</c> backslashes
        /// and toggle quoting; <c>2n+1</c> yield <c>n</c> and a literal quote; other backslashes are
        /// literal.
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
                    inQuotes = !inQuotes;
                    hasArg = true;
                    i++;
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

        private static void Info(string message)
        {
            if (_log != null)
            {
                _log.Info("CodexBrokerReaper", message);
            }
            else
            {
                Debug.WriteLine($"[CodexBrokerReaper] {message}");
            }
        }

        private static void Error(string message)
        {
            if (_log != null)
            {
                _log.Error("CodexBrokerReaper", message);
            }
            else
            {
                Debug.WriteLine($"[CodexBrokerReaper] {message}");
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
        string ProcessName { get; }

        string ReadCommandLine();

        /// <summary>Stops the process and its descendants and waits briefly for it to exit.</summary>
        void KillTree();
    }

    /// <summary>
    /// The real process table. Reads command lines with <c>NtQueryInformationProcess</c>
    /// (ProcessCommandLineInformation, Windows 8.1+), which needs only query-limited access to a
    /// same-user process and no WMI / System.Management dependency.
    /// </summary>
    internal sealed class WindowsCodexBrokerProcessHost : ICodexBrokerProcessHost
    {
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

            public void KillTree()
            {
                // Our open handle pins the pid, so GetProcessById resolves to the process just
                // re-checked even if it exited a moment ago (an exited process just no-ops the kill).
                using var process = Process.GetProcessById(_pid);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(KillWaitMs);
            }

            public void Dispose() => _handle.Dispose();
        }

        private static class NativeMethods
        {
            internal const int ProcessTerminate = 0x0001;
            internal const int ProcessQueryLimitedInformation = 0x1000;
            internal const int Synchronize = 0x00100000;

            private const int ProcessCommandLineInformation = 60;
            private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
            private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
            private const int StatusBufferOverflow = unchecked((int)0x80000005);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern SafeProcessHandle OpenProcess(int desiredAccess, bool inheritHandle, int processId);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, char[] exeName, ref int size);

            [DllImport("ntdll.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int NtQueryInformationProcess(
                SafeProcessHandle processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

            internal static string TryReadImagePath(SafeProcessHandle handle)
            {
                var buffer = new char[1024];
                int size = buffer.Length;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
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
