using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Brief blocks through the spawn and save endpoints (task 744d5641): SpawnController expands references
    /// before any pane exists, and BriefBlocksController tells connected helpers on an older version.
    /// </summary>
    public sealed class BriefBlockSpawnTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly string _msgDbPath;
        private readonly BriefBlockStore _store;

        public BriefBlockSpawnTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_bbspawn_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            _msgDbPath = Path.Combine(Path.GetTempPath(), $"mt_bbspawn_msg_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", _msgDbPath);
            _store = new BriefBlockStore();
        }

        public void Dispose()
        {
            _store.Dispose();
            SQLiteConnection.ClearAllPools();
            foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _msgDbPath, _msgDbPath + "-wal", _msgDbPath + "-shm" })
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

        [Fact]
        public async Task The_helper_is_handed_the_expanded_job_and_the_versions_are_recorded()
        {
            _store.Save("p1", "rules", "RULE ONE", "Diana");
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Diana",
                BriefProjectId = "p1",
                InitialPrompt = "Do X.\n{{block:rules}}\nThen report.",
            });

            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.Equal("Do X.\nRULE ONE\nThen report.", seen.InitialPrompt);
            var blocks = (object[])Read(ok.Value, "briefBlocks");
            Assert.Equal("rules", Read(Assert.Single(blocks), "name"));
            Assert.Equal(1, Read(blocks[0], "version"));
            Assert.Single(seen.Service.BlockUsage.FindStale("p1", "rules", 2));
        }

        [Fact]
        public async Task An_unknown_block_refuses_the_spawn_and_names_it()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Diana",
                BriefProjectId = "p1",
                InitialPrompt = "{{block:nope}}",
            });

            var problem = Assert.IsType<ObjectResult>(result);
            Assert.Equal(400, problem.StatusCode);
            Assert.Contains("nope", ((ProblemDetails)problem.Value).Detail, StringComparison.Ordinal);
            Assert.False(seen.Reached);
        }

        [Fact]
        public async Task References_without_a_project_are_refused()
        {
            _store.Save("p1", "rules", "R", "Diana");
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest { AgentName = "Helper", SpawnerName = "Diana", InitialPrompt = "{{block:rules}}" });

            Assert.Equal(400, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.False(seen.Reached);
        }

        [Fact]
        public async Task The_expanded_job_has_its_own_cap_above_the_typed_one()
        {
            // 3 x 16,000 expands well past the typed cap and is accepted; 4 x 16,000 plus text exceeds 64,000.
            _store.Save("p1", "big", new string('x', BriefBlockStore.MaxContentChars), "Diana");
            var (controller, seen) = Harness();

            var fits = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Diana",
                BriefProjectId = "p1",
                InitialPrompt = "{{block:big}}{{block:big}}{{block:big}}",
            });
            Assert.IsType<OkObjectResult>(fits);
            Assert.Equal(3 * BriefBlockStore.MaxContentChars, seen.InitialPrompt.Length);

            seen.Reached = false;
            var over = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper2",
                SpawnerName = "Diana",
                BriefProjectId = "p1",
                InitialPrompt = "!{{block:big}}{{block:big}}{{block:big}}{{block:big}}",
            });
            Assert.Equal(400, Assert.IsType<ObjectResult>(over).StatusCode);
            Assert.False(seen.Reached);
        }

        [Fact]
        public async Task Saving_a_new_version_notifies_only_connected_helpers_on_an_older_one()
        {
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Diana", docId: "DD", nonce: null);
            broker.RegisterTerminal("Live", docId: "DL", nonce: null);
            broker.RegisterTerminal("Gone", docId: "DG", nonce: null);
            broker.UnregisterTerminal("DG");

            var spawn = new SpawnService();
            _store.Save("p1", "rules", "v1", "Diana");
            spawn.BlockUsage.Record("DL", "Live", "p1", new List<BriefBlockUse> { new("rules", 1) });
            spawn.BlockUsage.Record("DG", "Gone", "p1", new List<BriefBlockUse> { new("rules", 1) });
            var controller = new BriefBlocksController(_store, spawn, broker);

            var result = await controller.Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", UpdatedBy = "Diana", NotifyHelpers = true });

            var body = Assert.IsType<OkObjectResult>(result).Value;
            Assert.Equal(2, Read(body, "version"));
            var notified = ((List<object>)Read(body, "notified")).Select(o => (string)Read(o, "helper")).ToList();
            var notNotified = ((List<object>)Read(body, "notNotified")).Select(o => (string)Read(o, "helper")).ToList();
            Assert.Equal(new[] { "Live" }, notified);
            Assert.Equal(new[] { "Gone" }, notNotified);

            // Told once: a second save of the same version does not re-list Live as stale for v2.
            Assert.DoesNotContain(spawn.BlockUsage.FindStale("p1", "rules", 2), s => s.HelperName == "Live");
        }

        [Fact]
        public async Task Without_notifyHelpers_nobody_is_messaged_but_stale_helpers_are_listed()
        {
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Diana", docId: "DD", nonce: null);
            broker.RegisterTerminal("Live", docId: "DL", nonce: null);
            var spawn = new SpawnService();
            _store.Save("p1", "rules", "v1", "Diana");
            spawn.BlockUsage.Record("DL", "Live", "p1", new List<BriefBlockUse> { new("rules", 1) });

            var result = await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", UpdatedBy = "Diana" });

            var body = Assert.IsType<OkObjectResult>(result).Value;
            Assert.Empty((List<object>)Read(body, "notified"));
            Assert.Single((Array)Read(body, "helpersOnOlderVersion"));
        }

        private static object Read(object anonymous, string name) => anonymous.GetType().GetProperty(name)?.GetValue(anonymous);

        private sealed class Seen
        {
            public bool Reached { get; set; }

            public string InitialPrompt { get; set; }

            public SpawnService Service { get; set; }
        }

        private (SpawnController Controller, Seen Seen) Harness()
        {
            var seen = new Seen();
            var service = new SpawnService
            {
                OnSpawnRequested = (agentName, _, _, initialPrompt, _, _, _, _) =>
                {
                    seen.Reached = true;
                    seen.InitialPrompt = initialPrompt;
                    return Task.FromResult((true, "doc-" + agentName, (string)null, agentName));
                },
            };
            seen.Service = service;
            return (new SpawnController(service, projectDatabase: null, broker: null, briefBlocks: _store), seen);
        }
    }
}
