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
        private const string JobScript = "C:\\Users\\x\\.claude\\plugins\\cache\\openai-codex\\codex\\1.0.6\\scripts\\codex-companion.mjs";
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
            // Repeated --cwd: the last one counts, as in the plugin's parser.
            $"{Node} {Script} serve --cwd C:\\elsewhere --cwd {Folder}",
            // A folder inside the worktree.
            $"{Node} {Script} serve --cwd {Folder}\\sub\\dir",
            // Unquoted node path, forward-slash script path.
            $"node {Script.Replace('\\', '/')} serve --cwd {Folder}",
            // The marketplace install of the plugin, and another version folder.
            $"{Node} C:\\Users\\x\\.claude\\plugins\\marketplaces\\openai-codex\\plugins\\codex\\scripts\\app-server-broker.mjs serve --cwd {Folder}",
            $"{Node} C:\\Users\\x\\.claude\\plugins\\cache\\OpenAI-Codex\\codex\\2.3.0-beta\\scripts\\APP-SERVER-BROKER.MJS serve --cwd {Folder}",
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
            // A script of the right name outside a Codex plugin folder, or not in scripts\.
            $"{Node} C:\\evil\\scripts\\app-server-broker.mjs serve --cwd {Folder}",
            $"{Node} C:\\Users\\x\\.claude\\plugins\\cache\\openai-codex\\codex\\1.0.6\\app-server-broker.mjs serve --cwd {Folder}",
            $"{Node} app-server-broker.mjs serve --cwd {Folder}",
            // Repeated --cwd where the last one is elsewhere.
            $"{Node} {Script} serve --cwd {Folder} --cwd C:\\elsewhere",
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

        /// <summary>
        /// <c>""</c> handling, with the expected values MEASURED from shell32's
        /// <c>CommandLineToArgvW</c> on Windows 11 (what libuv uses for node's argv): inside quotes
        /// <c>""</c> is a literal quote that also ends the quoted run.
        /// </summary>
        [Theory]
        [InlineData("x \"a\"\"b\" c", new[] { "x", "a\"b c" })]
        [InlineData("x \"a\"\"\" c", new[] { "x", "a\" c" })]
        [InlineData("x \"\"\"a\" c", new[] { "x", "\"a c" })]
        [InlineData("x \"\" c", new[] { "x", "", "c" })]
        [InlineData("x a\"\"b c", new[] { "x", "ab", "c" })]
        [InlineData("x \"a b\"c d", new[] { "x", "a bc", "d" })]
        [InlineData("x \"ab\\\\\" c", new[] { "x", "ab\\", "c" })]
        [InlineData("x \"a b", new[] { "x", "a b" })]
        [InlineData("\"C:\\p q\\node.exe\" \"a\"\"b c\" d", new[] { "C:\\p q\\node.exe", "a\"b", "c d" })]
        public void SplitCommandLine_DoubledQuotes_MatchCommandLineToArgvW(string commandLine, string[] expected)
        {
            Assert.Equal(expected, CodexBrokerReaper.SplitCommandLine(commandLine));
        }

        [Theory]
        [InlineData("C:\\r\\.claude\\worktrees\\abcd1234", "C:\\r", true)]
        [InlineData("C:\\r\\.claude\\worktrees\\abcd1234--bob", "C:\\r", true)]
        [InlineData("C:\\r\\.claude\\worktrees\\notanid1", "C:\\r", false)]
        [InlineData("C:\\abcd1234", "C:\\abcd1234", false)]               // the repo root itself
        [InlineData("C:\\abcd1234", "C:\\abcd1234\\inner\\repo", false)]  // an ancestor of the repo
        [InlineData("relative\\abcd1234", "C:\\r", false)]
        public void IsReapableWorktreePath_ShapeGate(string worktreePath, string repoRoot, bool expected)
        {
            Assert.Equal(expected, WorktreeManager.IsReapableWorktreePath(worktreePath, repoRoot));
        }

        [Fact]
        public void IsExistingEmptyDirectory_OnlyTrueForAnEmptyExistingFolder()
        {
            string dir = Path.Combine(Path.GetTempPath(), "mt-empty-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Assert.False(WorktreeManager.IsExistingEmptyDirectory(dir));
                Directory.CreateDirectory(dir);
                Assert.True(WorktreeManager.IsExistingEmptyDirectory(dir));
                File.WriteAllText(Path.Combine(dir, "left.txt"), "x");
                Assert.False(WorktreeManager.IsExistingEmptyDirectory(dir));
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void IsLockedInPorcelain_ReadsOnlyTheTargetsBlock()
        {
            string porcelain =
                "worktree C:/r\nHEAD 1\nbranch refs/heads/master\n\n" +
                "worktree C:/r/.claude/worktrees/abcd1234\nHEAD 2\nbranch refs/heads/task/abcd1234\n\n" +
                "worktree C:/r/.claude/worktrees/abcd5678\nHEAD 3\nbranch refs/heads/task/abcd5678\nlocked busy\n";
            Assert.False(WorktreeManager.IsLockedInPorcelain(porcelain, "C:\\r\\.claude\\worktrees\\abcd1234"));
            Assert.True(WorktreeManager.IsLockedInPorcelain(porcelain, "C:\\r\\.claude\\worktrees\\abcd5678"));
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

        [Theory]
        [InlineData("task-worker --cwd \"" + Folder + "\" --job-id j1", true)]
        [InlineData("adversarial-review --cwd " + Folder + "\\sub --wait", true)]
        [InlineData("task-worker --cwd " + Folder + "52 --job-id j1", false)]  // a job in a sibling folder
        [InlineData("task-worker --job-id j1", false)]                         // names no folder
        public void StopBrokersIn_LeavesBrokerRunning_WhileAJobRunsInTheFolder(string jobArgs, bool jobIsInFolder)
        {
            var host = new FakeHost();
            host.Add(15, "node", $"{Node} {Script} serve --cwd {Folder}");
            host.Add(16, "node", $"{Node} {JobScript} {jobArgs}");
            var reaper = new CodexBrokerReaper(host);

            Assert.Equal(!jobIsInFolder, reaper.HasStoppableBrokerIn(Folder));
            Assert.Empty(host.Killed);
            Assert.Equal(jobIsInFolder ? 0 : 1, reaper.StopBrokersIn(Folder));
            Assert.Equal(jobIsInFolder ? Array.Empty<int>() : new[] { 15 }, host.Killed);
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
            Assert.False(new CodexBrokerReaper(host).HasStoppableBrokerIn(Folder));
            Assert.Equal(0, new CodexBrokerReaper(host).StopBrokersIn(Folder));

            var host2 = new FakeHost { ThrowOnKill = true };
            host2.Add(30, "node", $"{Node} {Script} serve --cwd {Folder}");
            Assert.Equal(0, new CodexBrokerReaper(host2).StopBrokersIn(Folder));
        }

        [Fact]
        public void StopBrokersIn_UnreadableImageName_IsNotKilled()
        {
            var host = new FakeHost();
            host.Add(22, "node", $"{Node} {Script} serve --cwd {Folder}");
            host.ReopenName[22] = null;

            Assert.Equal(0, new CodexBrokerReaper(host).StopBrokersIn(Folder));
            Assert.Empty(host.Killed);
        }

        [Fact]
        public void StopBrokersIn_ClearsPluginState_OnlyAfterAStop()
        {
            var cleared = new List<string>();
            var host = new FakeHost();
            host.Add(40, "node", $"{Node} {Script} serve --cwd {Folder}");
            var reaper = new CodexBrokerReaper(host, cleared.Add);

            Assert.Equal(1, reaper.StopBrokersIn(Folder));
            Assert.Equal(new[] { Folder }, cleared);

            // Nothing left to stop: the state is not touched again.
            Assert.Equal(0, reaper.StopBrokersIn(Folder));
            Assert.Single(cleared);

            // A throwing state clear never escapes.
            var host2 = new FakeHost();
            host2.Add(41, "node", $"{Node} {Script} serve --cwd {Folder}");
            Assert.Equal(1, new CodexBrokerReaper(host2, _ => throw new IOException("locked")).StopBrokersIn(Folder));
        }

        [Fact]
        public void ClearBrokerStateFor_DeletesTheWorktreesBrokerJson_AndSessionDir()
        {
            string pluginData = NewTempDir("mt_reaper_plugindata");
            string repo = NewTempDir("mt_reaper_staterepo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            // A janitor orphan: no .git link of its own, so a naive git-root walk would land on `repo`.
            string worktree = Path.Combine(repo, ".claude", "worktrees", "abcd1234");
            Directory.CreateDirectory(worktree);

            string sessionDir = Path.Combine(Path.GetTempPath(), $"cxc-mtreaper{Guid.NewGuid():N}");
            Directory.CreateDirectory(sessionDir);
            _cleanupDirs.Add(sessionDir);

            string stateDir = Path.Combine(pluginData, "state", CodexBrokerHealthService.ComputeSlugAndHash(worktree));
            string repoStateDir = Path.Combine(pluginData, "state", CodexBrokerHealthService.ComputeSlugAndHash(repo));
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(repoStateDir);
            string brokerJson = Path.Combine(stateDir, "broker.json");
            string repoBrokerJson = Path.Combine(repoStateDir, "broker.json");
            string deadPipe = $"pipe:\\\\.\\pipe\\mt-reaper-test-dead-{Guid.NewGuid():N}";
            File.WriteAllText(brokerJson, System.Text.Json.JsonSerializer.Serialize(new { endpoint = deadPipe, pid = 2147483000, sessionDir }));
            File.WriteAllText(repoBrokerJson, System.Text.Json.JsonSerializer.Serialize(new { endpoint = deadPipe, pid = 2147483000 }));

            string previous = Environment.GetEnvironmentVariable("CLAUDE_PLUGIN_DATA");
            Environment.SetEnvironmentVariable("CLAUDE_PLUGIN_DATA", pluginData);
            try
            {
                var result = CodexBrokerHealthService.ClearBrokerStateFor(worktree);

                Assert.False(File.Exists(brokerJson), "the stopped broker's broker.json is cleared");
                Assert.False(Directory.Exists(sessionDir), "its cxc-* session dir is cleared");
                Assert.True(File.Exists(repoBrokerJson), "the main checkout's state is not touched");
                Assert.Contains(brokerJson, result.CleanedFiles);
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_PLUGIN_DATA", previous);
            }
        }

        // ---- the real process-table host, against a child this test owns -----------------------

        [Fact]
        public void WindowsHost_KillTree_AlreadyExited_CountsAsStopped()
        {
            string dir = NewTempDir("mt_reaper_exited");
            var holder = StartHolder(dir);

            using var handle = new WindowsCodexBrokerProcessHost().Open(holder.Id);
            Assert.NotNull(handle);
            holder.Kill();
            holder.WaitForExit(5000);

            // GetProcessById no longer finds it; the held handle shows it has exited.
            Assert.True(handle.KillTree());
        }

        [Fact]
        public void WindowsHost_KillTree_WaitsForDescendants_SoTheFolderIsFree()
        {
            string dir = NewTempDir("mt_reaper_tree");
            // cmd.exe (root) runs ping (child); both are cwd'd in the folder.
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("ping -n 120 127.0.0.1");
            var root = Process.Start(psi);
            _holders.Add(root);
            System.Threading.Thread.Sleep(500); // let cmd start its child

            using (var handle = new WindowsCodexBrokerProcessHost().Open(root.Id))
            {
                Assert.True(handle.KillTree());
            }

            // No retry: once KillTree returns, nothing in the tree still pins the folder.
            Directory.Delete(dir, recursive: false);
            Assert.False(Directory.Exists(dir));
        }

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
            var wt = await mgr.CreateForTaskAsync("cd012345", "Alice", isAssignee: true, repo);

            var holder = StartHolder(wt.WorktreePath);
            var host = new FakeHost();
            host.Add(holder.Id, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath.Replace('\\', '/')}\"");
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

            bool pruned = await mgr.PruneForTaskAsync("cd012345", "Alice", repo);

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
            var wt = await mgr.CreateForTaskAsync("cd012346", "Alice", isAssignee: true, repo);

            var host = new FakeHost();
            host.Add(4242, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}-other\"");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            Assert.True(await mgr.PruneForTaskAsync("cd012346", "Alice", repo));
            Assert.Empty(host.Killed);
            Assert.False(Directory.Exists(wt.WorktreePath));
        }

        [Fact]
        public async Task Prune_DirtyWorktree_LeavesBrokerRunning()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cd012347", "Alice", isAssignee: true, repo);
            File.WriteAllText(Path.Combine(wt.WorktreePath, "untracked.txt"), "work in progress");

            var host = new FakeHost();
            host.Add(4243, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}\"");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            // git refuses the dirty tree, so the prune fails — and the broker must survive it.
            await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PruneForTaskAsync("cd012347", "Alice", repo));
            Assert.Empty(host.Killed);
            Assert.True(Directory.Exists(wt.WorktreePath));
        }

        [Fact]
        public async Task Prune_LockedWorktree_LeavesBrokerRunning()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cd012348", "Alice", isAssignee: true, repo);
            RunGit(repo, "worktree", "lock", wt.WorktreePath);

            var host = new FakeHost();
            host.Add(4244, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}\"");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.PruneForTaskAsync("cd012348", "Alice", repo));
            Assert.Empty(host.Killed);
            Assert.True(Directory.Exists(wt.WorktreePath));
        }

        /// <summary>
        /// A broker that was not there for the first reap (started between the reap and the
        /// remove) still pins the folder: git empties and unregisters the worktree, fails the
        /// rmdir, and the fallback reaps again and removes the empty folder.
        /// </summary>
        [Fact]
        public async Task Prune_BrokerAppearingAfterFirstReap_IsReapedInTheFallback()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cd012349", "Alice", isAssignee: true, repo);

            var holder = StartHolder(wt.WorktreePath);
            var host = new FakeHost();
            host.Add(holder.Id, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}\"", visibleFromListCall: 2);
            host.OnKill = _ =>
            {
                holder.Kill();
                holder.WaitForExit(5000);
            };
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            Assert.True(await mgr.PruneForTaskAsync("cd012349", "Alice", repo));
            Assert.Equal(new[] { holder.Id }, host.Killed);
            Assert.False(Directory.Exists(wt.WorktreePath), "the fallback rmdir removes the emptied folder");
        }

        /// <summary>
        /// A worktree git had already forgotten before the prune (its .git link lost, then
        /// <c>git worktree prune</c>) can still hold files. The remove fails ("not a working
        /// tree"), the worktree reads as unregistered, but the folder is not empty, so the
        /// fallback must not stop the broker.
        /// </summary>
        [Fact]
        public async Task Prune_AlreadyUnregisteredNonEmptyFolder_LeavesBrokerRunning()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            var wt = await mgr.CreateForTaskAsync("cd01234b", "Alice", isAssignee: true, repo);
            File.WriteAllText(Path.Combine(wt.WorktreePath, "keep.txt"), "user file");
            File.Delete(Path.Combine(wt.WorktreePath, ".git"));
            RunGit(repo, "worktree", "prune");

            var host = new FakeHost();
            host.Add(4246, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}\"");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            await Record.ExceptionAsync(() => mgr.PruneForTaskAsync("cd01234b", "Alice", repo));

            Assert.Empty(host.Killed);
            Assert.True(File.Exists(Path.Combine(wt.WorktreePath, "keep.txt")));
        }

        [Fact]
        public async Task Prune_NonMtShapedPath_NeverReaps()
        {
            string repo = NewRepo();
            var mgr = new WorktreeManager(_db);
            // A record pointing at a folder that is not an MT worktree id (as a corrupted row might).
            string odd = Path.Combine(repo, ".claude", "worktrees", "not-an-id");
            RunGit(repo, "worktree", "add", "-b", "task/odd", odd);
            _db.SaveWorktreeRecord("cd01234a", agentName: "Alice", worktreePath: odd, branchName: "task/odd", isCanonical: true);

            var host = new FakeHost();
            host.Add(4245, "node", $"{Node} {Script} serve --cwd \"{odd}\"");
            mgr.BrokerReaper = new CodexBrokerReaper(host);

            Assert.True(await mgr.PruneForTaskAsync("cd01234a", "Alice", repo));
            Assert.Empty(host.Killed);
            Assert.Equal(0, host.ListCalls);
        }

        [Fact]
        public async Task DeleteEmptyDirWithRetry_NonEmptyFolder_FailsWithoutWaiting()
        {
            string dir = NewTempDir("mt_reaper_nonempty");
            File.WriteAllText(Path.Combine(dir, "keep.txt"), "x");

            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(() => WorktreeManager.DeleteEmptyDirWithRetryAsync(dir));

            Assert.True(sw.ElapsedMilliseconds < 600, $"took {sw.ElapsedMilliseconds} ms; the full retry is 800 ms");
            Assert.True(File.Exists(Path.Combine(dir, "keep.txt")));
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
            host.Add(77, "node", $"{Node} {Script} serve --cwd \"{wt.WorktreePath}\"");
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

            private readonly Dictionary<int, int> _visibleFromCall = new Dictionary<int, int>();

            public void Add(int pid, string name, string commandLine, int visibleFromListCall = 1)
            {
                _candidates.Add(new CodexBrokerCandidate(pid, name, commandLine));
                _visibleFromCall[pid] = visibleFromListCall;
            }

            public IReadOnlyList<CodexBrokerCandidate> ListCandidates()
            {
                ListCalls++;
                if (ThrowOnList) throw new InvalidOperationException("boom");
                return _candidates.FindAll(c => ListCalls >= _visibleFromCall[c.Pid] && !Killed.Contains(c.Pid));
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

                public bool KillTree()
                {
                    if (_owner.ThrowOnKill) throw new InvalidOperationException("access denied");
                    _owner.Killed.Add(_pid);
                    _owner.OnKill?.Invoke(_pid);
                    return true;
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
            // Start returns before the child has opened its working directory; its first output line
            // comes after. Without this wait the folder could still be deleted as if nothing held it.
            p.StandardOutput.ReadLine();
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
