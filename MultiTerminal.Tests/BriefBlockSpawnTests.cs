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

        private const string DianaNonce = "NONCE-DIANA";

        /// <summary>
        /// A broker with Diana (the PM, nonce-proven) and helpers spawned BY her; each is recorded as having been
        /// given rules@1 through a latest reference.
        /// </summary>
        private static (MessageBroker Broker, SpawnService Spawn) NotifyWorld(params string[] helpers)
        {
            var broker = new MessageBroker();
            broker.RegisterTerminal("Diana", docId: "DD", nonce: DianaNonce);
            var spawn = new SpawnService();
            foreach (string h in helpers)
            {
                broker.RegisterTerminal(h, docId: "D-" + h, nonce: "N-" + h);
                spawn.Panes.Record("D-" + h, h, "DD", DianaNonce);
                spawn.BlockUsage.Record("D-" + h, h, "p1", new List<BriefBlockUse> { new("rules", 1) });
            }

            return (broker, spawn);
        }

        private static List<string> Helpers(object body, string list) => ((List<object>)Read(body, list)).Select(o => (string)Read(o, "helper")).ToList();

        private static string Reason(object body, string helper)
            => ((List<object>)Read(body, "notNotified")).Where(o => (string)Read(o, "helper") == helper).Select(o => (string)Read(o, "reason")).Single();

        [Fact]
        public async Task Saving_a_new_version_notifies_only_connected_helpers_on_an_older_one()
        {
            var (broker, spawn) = NotifyWorld("Live", "Gone");
            using var brokerScope = broker;
            broker.UnregisterTerminal("D-Gone");
            _store.Save("p1", "rules", "v1", "Diana");

            var result = await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", NotifyHelpers = true }, DianaNonce);

            var body = Assert.IsType<OkObjectResult>(result).Value;
            Assert.Equal(2, Read(body, "version"));
            Assert.Equal(new[] { "Live" }, Helpers(body, "notified"));
            Assert.Equal("no longer connected", Reason(body, "Gone"));

            // MarkUpdated recorded that Live now holds v2, so it is no longer stale against v2.
            Assert.DoesNotContain(spawn.BlockUsage.FindStale("p1", "rules", 2), s => s.HelperName == "Live");
        }

        [Fact]
        public async Task A_helper_another_pane_spawned_is_not_notified()
        {
            var (broker, spawn) = NotifyWorld("Mine");
            using var brokerScope = broker;
            broker.RegisterTerminal("Theirs", docId: "D-Theirs", nonce: "N-Theirs");
            spawn.Panes.Record("D-Theirs", "Theirs", "D-other-pm", "NONCE-OTHER");
            spawn.BlockUsage.Record("D-Theirs", "Theirs", "p1", new List<BriefBlockUse> { new("rules", 1) });
            _store.Save("p1", "rules", "v1", "Diana");

            var body = Assert.IsType<OkObjectResult>(await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", NotifyHelpers = true }, DianaNonce)).Value;

            Assert.Equal(new[] { "Mine" }, Helpers(body, "notified"));

            // Another PM's helper is neither messaged nor named; it is only counted (pipeline Run 2, security).
            Assert.Empty((List<object>)Read(body, "notNotified"));
            Assert.DoesNotContain("Theirs", ((Array)Read(body, "helpersOnOlderVersion")).Cast<object>().Select(o => (string)Read(o, "helper")));
            Assert.Equal(1, Read(body, "otherHelpersOnOlderVersion"));
        }

        [Fact]
        public async Task A_save_without_a_proven_pane_is_refused_and_nothing_is_saved()
        {
            // A typed author could claim to be anyone, and the spawn result's "written by you" check reads the
            // author, so an unproven save is refused outright (pipeline Run 2, security).
            var (broker, spawn) = NotifyWorld("Live");
            using var brokerScope = broker;

            var result = await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v1", UpdatedBy = "Diana", NotifyHelpers = true }, null);

            Assert.Equal(401, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Null(_store.Get("p1", "rules"));
        }

        [Theory]
        [InlineData("Diana", true)]
        [InlineData("Mallory", false)]
        public async Task The_spawn_result_says_whether_each_block_was_written_by_the_proven_spawner(string author, bool expected)
        {
            using var broker = new MessageBroker();
            broker.RegisterTerminal("Diana", docId: "DD", nonce: DianaNonce);
            _store.Save("p1", "rules", "text", author);
            var (controller, _) = Harness(broker);

            // spawnerName is typed as the author in both cases; only the nonce-proven pane (Diana) counts.
            var ok = Assert.IsType<OkObjectResult>(await controller.SpawnTerminal(
                new SpawnTerminalRequest { AgentName = "Helper", SpawnerName = author, BriefProjectId = "p1", InitialPrompt = "{{block:rules}}" },
                DianaNonce));

            var block = Assert.Single((object[])Read(ok.Value, "briefBlocks"));
            Assert.Equal(expected, Read(block, "writtenBySpawner"));
        }

        [Fact]
        public async Task A_save_to_an_unregistered_project_is_refused_when_projects_are_known()
        {
            var (broker, spawn) = NotifyWorld();
            using var brokerScope = broker;
            using var projects = new ProjectDatabase();
            var real = MultiTerminal.Models.Project.Create("Real", Path.GetTempPath());
            projects.SaveRichProject(real);
            var controller = new BriefBlocksController(_store, spawn, broker, projects);

            var refused = await controller.Save(new SaveBriefBlockRequest { ProjectId = "no-such-project", Name = "rules", Content = "x" }, DianaNonce);
            var accepted = await controller.Save(new SaveBriefBlockRequest { ProjectId = real.Id, Name = "rules", Content = "x" }, DianaNonce);

            Assert.Equal(404, Assert.IsType<ObjectResult>(refused).StatusCode);
            Assert.Null(_store.Get("no-such-project", "rules"));
            Assert.IsType<OkObjectResult>(accepted);
        }

        [Fact]
        public async Task A_proven_pane_is_recorded_as_the_author_whatever_updatedBy_says()
        {
            var (broker, spawn) = NotifyWorld();
            using var brokerScope = broker;

            await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v1", UpdatedBy = "Owner" }, DianaNonce);

            Assert.Equal("Diana", _store.Get("p1", "rules").CreatedBy);
        }

        [Fact]
        public async Task A_helper_that_has_not_collected_its_job_is_not_notified()
        {
            var (broker, spawn) = NotifyWorld("Booting");
            using var brokerScope = broker;
            spawn.Jobs.TryAdd("D-Booting", "Booting", "Diana", "the job");
            _store.Save("p1", "rules", "v1", "Diana");

            var body = Assert.IsType<OkObjectResult>(await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", NotifyHelpers = true }, DianaNonce)).Value;

            Assert.Empty(Helpers(body, "notified"));
            Assert.Contains("not collected its job", Reason(body, "Booting"), StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_helper_pinned_to_an_old_version_is_not_stale()
        {
            var (broker, spawn) = NotifyWorld();
            using var brokerScope = broker;
            broker.RegisterTerminal("Pinned", docId: "D-Pinned", nonce: "N-Pinned");
            spawn.Panes.Record("D-Pinned", "Pinned", "DD", DianaNonce);
            spawn.BlockUsage.Record("D-Pinned", "Pinned", "p1", new List<BriefBlockUse> { new("rules", 1, Pinned: true) });
            _store.Save("p1", "rules", "v1", "Diana");

            var body = Assert.IsType<OkObjectResult>(await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2", NotifyHelpers = true }, DianaNonce)).Value;

            Assert.Empty((Array)Read(body, "helpersOnOlderVersion"));
            Assert.Empty(Helpers(body, "notified"));
        }

        [Fact]
        public async Task Without_notifyHelpers_nobody_is_messaged_but_stale_helpers_are_listed()
        {
            var (broker, spawn) = NotifyWorld("Live");
            using var brokerScope = broker;
            _store.Save("p1", "rules", "v1", "Diana");

            var body = Assert.IsType<OkObjectResult>(await new BriefBlocksController(_store, spawn, broker)
                .Save(new SaveBriefBlockRequest { ProjectId = "p1", Name = "rules", Content = "v2" }, DianaNonce)).Value;

            Assert.Empty(Helpers(body, "notified"));
            Assert.Single((Array)Read(body, "helpersOnOlderVersion"));
        }

        [Theory]
        [InlineData(true, "FROM A")]  // both given: the explicit brief project wins
        [InlineData(false, "FROM B")] // only projectId: it is the brief project too
        public async Task An_explicit_briefProjectId_wins_over_projectId(bool passBriefProject, string expected)
        {
            // Project B is real (projectId resolves the helper's working directory). The same block name exists
            // in A and B, so a lookup in the wrong project would succeed silently rather than fail.
            string dir = Path.Combine(Path.GetTempPath(), $"mt_bbproj_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            using var projects = new ProjectDatabase();
            var b = MultiTerminal.Models.Project.Create("ProjB", dir);
            b.SourcePath = dir;
            projects.SaveRichProject(b);
            _store.Save("proj-a", "rules", "FROM A", "Diana");
            _store.Save(b.Id, "rules", "FROM B", "Diana");

            var seen = new Seen();
            var service = new SpawnService
            {
                OnSpawnRequested = (agentName, _, _, initialPrompt, _, _, _, _) =>
                {
                    seen.InitialPrompt = initialPrompt;
                    return Task.FromResult((true, "doc-h", (string)null, agentName));
                },
            };
            var controller = new SpawnController(service, projects, broker: null, briefBlocks: _store);

            try
            {
                var result = await controller.SpawnTerminal(new SpawnTerminalRequest
                {
                    AgentName = "Helper",
                    SpawnerName = "Diana",
                    ProjectId = b.Id,
                    BriefProjectId = passBriefProject ? "proj-a" : null,
                    InitialPrompt = "{{block:rules}}",
                });

                Assert.IsType<OkObjectResult>(result);
                Assert.Equal(expected, seen.InitialPrompt);
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public async Task A_version_saved_while_the_helper_was_spawning_is_reported()
        {
            _store.Save("p1", "rules", "v1", "Diana");
            var seen = new Seen();
            var service = new SpawnService
            {
                OnSpawnRequested = (agentName, _, _, initialPrompt, _, _, _, _) =>
                {
                    seen.InitialPrompt = initialPrompt;
                    _store.Save("p1", "rules", "v2", "Diana"); // lands after expansion, before the usage is recorded
                    return Task.FromResult((true, "doc-h", (string)null, agentName));
                },
            };
            var controller = new SpawnController(service, projectDatabase: null, broker: null, briefBlocks: _store);

            var ok = Assert.IsType<OkObjectResult>(await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Diana",
                BriefProjectId = "p1",
                InitialPrompt = "{{block:rules}}",
            }));

            Assert.Equal("v1", seen.InitialPrompt);
            var updated = Assert.Single((List<object>)Read(ok.Value, "blocksUpdatedDuringSpawn"));
            Assert.Equal(2, Read(updated, "latestVersion"));
        }

        [Fact]
        public async Task Near_miss_references_are_reported_not_silently_dropped()
        {
            var (controller, seen) = Harness();

            var ok = Assert.IsType<OkObjectResult>(await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Diana",
                InitialPrompt = "Rules: {{block:Standing-Rules}}",
            }));

            Assert.Equal("Rules: {{block:Standing-Rules}}", seen.InitialPrompt);
            Assert.Equal(new[] { "{{block:Standing-Rules}}" }, (IReadOnlyList<string>)Read(ok.Value, "unexpandedReferences"));
        }

        [Fact]
        public void The_size_bound_is_checked_before_the_text_is_built()
        {
            _store.Save("p1", "big", new string('x', 1000), "Diana");
            string job = string.Concat(Enumerable.Repeat("{{block:big}}", 100));

            var r = BriefBlockExpander.Expand(job, (n, v) => _store.Get("p1", n, v), maxChars: 64_000);

            Assert.True(r.OverLimit);
            Assert.Equal(100 * 1000L, r.ExpandedLength);
            Assert.Same(job, r.Text); // not built: the input comes back untouched
        }

        private static object Read(object anonymous, string name) => anonymous.GetType().GetProperty(name)?.GetValue(anonymous);

        private sealed class Seen
        {
            public bool Reached { get; set; }

            public string InitialPrompt { get; set; }

            public SpawnService Service { get; set; }
        }

        private (SpawnController Controller, Seen Seen) Harness() => Harness(null);

        private (SpawnController Controller, Seen Seen) Harness(MessageBroker broker)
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
            return (new SpawnController(service, projectDatabase: null, broker: broker, briefBlocks: _store), seen);
        }
    }
}
