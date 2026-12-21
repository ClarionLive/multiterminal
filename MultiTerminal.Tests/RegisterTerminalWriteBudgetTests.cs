using System;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Tests that hold the process-wide <see cref="SqliteWriteGate"/> on purpose. They run alone:
    /// holding the static gate while another class writes would slow that class, and another class
    /// writing would change what these tests measure.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class WriteGateSerialCollection
    {
        public const string Name = "WriteGateSerial";
    }

    /// <summary>
    /// register_terminal returns within the register-path budget while the write gate is held
    /// (task cd0c3383 item 0).
    ///
    /// <para>Before the fix, the profile/activity side-writes had no budget. <c>SaveTerminalActivity</c>
    /// waited the gate's default 10s, so a registration made while a code-graph chunk held the gate
    /// stalled with it. The first fact holds the gate for longer than that path can bear and requires
    /// the call back well inside it. Falsified by calling <c>ApplyRegistrationProfile</c> directly
    /// (the pre-fix shape): the call then waits on the held gate and the fact goes red.</para>
    ///
    /// Uses a REAL <see cref="MessageBroker"/> with its databases isolated to temp files, and a real
    /// <see cref="ActivityService"/> so the gated activity write is on the path.
    /// </summary>
    [Collection(WriteGateSerialCollection.Name)]
    public sealed class RegisterTerminalWriteBudgetTests : IDisposable
    {
        /// <summary>How long the holder keeps the gate. Longer than the 2s budget with room to spare,
        /// shorter than the gate's 10s default so the pre-fix path would still be waiting.</summary>
        private const int HoldMs = 8000;

        /// <summary>The call must come back inside this. Budget (2s) plus generous slack for a loaded
        /// CI runner; still well under <see cref="HoldMs"/>, which is what the pre-fix path waits.</summary>
        private const int ReturnWithinMs = 5000;

        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

        private readonly string _dbPath;
        private readonly string _msgDbPath;

        public RegisterTerminalWriteBudgetTests()
        {
            var stamp = Guid.NewGuid().ToString("N");
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_regbudget_{stamp}.db");
            _msgDbPath = Path.Combine(Path.GetTempPath(), $"mt_regbudget_msg_{stamp}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", _msgDbPath);
        }

        public void Dispose()
        {
            SQLiteConnection.ClearAllPools();
            foreach (var basePath in new[] { _dbPath, _msgDbPath })
            {
                foreach (var f in new[] { basePath, basePath + "-wal", basePath + "-shm" })
                {
                    try
                    {
                        if (File.Exists(f)) File.Delete(f);
                    }
                    catch (IOException)
                    {
                        // A deferred write may still hold the file for a moment; a leftover temp file is harmless.
                    }
                }
            }

            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_MSGDB", null);
            GC.SuppressFinalize(this);
        }

        private static async Task<bool> CompletesAsync(Task task, TimeSpan within)
            => await Task.WhenAny(task, Task.Delay(within)).ConfigureAwait(false) == task;

        /// <summary>
        /// Holds the gate on a pool thread until <paramref name="release"/> completes (or
        /// <see cref="HoldMs"/> passes, so a failing test can never leave it held).
        /// </summary>
        private static Task HoldGate(TaskCompletionSource<bool> held, Task release)
            => Task.Run(() =>
            {
                using (SqliteWriteGate.EnterWrite("Test.RegisterBudgetHolder"))
                {
                    held.TrySetResult(SqliteWriteGate.IsHeldByCurrentThread);
                    Task.WhenAny(release, Task.Delay(HoldMs)).GetAwaiter().GetResult();
                }
            });

        private static MessageBroker NewBroker()
        {
            var broker = new MessageBroker();
            broker.ActivityService = new ActivityService(broker.TaskDb);
            return broker;
        }

        [Fact]
        public async Task Registration_under_a_held_write_gate_returns_within_budget_and_is_routable()
        {
            using var broker = NewBroker();
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");
                Assert.True(await held.Task, "holder fell through instead of holding the gate");

                var sw = Stopwatch.StartNew();
                var register = Task.Run(() => broker.RegisterTerminal("Zed", docId: "DZ"));
                bool returned = await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500));
                sw.Stop();

                Assert.True(returned, $"RegisterTerminal did not return while the gate was held ({sw.ElapsedMilliseconds}ms)");
                Assert.True(sw.ElapsedMilliseconds < ReturnWithinMs, $"RegisterTerminal took {sw.ElapsedMilliseconds}ms under a held gate");
                var result = await register;
                Assert.True(result.Success, result.Error);

                // Registered and routable now, not when the deferred write lands.
                Assert.Contains(broker.GetTerminals(), t => t.Name == "Zed" && t.IsConnected);

                // The profile write really was deferred, not run inline: the gate is still held, and
                // the profile does not exist yet. (Without this, a fast inline write would satisfy
                // every assertion above for the wrong reason.)
                Assert.False(broker.DeferredRegistrationWrites.IsCompleted, "nothing was deferred");
                Assert.False(broker.GetProfile("Zed").Success, "profile written while the gate was still held");
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            // Once the gate frees, the deferred write lands: never dropped.
            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred write never completed");
            var profile = broker.GetProfile("Zed");
            Assert.True(profile.Success, profile.Error);
            Assert.True(profile.Profile.IsOnline);
            Assert.NotNull(broker.TaskDb.GetTerminalActivity("Zed"));
        }

        /// <summary>
        /// The uncontended path is unchanged: the write runs inline, so the profile is online when the
        /// call returns. Guards against an implementation that simply always defers.
        /// </summary>
        [Fact]
        public void Uncontended_registration_writes_the_profile_before_returning()
        {
            using var broker = NewBroker();

            var result = broker.RegisterTerminal("Quinn", docId: "DQ");

            Assert.True(result.Success, result.Error);
            Assert.True(broker.DeferredRegistrationWrites.IsCompleted, "an uncontended write was deferred");
            var profile = broker.GetProfile("Quinn");
            Assert.True(profile.Success, profile.Error);
            Assert.True(profile.Profile.IsOnline);
            Assert.NotNull(broker.TaskDb.GetTerminalActivity("Quinn"));
        }

        /// <summary>
        /// A terminal that disconnects before its deferred write lands must not be brought back online
        /// by it; the disconnect already marked it offline.
        /// </summary>
        [Fact]
        public async Task A_deferred_write_for_a_terminal_that_has_since_disconnected_is_skipped()
        {
            using var broker = NewBroker();
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");

                var register = Task.Run(() => broker.RegisterTerminal("Yan", docId: "DY"));
                Assert.True(await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500)), "RegisterTerminal did not return");
                Assert.False(broker.DeferredRegistrationWrites.IsCompleted, "nothing was deferred");

                broker.UnregisterTerminal((await register).TerminalId);
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred write never completed");
            var profile = broker.GetProfile("Yan");
            Assert.True(!profile.Success || !profile.Profile.IsOnline, "a disconnected terminal was marked online by its late write");
        }

        /// <summary>
        /// A deferred RENAME whose new name is no longer live still marks the old name offline. The
        /// synchronous path always did that half, and skipping the whole transition dropped it.
        /// </summary>
        [Fact]
        public async Task A_deferred_rename_whose_new_name_has_gone_still_marks_the_old_name_offline()
        {
            using var broker = NewBroker();

            // A cached, online profile under the placeholder name, so "marked offline" is observable.
            Assert.True(broker.SetProfileOnline("Unassigned").Success);
            Assert.True(broker.GetProfile("Unassigned").Profile.IsOnline);

            // MT's placeholder row for doc DR, seeded with its launch nonce (uncontended).
            Assert.True(broker.RegisterTerminal("Unassigned", docId: "DR", nonce: "NR").Success);

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");

                // The session adopts the placeholder: a rename, deferred behind the held gate.
                var register = Task.Run(() => broker.RegisterTerminal("Nia", docId: "DR", nonce: "NR"));
                Assert.True(await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500)), "RegisterTerminal did not return");
                var result = await register;
                Assert.True(result.Success, result.Error);
                Assert.Contains(broker.GetTerminals(), t => t.Name == "Nia" && t.DocId == "DR");
                Assert.False(broker.DeferredRegistrationWrites.IsCompleted, "nothing was deferred");

                broker.UnregisterTerminal(result.TerminalId);
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred write never completed");
            Assert.False(broker.GetProfile("Unassigned").Profile.IsOnline, "the renamed-from name was left online");
            var nia = broker.GetProfile("Nia");
            Assert.True(!nia.Success || !nia.Profile.IsOnline, "the gone new name was marked online");
        }

        /// <summary>
        /// A <c>TerminalRegistered</c> subscriber that writes (MainForm's "Just connected" activity seed)
        /// goes through <see cref="MessageBroker.SeedConnectedActivity"/> (task cd0c3383). Under a
        /// held gate the registration still returns in about the subscriber's 250ms budget, NOT that plus
        /// the profile write's 2s: once the seed is queued, the profile write queues behind it without a
        /// wait of its own. Both land after the gate frees, in the order they were requested.
        /// </summary>
        /// <remarks>
        /// The subscriber here stands in for MainForm.OnMcpTerminalRegistered, which is not constructible
        /// in a test; that MainForm calls SeedConnectedActivity is by reading it, not pinned.
        /// </remarks>
        [Fact]
        public async Task A_writing_TerminalRegistered_subscriber_does_not_add_a_second_budget()
        {
            using var broker = NewBroker();
            broker.TerminalRegistered += (_, t) => broker.SeedConnectedActivity(t.Name);

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");

                var sw = Stopwatch.StartNew();
                var register = Task.Run(() => broker.RegisterTerminal("Sol", docId: "DS"));
                bool returned = await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500));
                sw.Stop();

                Assert.True(returned, $"RegisterTerminal did not return while the gate was held ({sw.ElapsedMilliseconds}ms)");

                // Well under the subscriber budget (250ms) plus the profile budget (2000ms).
                Assert.True(sw.ElapsedMilliseconds < 1500, $"RegisterTerminal took {sw.ElapsedMilliseconds}ms: the subscriber and the profile write each spent a budget");
                Assert.True((await register).Success);
                Assert.Null(broker.TaskDb.GetTerminalActivity("Sol"));
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred writes never completed");

            // Seed first, then the profile write's "Connected": the order they were requested in.
            var activity = broker.TaskDb.GetTerminalActivity("Sol");
            Assert.NotNull(activity);
            Assert.Equal("Connected", activity.Activity);
            Assert.True(broker.GetProfile("Sol").Profile.IsOnline);
        }

        /// <summary>
        /// A RETURNING agent (profile on file, offline since startup) that registers while its write is
        /// deferred is listed as soon as the call returns (pipeline run 1, Debugger MEDIUM). GetTerminals
        /// used to hide any connected row whose cached profile was offline, so during exactly the startup
        /// contention this ticket is about, a routable terminal vanished from list_terminals, the roster
        /// and every panel until its deferred write landed.
        /// </summary>
        [Fact]
        public async Task A_returning_agent_is_listed_while_its_registration_write_is_deferred()
        {
            using var broker = NewBroker();

            // What SetAllProfilesOffline leaves for an agent MT has seen before.
            Assert.True(broker.SetProfileOnline("Rho").Success);
            Assert.True(broker.SetProfileOffline("Rho").Success);

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");

                var register = Task.Run(() => broker.RegisterTerminal("Rho", docId: "DRho"));
                Assert.True(await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500)), "RegisterTerminal did not return");
                Assert.True((await register).Success);

                // The discriminator: the write really is still queued and the profile still offline.
                Assert.False(broker.DeferredRegistrationWrites.IsCompleted, "nothing was deferred");
                Assert.False(broker.GetProfile("Rho").Profile.IsOnline, "profile went online before the gate freed");

                Assert.Contains(broker.GetTerminals(), t => t.Name == "Rho");
                Assert.Contains("Rho", broker.GetOnlineAgentNames());
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred write never completed");
            Assert.True(broker.GetProfile("Rho").Profile.IsOnline);
        }

        /// <summary>
        /// A queued rename does not mark its OLD name offline when a live terminal holds that name by
        /// the time it runs (pipeline run 1, Debugger LOW). Here a second placeholder still holds
        /// "Unassigned".
        /// </summary>
        [Fact]
        public async Task A_deferred_rename_leaves_the_old_name_online_when_another_live_terminal_holds_it()
        {
            using var broker = NewBroker();
            Assert.True(broker.SetProfileOnline("Unassigned").Success);

            Assert.True(broker.RegisterTerminal("Unassigned", docId: "DP1", nonce: "NP1").Success);
            Assert.True(broker.RegisterTerminal("Unassigned", docId: "DP2", nonce: "NP2").Success);

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);

            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");

                var register = Task.Run(() => broker.RegisterTerminal("Ivo", docId: "DP1", nonce: "NP1"));
                Assert.True(await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500)), "RegisterTerminal did not return");
                Assert.True((await register).Success);
                Assert.False(broker.DeferredRegistrationWrites.IsCompleted, "nothing was deferred");
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous), "deferred write never completed");
            Assert.True(broker.IsAgentNameHeldByLiveTerminal("Unassigned"), "setup: DP2 should still hold the placeholder name");
            Assert.True(broker.GetProfile("Unassigned").Profile.IsOnline, "the queued rename marked a live old name offline");
            Assert.True(broker.GetProfile("Ivo").Profile.IsOnline);
        }

        /// <summary>
        /// The EXIT timing record carries what tells write-gate contention from thread-pool starvation
        /// (Adversary, pipeline run 2): how long since the request was first seen, and the pool's pending
        /// work and thread count. Asserted on the record the EXIT line is built from, not on the log
        /// text, which has no test seam. Also pins that RegisterTerminalUnique (MainForm's pre-register
        /// path) produces an EXIT record too (Debugger, run 2).
        /// </summary>
        [Fact]
        public void The_exit_record_shows_request_age_and_thread_pool_state_on_both_entry_points()
        {
            using var broker = NewBroker();
            var seen = new System.Collections.Generic.List<RegistrationTiming>();
            broker.RegistrationTimingObserved = t => seen.Add(t);

            long receivedHalfASecondAgo = Stopwatch.GetTimestamp() - (Stopwatch.Frequency / 2);
            Assert.True(broker.RegisterTerminal("Tam", docId: "DT", receivedTimestamp: receivedHalfASecondAgo).Success);

            var tam = Assert.Single(seen);
            Assert.Equal("Tam", tam.Name);
            Assert.NotNull(tam.ReceivedToStartMs);
            Assert.InRange(tam.ReceivedToStartMs.Value, 500, 60000);
            Assert.True(tam.PoolThreadCount > 0, "thread count not recorded");
            Assert.True(tam.PoolPendingWorkItems >= 0);
            Assert.Contains("pool.pending=", tam.ToExitLine(), StringComparison.Ordinal);

            Assert.True(broker.RegisterTerminalUnique("Uma", out var resolved, docId: "DU").Success);
            Assert.Equal(2, seen.Count);
            Assert.Equal(resolved, seen[1].Name);
            Assert.Null(seen[1].ReceivedToStartMs);
        }

        /// <summary>
        /// The seed is timed apart from dispatch, and a registration write that queues behind a queued
        /// seed says so instead of "deferred after 0ms" (Adversary, pipeline run 2). Record, not log text.
        /// </summary>
        [Fact]
        public async Task A_registration_write_queued_behind_the_seed_is_reported_as_such()
        {
            using var broker = NewBroker();
            broker.TerminalRegistered += (_, t) => broker.SeedConnectedActivity(t.Name);
            RegistrationTiming seen = null;
            broker.RegistrationTimingObserved = t => seen = t;

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task, Generous), "holder never took the gate");
                var register = Task.Run(() => broker.RegisterTerminal("Vic", docId: "DV"));
                Assert.True(await CompletesAsync(register, TimeSpan.FromMilliseconds(HoldMs - 500)), "RegisterTerminal did not return");
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder, Generous);
            }

            Assert.True(await CompletesAsync(broker.DeferredRegistrationWrites, Generous));
            Assert.NotNull(seen);
            Assert.StartsWith("deferred after", seen.Seed, StringComparison.Ordinal);
            Assert.True(seen.SeedMs >= RegistrationSeedFloorMs, $"seed time {seen.SeedMs}ms was not recorded apart from dispatch");
            Assert.Equal("queued behind seed", seen.Write);
        }

        /// <summary>The seed waits its 250ms budget before deferring; allow for timer granularity.</summary>
        private const int RegistrationSeedFloorMs = 200;

        /// <summary>
        /// The activity view answers "online" from connected terminals, not the profile flag, so it agrees
        /// with the terminal list while a registration write is deferred (Adversary, pipeline run 2).
        /// </summary>
        [Fact]
        public void Team_activity_follows_the_online_source_not_the_profile_flag()
        {
            using var broker = NewBroker();
            var activity = broker.ActivityService;
            Assert.True(broker.SetProfileOnline("Rho").Success);
            Assert.True(broker.SetProfileOffline("Rho").Success);   // returning agent, write still deferred
            Assert.True(broker.SetProfileOnline("Gone").Success);   // flag says online, no live terminal
            activity.UpdateActivity("Rho", "idle", "Just connected");
            activity.UpdateActivity("Gone", "idle", "Connected");

            activity.OnlineAgentNames = () => new[] { "Rho" };
            var names = activity.GetTeamActivity().Select(a => a.Terminal).ToList();

            Assert.Contains("Rho", names);
            Assert.DoesNotContain("Gone", names);
        }
    }
}
