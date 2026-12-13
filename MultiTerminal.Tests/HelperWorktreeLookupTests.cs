using System;
using System.Data.SQLite;
using System.IO;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// get_active_worktree for a helper spawned into its own worktree (task dbb3165a, pipeline Run 1,
    /// cross-model adversary): it has a worktree but no active task, and used to be told "no active worktree".
    /// </summary>
    public sealed class HelperWorktreeLookupTests : IDisposable
    {
        private readonly string _testDbPath;
        private readonly string _testMsgDbPath;

        public HelperWorktreeLookupTests()
        {
            _testDbPath = Path.Combine(Path.GetTempPath(), $"multiterminal_hwlookup_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _testDbPath);
            _testMsgDbPath = Path.Combine(Path.GetTempPath(), $"multiterminal_hwlookup_msg_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", _testMsgDbPath);
        }

        public void Dispose()
        {
            SQLiteConnection.ClearAllPools();
            foreach (var p in new[] { _testDbPath, _testDbPath + "-wal", _testDbPath + "-shm", _testMsgDbPath, _testMsgDbPath + "-wal", _testMsgDbPath + "-shm" })
            {
                try
                {
                    if (File.Exists(p)) File.Delete(p);
                }
                catch (IOException)
                {
                }
            }

            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", null);
        }

        private static readonly string WorktreePath = Path.Combine(@"C:\repo", ".claude", "worktrees", "w5-s");

        [Fact]
        public void A_helper_with_no_active_task_gets_its_spawn_worktree()
        {
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Helper", docId: "DH", nonce: null);
            var spawn = new SpawnService();
            spawn.HelperWorktrees.Record("DH", WorktreePath, "task/w5-s");

            var body = ((OkObjectResult)new WorktreesController(broker, spawn).GetActiveWorktree("Helper")).Value;

            Assert.Equal(WorktreePath, Read(body, "worktreePath"));
            Assert.Equal("task/w5-s", Read(body, "branchName"));
            Assert.Equal(@"C:\repo", Read(body, "repoRoot"));
            Assert.Null(Read(body, "taskId"));
        }

        [Fact]
        public void A_query_scoped_to_a_project_the_worktree_is_not_in_gets_no_worktree()
        {
            // The active-task path is project-scoped; the helper fallback must be too (pipeline Run 2).
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Helper", docId: "DH", nonce: null);
            var spawn = new SpawnService();
            spawn.HelperWorktrees.Record("DH", WorktreePath, "task/w5-s");

            var body = ((OkObjectResult)new WorktreesController(broker, spawn).GetActiveWorktree("Helper", projectId: "some-other-project")).Value;

            Assert.Null(Read(body, "worktreePath"));
        }

        [Fact]
        public void A_later_pane_reusing_the_name_does_not_inherit_the_worktree()
        {
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Helper", docId: "DH", nonce: null);
            var spawn = new SpawnService();
            spawn.HelperWorktrees.Record("DH", WorktreePath, "task/w5-s");
            broker.UnregisterTerminal("DH");
            broker.RegisterTerminal("Helper", docId: "DH2", nonce: null);

            var body = ((OkObjectResult)new WorktreesController(broker, spawn).GetActiveWorktree("Helper")).Value;

            Assert.Null(Read(body, "worktreePath"));
        }

        private static object Read(object anonymous, string name) => anonymous.GetType().GetProperty(name)?.GetValue(anonymous);
    }
}
