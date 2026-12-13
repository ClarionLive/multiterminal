#nullable enable
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// close_helper(graceful:true) through SpawnController (task 7d977b9f): the helper gets a notice and at least
    /// until it acknowledges or its turn ends before the pane closes, the result says which, and the ownership
    /// check in front of it is the one close_helper always had.
    /// </summary>
    public sealed class GracefulCloseTests : IDisposable
    {
        private const string PmDocId = "doc-pm";
        private const string PmNonce = "NONCE-PM";
        private const string HelperDocId = "doc-helper";
        private const string HelperNonce = "NONCE-HELPER";

        private readonly string _dbPath;
        private readonly string _msgDbPath;
        private readonly TimeSpan _savedPoll;

        public GracefulCloseTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_graceful_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            _msgDbPath = Path.Combine(Path.GetTempPath(), $"mt_graceful_msg_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", _msgDbPath);
            _savedPoll = SpawnController.GracefulClosePoll;
            SpawnController.GracefulClosePoll = TimeSpan.FromMilliseconds(50);
        }

        public void Dispose()
        {
            SpawnController.GracefulClosePoll = _savedPoll;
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
        public async Task The_helper_acknowledging_closes_it_and_the_result_says_so()
        {
            using var h = new Harness();

            var closing = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            Assert.Empty(h.Closed); // still waiting: the helper has not answered yet
            var ack = Assert.IsType<OkObjectResult>(h.Controller.ReadyToClose(HelperNonce));
            Assert.Equal(true, Prop(ack.Value, "acknowledged"));

            var ok = Assert.IsType<OkObjectResult>(await closing);
            Assert.Equal("acknowledged", Prop(ok.Value, "outcome"));
            Assert.Equal(new[] { HelperDocId }, h.Closed);
        }

        [Fact]
        public async Task The_helpers_turn_ending_after_the_notice_closes_it()
        {
            using var h = new Harness();

            var closing = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "turn ended", detailsJson: "{\"agent_id\":null}");

            var ok = Assert.IsType<OkObjectResult>(await closing);
            Assert.Equal("turn_ended", Prop(ok.Value, "outcome"));
            Assert.Single(h.Closed);
        }

        [Fact]
        public async Task A_helper_busy_when_the_notice_arrives_gets_the_next_turn_too()
        {
            // Mid-turn at notice time: the end of THAT turn came before it could read the notice, so the close
            // waits for the turn the notice starts (pipeline Run 1, verifier).
            using var h = new Harness();
            h.Feed.RecordGeneralActivity("TOOL_COMPLETE", "Bob", "still working", detailsJson: "{\"agent_id\":null}");

            var closing = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "the turn it was in", detailsJson: "{\"agent_id\":null}");
            await Task.Delay(400);
            Assert.Empty(h.Closed); // one turn end is not enough for a helper that was busy
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "the turn the notice started", detailsJson: "{\"agent_id\":null}");

            var ok = Assert.IsType<OkObjectResult>(await closing);
            Assert.Equal("turn_ended", Prop(ok.Value, "outcome"));
            Assert.Single(h.Closed);
        }

        [Fact]
        public async Task The_helpers_turn_end_is_seen_behind_more_than_a_page_of_other_agents_rows()
        {
            // The feed returns 200 rows per read. Re-reading from a fixed watermark never got past them, so a
            // busy feed turned every graceful close into a timeout (pipeline Run 1, debugger + code-reviewer).
            using var h = new Harness();

            var closing = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            for (int i = 0; i < 450; i++)
                h.Feed.RecordGeneralActivity("TOOL_COMPLETE", "SomeoneElse", $"row {i}", detailsJson: "{\"agent_id\":null}");
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "turn ended", detailsJson: "{\"agent_id\":null}");

            var ok = Assert.IsType<OkObjectResult>(await closing);
            Assert.Equal("turn_ended", Prop(ok.Value, "outcome"));
            Assert.True((double)Prop(ok.Value, "waitedSeconds")! < 25, "the turn end must end the wait, not the timeout");
        }

        [Fact]
        public async Task A_helper_session_that_disconnects_mid_wait_ends_the_wait()
        {
            using var h = new Harness();

            var closing = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            h.Broker.UnregisterTerminal(HelperDocId);

            // The wait ends promptly with "disconnected" instead of running out the clock. What the close does next
            // depends on why the session went: a pane the Owner closed answers 404, a pane that is still open
            // (after /clear or /exit) is closed. This harness's close stub always succeeds, so only the prompt end
            // of the wait is checked here.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await closing;
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "a vanished pane must not run out the clock");
            Assert.Equal(new[] { HelperDocId }, h.Closed);
            Assert.Equal("disconnected", Prop(Assert.IsType<OkObjectResult>(result).Value, "outcome"));
        }

        [Fact]
        public async Task A_helper_still_asking_the_owner_when_the_wait_runs_out_is_not_closed()
        {
            // Answering the notice with a question blocks without a TURN_END; closing at the timeout would lose
            // the question (pipeline Run 1, cross-model adversary).
            using var h = new Harness();

            var closing = h.Close(graceful: true, timeoutSec: 5);
            await Task.Delay(200);
            h.Broker.AgentAttention.ApplyNotification(new Dictionary<string, object>
            {
                ["session_id"] = "sess-bob",
                ["agent_name"] = "Bob",
                ["raw_type"] = "elicitation_dialog",
                ["message"] = "Should I commit the half-done migration?",
            });

            var refused = Assert.IsType<ObjectResult>(await closing);
            Assert.Equal(409, refused.StatusCode);
            Assert.Equal("waiting_on_owner", Prop(refused.Value, "outcome"));
            Assert.Empty(h.Closed);
            Assert.False(h.Service.GracefulClose.IsPending(HelperDocId), "the wait must be released even when nothing is closed");
        }

        [Fact]
        public async Task A_turn_that_ended_before_the_notice_and_a_subagent_turn_end_do_not_count()
        {
            using var h = new Harness();
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "earlier turn", detailsJson: "{\"agent_id\":null}");

            var closing = h.Close(graceful: true, timeoutSec: 5);
            await Task.Delay(200);
            h.Feed.RecordGeneralActivity("TURN_END", "Bob", "a subagent stopped", detailsJson: "{\"agent_id\":\"sub-1\"}");

            var ok = Assert.IsType<OkObjectResult>(await closing);
            Assert.Equal("timed_out", Prop(ok.Value, "outcome"));
            Assert.Single(h.Closed);
        }

        [Fact]
        public async Task The_ownership_check_still_comes_first()
        {
            using var h = new Harness();

            Assert.Equal(401, Assert.IsType<ObjectResult>(await h.Close(graceful: true, timeoutSec: 5, nonce: "NONCE-WRONG")).StatusCode);
            Assert.Equal(404, Assert.IsType<ObjectResult>(await h.Close(graceful: true, timeoutSec: 5, name: "Nobody")).StatusCode);
            Assert.False(h.Service.GracefulClose.IsPending(HelperDocId), "a refused close must not start waiting");
            Assert.Empty(h.Closed);
        }

        [Fact]
        public async Task A_second_graceful_close_while_one_waits_is_refused()
        {
            using var h = new Harness();

            var first = h.Close(graceful: true, timeoutSec: 30);
            await Task.Delay(200);
            Assert.Equal(409, Assert.IsType<ObjectResult>(await h.Close(graceful: true, timeoutSec: 5)).StatusCode);

            h.Controller.ReadyToClose(HelperNonce);
            Assert.IsType<OkObjectResult>(await first);
        }

        [Fact]
        public async Task A_helper_that_never_connected_is_closed_at_once()
        {
            using var h = new Harness();
            h.Broker.UnregisterTerminal(HelperDocId);

            var ok = Assert.IsType<OkObjectResult>(await h.Close(graceful: true, timeoutSec: 30));

            Assert.Equal("not_connected", Prop(ok.Value, "outcome"));
            Assert.Single(h.Closed);
        }

        [Fact]
        public void Ready_to_close_with_nothing_waiting_does_nothing()
        {
            using var h = new Harness();

            var ok = Assert.IsType<OkObjectResult>(h.Controller.ReadyToClose(HelperNonce));

            Assert.Equal(false, Prop(ok.Value, "acknowledged"));
            Assert.Equal(401, Assert.IsType<ObjectResult>(h.Controller.ReadyToClose("NONCE-WRONG")).StatusCode);
        }

        [Fact]
        public async Task Without_graceful_the_close_is_immediate_as_before()
        {
            using var h = new Harness();

            var ok = Assert.IsType<OkObjectResult>(await h.Close(graceful: false, timeoutSec: null));

            Assert.Equal("immediate", Prop(ok.Value, "outcome"));
            Assert.Single(h.Closed);
        }

        private static object? Prop(object? anonymous, string name) => anonymous?.GetType().GetProperty(name)?.GetValue(anonymous);

        private sealed class Harness : IDisposable
        {
            public Harness()
            {
                Broker.RegisterTerminal("Alice", docId: PmDocId, nonce: PmNonce);
                Broker.RegisterTerminal("Bob", docId: HelperDocId, nonce: HelperNonce);
                Service = new SpawnService
                {
                    OnCloseRequested = docId =>
                    {
                        Closed.Add(docId);
                        return Task.FromResult(true);
                    },
                };
                Service.Panes.Record(HelperDocId, "Bob", PmDocId, PmNonce);
                Controller = new SpawnController(Service, projectDatabase: null, Broker, briefBlocks: null, activityFeed: Feed);
            }

            public MessageBroker Broker { get; } = new MessageBroker();

            public ActivityFeedService Feed { get; } = new ActivityFeedService();

            public SpawnService Service { get; }

            public SpawnController Controller { get; }

            public List<string> Closed { get; } = new();

            public Task<IActionResult> Close(bool graceful, int? timeoutSec, string nonce = PmNonce, string name = "Bob")
                => Controller.CloseSpawnedTerminal(new CloseSpawnedTerminalRequest { TerminalName = name, Graceful = graceful, TimeoutSec = timeoutSec }, nonce);

            public void Dispose()
            {
                Feed.Dispose();
                Broker.Dispose();
            }
        }
    }
}
