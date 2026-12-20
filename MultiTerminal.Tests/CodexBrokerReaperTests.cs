using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// <see cref="CodexBrokerReaper"/>: the OpenAI Codex plugin's long-lived broker
    /// (<c>node …\app-server-broker.mjs serve … --cwd &lt;folder&gt;</c>) pins an MT worktree as its
    /// process cwd, which made <c>git worktree remove</c> fail and stranded the empty dir.
    ///
    /// <para>Three layers: the pure command-line parsing; the reaper over a FAKE process table
    /// (identity, pid-reuse guard); and the prune / janitor wiring, where a real holder process —
    /// a <c>ping</c> this test starts with its cwd in the folder — stands in for the broker and the
    /// fake table's kill stops only that child. No test ever lists or stops a real broker.</para>
    /// </summary>
    public sealed class CodexBrokerReaperTests : IDisposable
    {
        private const string Node = "\"C:\\Program Files\\nodejs\\node.exe\"";
        private const string Script = "C:\\Users\\x\\.claude\\plugins\\cache\\openai-codex\\codex\\1.0.6\\scripts\\app-server-broker.mjs";
        private const string Folder = "F:\\github\\clarionclone\\.claude\\worktrees\\52d15963";

        private readonly List<Process> _holders = new List<Process>();
        private readonly List<string> _cleanupDirs = new List<string>();
        private string _testDbPath;
        private TaskDatabase _db;

        public void Dispose()
        {
            foreach (var p in _holders)
            {
                try { if (!p.HasExited) p.Kill(); p.WaitForExit(5000); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                p.Dispose();
            }

            if (_db != null)
            {
                _db.Dispose();
                SQLiteConnection.ClearAllPools();
                try { File.Delete(_testDbPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            }

            foreach (var d in _cleanupDirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            GC.SuppressFinalize(this);
        }

        // ---- parsing ---------------------------------------------------------------------------

        public static TheoryData<string> MatchingCommandLines => new TheoryData<string>
        {
            // The real shape: forward slashes in --cwd, unquoted.
            $"{Node} {Script} serve --endpoint pipe://x --cwd F:/github/clarionclone/.claude/worktrees/52d15963 --log x",
            // Quoted, backslashes.
            $"{Node} \"{Script}\" serve --cwd \"{Folder}\"",
            // Trailing separator, either kind.
            $"{Node} {Script} serve --cwd F:/github/clarionclone/.claude/worktrees/52d15963/",
            $"{Node} {Script} serve --cwd \"{Folder}\\\\\"",
            // Case differs.
            $"{Node} {Script} serve --cwd f:\\GITHUB\\ClarionClone\\.claude\\WORKTREES\\52D15963",
            // --cwd=value form.
            $"{Node} {Script} serve --cwd={Folder}",
            $"{Node} {Script} serve \"--cwd={Folder}\"",
            // A folder inside the worktree.
            $"{Node} {Script} serve --cwd {Folder}\\sub\\dir",
            // Unquoted node path, forward-slash script path.
            $"node {Script.Replace('\\', '/')} serve --cwd {Folder}",
        };

        [Theory]
        [MemberData(nameof(MatchingCommandLines))]
        public void IsBrokerForFolder_Matches(string commandLine)
        {
            Assert.True(CodexBrokerReaper.IsBrokerForFolder(commandLine, Folder));
            // The target folder is normalised too: separators, trailing slash, case.
            Assert.True(CodexBrokerReaper.IsBrokerForFolder(commandLine, Folder.Replace('\\', '/') + "/"));
            Assert.True(CodexBrokerReaper.IsBrokerForFolder(commandLine, Folder.ToUpperInvariant()));
        }

        public static TheoryData<string> NonMatchingCommandLines => new TheoryData<string>
        {
            // Sibling folder sharing a prefix with the target: 52d1 vs 52d15963, and the other way.
            $"{Node} {Script} serve --cwd F:\\github\\clarionclone\\.claude\\worktrees\\52d15963x",
            $"{Node} {Script} serve --cwd F:\\github\\clarionclone\\.claude\\worktrees\\52d1",
            // The parent of the target: the broker is not inside the folder being removed.
            $"{Node} {Script} serve --cwd F:\\github\\clarionclone",
            // Other node processes.
            $"{Node} C:\\x\\mcp\\index.js --cwd {Folder}",
            $"{Node} {Script} status --cwd {Folder}",
            $"{Node} {Script}",
            $"{Node} C:\\x\\codex.js app-server --cwd {Folder}",
            // Not node at all, even with the broker words in the arguments.
            $"\"H:\\Deploy\\MultiTerminal.exe\" {Script} serve --cwd {Folder}",
            $"\"C:\\Windows\\System32\\cmd.exe\" /c node {Script} serve --cwd {Folder}",
            // Broker with no or empty cwd, or a relative one.
            $"{Node} {Script} serve --endpoint x",
            $"{Node} {Script} serve --cwd",
            $"{Node} {Script} serve --cwd=",
            $"{Node} {Script} serve --cwd .claude\\worktrees\\52d15963",
            string.Empty,
            null,
        };

        [Theory]
        [MemberData(nameof(NonMatchingCommandLines))]
        public void IsBrokerForFolder_DoesNotMatch(string commandLine)
        {
            Assert.False(CodexBrokerReaper.IsBrokerForFolder(commandLine, Folder));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("F:\\")]
        [InlineData("F:/")]
        [InlineData("relative\\folder")]
        public void IsBrokerForFolder_RefusesUnsafeTargets(string target)
        {
            // A drive-root or relative target would sweep up every broker; never match.
            Assert.False(CodexBrokerReaper.IsBrokerForFolder($"{Node} {Script} serve --cwd {Folder}", target));
        }

        [Fact]
        public void SplitCommandLine_FollowsArgvRules()
        {
            var args = CodexBrokerReaper.SplitCommandLine("a \"b c\" d\\\\\" e\" \"f\\\"g\" h\\i");
            Assert.Equal(new[] { "a", "b c", "d\\ e", "f\"g", "h\\i" }, args);
        }

        // ---- reaper over a fake process table --------------------------------------------------

        [Fact]
        public void StopBrokersIn_StopsOnlyBrokersForTheFolder()
        {
            var host = new FakeHost();
            host.Add(10, "node", $"{Node} {Script} serve --cwd {Folder}");
            host.Add(11, "node", $"{Node} {Script} serve --cwd {Folder}52");                 // sibling
            host.Add(12, "node", $"{Node} C:\\x\\mcp\\index.js --cwd {Folder}");             // not a broker
            host.Add(13, "MultiTerminal", $"{Node} {Script} serve --cwd {Folder}");          // not node by name
            host.Add(14, "node", null);                                                      // unreadable

            int stopped = new CodexBrokerReaper(host).StopBrokersIn(Folder);

            Assert.Equal(1, stopped);
            Assert.Equal(new[] { 10 }, host.Killed);
        }

        [Fact]
        public void StopBrokersIn_PidReusedBetweenFindAndKill_IsNotKilled()
        {
            var host = new FakeHost();
            host.Add(20, "node", $"{Node} {Script} serve --cwd {Folder}");
            // By the time the reaper opens pid 20 it is a different process.
            host.ReopenCommandLine[20] = $"{Node} C:\\some\\other\\server.js";

            int stopped = new CodexBrokerReaper(host).StopBrokersIn(Folder);

            Assert.Equal(0, stopped);
            Assert.Empty(host.Killed);
        }

        [Fact]
        public void StopBrokersIn_ReopenedAsNonNode_IsNotKilled()
        {
            var host = new FakeHost();
            host.Add(21, "node", $"{Node} {Script} serve --cwd {Folder}");
            host.ReopenName[21] = "MultiTerminal";

            Assert.Equal(0, new CodexBrokerReaper(host).StopBrokersIn(Folder));
            Assert.Empty(host.Killed);
        }

        [Fact]
        public void StopBrokersIn_NeverThrows()
        {
            var host = new FakeHost { ThrowOnList = true };
            Assert.Equal(0, new CodexBrokerReaper(host).StopBrokersIn(Folder));

            var host2 = new FakeHost { ThrowOnKill = true };
            host2.Add(30, "node", $"{Node} {Script} serve --cwd {Folder}");
            Assert.Equal(0, new CodexBrokerReaper(host2).StopBrokersIn(Folder));
        }

        // ---- the real process-table host, against a child this test owns -----------------------

        [Fact]
        public void WindowsHost_ReadsCommandLine_AndKillsTree_OfOwnChild()
        {
            string dir = NewTempDir("mt_reaper_native");
            var holder = StartHolder(dir);

            var host = new WindowsCodexBrokerProcessHost();
            using (var handle = host.Open(holder.Id))
            {
                Assert.NotNull(handle);
                Assert.Equal("PING", handle.ProcessName, ignoreCase: true);
                string cl = handle.ReadCommandLine();
                Assert.Contains("127.0.0.1", cl, StringComparison.Ordinal);
                Assert.Contains("-n 120", cl, StringComparison.Ordinal);

                handle.KillTree();
            }

            Assert.True(holder.WaitForExit(5000), "the opened child should have been stopped");
        }

        [Fact]
        public void WindowsHost_Open_GonePid_ReturnsNull()
        {
            string dir = NewTempDir("mt_reaper_gone");
            var holder = StartHolder(dir);
            int pid = holder.Id;
            holder.Kill();
            holder.WaitForExit(5000);
            holder.Dispose();
            _holders.Remove(holder);

            using var handle = new WindowsCodexBrokerProcessHost().Open(pid);
            // Either gone (null) or, if the pid was already reused, a process that is not ours —
            // which the reaper's identity re-check, not this host, is responsible for rejecting.
            if (handle != null)
            {
                Assert.DoesNotContain("app-server-broker.mjs", handle.ReadCommandLine() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ---- prune path ------------------------------------------------------------------------

        [Fact]
        public async Task Prune_StopsBrokerHoldingWorktree_BeforeGitRemove_SoTheDirIsRemoved()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cdx12345", "Alice", isAssignee: true, repo);

            var holder = StartHolder(wt.WorktreePath);
            var host = new FakeHost();
            host.Add(holder.Id, "node", $"{Node} {Script} serve --cwd {wt.WorktreePath.Replace('\\', '/')}");
            bool registeredAtKill = false;
            host.OnKill = _ =>
            {
                // Ordering proof: the worktree is still intact (git's .git link file present) when
                // the broker is stopped, i.e. the reap ran before `git worktree remove`.
                registeredAtKill = File.Exists(Path.Combine(wt.WorktreePath, ".git"));
                holder.Kill();
                holder.WaitForExit(5000);
            };
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            bool pruned = await mgr.PruneForTaskAsync("cdx12345", "Alice", repo);

            Assert.True(pruned);
            Assert.True(registeredAtKill, "the broker must be stopped before git removes the worktree");
            Assert.Equal(new[] { holder.Id }, host.Killed);
            Assert.False(Directory.Exists(wt.WorktreePath), "with the holder gone the worktree dir is removed, not stranded");
        }

        [Fact]
        public async Task Prune_NoMatchingBroker_KillsNothing()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cdx12346", "Alice", isAssignee: true, repo);

            var host = new FakeHost();
            host.Add(4242, "node", $"{Node} {Script} serve --cwd {wt.WorktreePath}-other");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            Assert.True(await mgr.PruneForTaskAsync("cdx12346", "Alice", repo));
            Assert.Empty(host.Killed);
            Assert.False(Directory.Exists(wt.WorktreePath));
        }

        // ---- janitor Pass 3 --------------------------------------------------------------------

        [Fact]
        public async Task Janitor_OrphanHeldByBroker_StopsBrokerAndRetriesRemoval()
        {
            string repo = NewRepo();
            string orphan = SeedOrphanDir(repo, "abcd1234");
            var holder = StartHolder(orphan);

            var host = new FakeHost();
            host.Add(holder.Id, "node", $"{Node} {Script} serve --cwd \"{orphan}\"");
            host.OnKill = _ =>
            {
                holder.Kill();
                holder.WaitForExit(5000);
            };
            var janitor = new WorktreeJanitorService(_db) { BrokerReaper = new CodexBrokerReaper(host) };

            var result = await janitor.SweepAsync(_ => repo, (_, _, _) => true);

            Assert.Equal(new[] { holder.Id }, host.Killed);
            Assert.Equal(1, result.OrphansRemoved);
            Assert.Equal(0, result.StrandedDirsRemaining);
            Assert.False(Directory.Exists(orphan));
        }

        [Fact]
        public async Task Janitor_OrphanHeldByNonBroker_StaysStranded()
        {
            string repo = NewRepo();
            string orphan = SeedOrphanDir(repo, "abcd5678");
            StartHolder(orphan);

            var host = new FakeHost(); // no broker for this dir: the holder is something else
            var janitor = new WorktreeJanitorService(_db) { BrokerReaper = new CodexBrokerReaper(host) };

            var result = await janitor.SweepAsync(_ => repo, (_, _, _) => true);

            Assert.Empty(host.Killed);
            Assert.Equal(0, result.OrphansRemoved);
            Assert.Equal(1, result.StrandedDirsRemaining);
            Assert.True(Directory.Exists(orphan));
        }

        [Fact]
        public async Task Janitor_RegisteredWorktree_IsNeverReaped()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db) { BrokerReaper = null };
            var wt = await mgr.CreateForTaskAsync("abcd9999", "Alice", isAssignee: true, repo);

            var host = new FakeHost();
            host.Add(77, "node", $"{Node} {Script} serve --cwd {wt.WorktreePath}");
            var janitor = new WorktreeJanitorService(_db) { BrokerReaper = new CodexBrokerReaper(host) };

            await janitor.SweepAsync(_ => repo, (_, _, _) => true);

            Assert.Empty(host.Killed);
            Assert.Equal(0, host.ListCalls);
            Assert.True(Directory.Exists(wt.WorktreePath));
        }

        // ---- helpers ---------------------------------------------------------------------------

        private sealed class FakeHost : ICodexBrokerProcessHost
        {
            private readonly List<CodexBrokerCandidate> _candidates = new List<CodexBrokerCandidate>();

            public Dictionary<int, string> ReopenCommandLine { get; } = new Dictionary<int, string>();

            public Dictionary<int, string> ReopenName { get; } = new Dictionary<int, string>();

            public List<int> Killed { get; } = new List<int>();

            public Action<int> OnKill { get; set; }

            public bool ThrowOnList { get; set; }

            public bool ThrowOnKill { get; set; }

            public int ListCalls { get; private set; }

            public void Add(int pid, string name, string commandLine) =>
                _candidates.Add(new CodexBrokerCandidate(pid, name, commandLine));

            public IReadOnlyList<CodexBrokerCandidate> ListCandidates()
            {
                ListCalls++;
                if (ThrowOnList) throw new InvalidOperationException("boom");
                return _candidates;
            }

            public ICodexBrokerProcessHandle Open(int pid)
            {
                var c = _candidates.Find(x => x.Pid == pid);
                if (c.Pid != pid) return null;
                string name = ReopenName.TryGetValue(pid, out var n) ? n : c.ProcessName;
                string cl = ReopenCommandLine.TryGetValue(pid, out var l) ? l : c.CommandLine;
                return new FakeHandle(this, pid, name, cl);
            }

            private sealed class FakeHandle : ICodexBrokerProcessHandle
            {
                private readonly FakeHost _owner;
                private readonly int _pid;
                private readonly string _commandLine;

                public FakeHandle(FakeHost owner, int pid, string name, string commandLine)
                {
                    _owner = owner;
                    _pid = pid;
                    ProcessName = name;
                    _commandLine = commandLine;
                }

                public string ProcessName { get; }

                public string ReadCommandLine() => _commandLine;

                public void KillTree()
                {
                    if (_owner.ThrowOnKill) throw new InvalidOperationException("access denied");
                    _owner.Killed.Add(_pid);
                    _owner.OnKill?.Invoke(_pid);
                }

                public void Dispose()
                {
                }
            }
        }

        /// <summary>Starts a harmless child whose cwd is <paramref name="dir"/> — it holds the folder the way a broker does.</summary>
        private Process StartHolder(string dir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ping.exe",
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("120");
            psi.ArgumentList.Add("127.0.0.1");
            var p = Process.Start(psi);
            _holders.Add(p);
            return p;
        }

        private string NewTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            _cleanupDirs.Add(dir);
            return dir;
        }

        private string NewRepo()
        {
            _testDbPath = Path.Combine(Path.GetTempPath(), $"mt_reaper_test_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _testDbPath);
            _db = new TaskDatabase();

            string repo = NewTempDir("mt_reaper_repo");
            RunGit(repo, "init", "-b", "master");
            RunGit(repo, "config", "user.email", "test@mt.local");
            RunGit(repo, "config", "user.name", "MT Test");
            RunGit(repo, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(repo, "README.md"), "seed");
            RunGit(repo, "add", "README.md");
            RunGit(repo, "commit", "-m", "initial commit");
            return repo;
        }

        /// <summary>
        /// An empty, MT-shaped dir under .claude/worktrees that git does not list, plus a pruned DB
        /// row in the same parent so the janitor's Pass 3 scans that parent.
        /// </summary>
        private string SeedOrphanDir(string repo, string id)
        {
            string parent = Path.Combine(repo, ".claude", "worktrees");
            _db.SaveWorktreeRecord("ffff0000", agentName: "Alice", worktreePath: Path.Combine(parent, "ffff0000"), branchName: "task/ffff0000", isCanonical: true);
            _db.MarkWorktreePruned("ffff0000", "Alice");

            string orphan = Path.Combine(parent, id);
            Directory.CreateDirectory(orphan);
            return orphan;
        }

        private static void RunGit(string workingDir, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed in {workingDir}");
        }
    }
}
