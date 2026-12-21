using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// <see cref="DeferredGatedWriteChain"/> against a stub host (task cd0c3383, pipeline run 1). No
    /// broker and no database: each fact holds the process-wide gate so writes are deferred, then checks
    /// what the chain did with them.
    /// </summary>
    [Collection(WriteGateSerialCollection.Name)]
    public sealed class DeferredGatedWriteChainTests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

        private sealed class StubHost : IDeferredGatedWriteHost
        {
            public readonly ConcurrentDictionary<string, bool> Live = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            public readonly ConcurrentQueue<string> Gone = new ConcurrentQueue<string>();
            public readonly ConcurrentQueue<string> Info = new ConcurrentQueue<string>();
            public readonly ConcurrentQueue<string> Warnings = new ConcurrentQueue<string>();

            public bool IsNameLive(string name) => Live.TryGetValue(name, out var live) && live;

            public void OnNameGoneAfterWrite(string name) => Gone.Enqueue(name);

            public void LogInfo(string message) => Info.Enqueue(message);

            public void LogWarning(string message) => Warnings.Enqueue(message);
        }

        private static async Task<bool> CompletesAsync(Task task)
            => await Task.WhenAny(task, Task.Delay(Generous)).ConfigureAwait(false) == task;

        /// <summary>Holds the gate until <paramref name="release"/> completes (bounded, so a failure cannot leak it).</summary>
        private static Task HoldGate(TaskCompletionSource<bool> held, Task release)
            => Task.Run(() =>
            {
                using (SqliteWriteGate.EnterWrite("Test.ChainHolder"))
                {
                    held.TrySetResult(SqliteWriteGate.IsHeldByCurrentThread);
                    Task.WhenAny(release, Task.Delay(15000)).GetAwaiter().GetResult();
                }
            });

        private static GatedWrite Write(string name, string key, List<string> log, string tag, Action whenGone = null)
        {
            Action run = () =>
            {
                lock (log)
                {
                    log.Add(tag);
                }
            };
            return new GatedWrite(name, key, run, () => { run(); return true; }, whenGone);
        }

        /// <summary>
        /// Coalescing bounds the queue by key: at most one QUEUED write per key. Re-queuing the same key
        /// replaces the queued one and moves it to the back, after writes queued in between. One the
        /// worker has already taken off the queue may also run (here "a1", if the worker got to it before
        /// "a2" arrived), which is why the assertion ignores it.
        /// </summary>
        [Fact]
        public async Task Same_key_coalesces_to_one_run_at_the_back_of_the_queue()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            host.Live["B"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain");
            var log = new List<string>();

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                chain.RunOrQueue(Write("A", "k-a", log, "a1"), budgetMs: 50);
                chain.RunOrQueue(Write("B", "k-b", log, "b"), budgetMs: 50);
                chain.RunOrQueue(Write("A", "k-a", log, "a2"), budgetMs: 50);
                chain.RunOrQueue(Write("A", "k-a", log, "a3"), budgetMs: 50);

                // The worker takes the first entry at once and waits on the gate with it, so at most
                // one entry is out of the queue; the rest must have collapsed to one per key.
                Assert.InRange(chain.QueuedCount, 1, 2);
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
            Assert.Equal(new[] { "b", "a3" }, log.Where(t => t != "a1").ToArray());
            Assert.Contains(host.Info, m => m.Contains("coalesced", StringComparison.Ordinal));
        }

        /// <summary>
        /// Once anything is queued, a later write queues behind it without spending its own budget.
        /// </summary>
        [Fact]
        public async Task A_write_behind_a_queued_one_does_not_wait_its_budget()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain");
            var log = new List<string>();

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                chain.RunOrQueue(Write("A", "k-1", log, "1"), budgetMs: 50);

                var sw = Stopwatch.StartNew();
                chain.RunOrQueue(Write("A", "k-2", log, "2"), budgetMs: 5000);
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 2000, $"the second write waited {sw.ElapsedMilliseconds}ms for the gate instead of queuing");
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
            Assert.Equal(new[] { "1", "2" }, log.ToArray());
        }

        /// <summary>
        /// A write whose name went away while it waited does not run; its WhenGone does instead.
        /// </summary>
        [Fact]
        public async Task A_write_for_a_name_that_is_gone_runs_its_fallback_instead()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain");
            var log = new List<string>();
            bool fallback = false;

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                chain.RunOrQueue(Write("A", "k-a", log, "a", whenGone: () => fallback = true), budgetMs: 50);
                host.Live["A"] = false;
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
            Assert.Empty(log);
            Assert.True(fallback);
        }

        /// <summary>
        /// A disconnect that lands while the deferred write runs (its offline write does not take the
        /// gate) is re-applied after the write: otherwise the write's "online" would win.
        /// </summary>
        [Fact]
        public async Task A_name_that_goes_away_during_the_write_is_reported_gone_afterwards()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain");

            // The write itself is where the disconnect lands.
            Func<bool> write = () => { host.Live["A"] = false; return true; };

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                chain.RunOrQueue(new GatedWrite("A", "k-a", () => write(), write, WhenGone: null), budgetMs: 50);
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
            Assert.Equal(new[] { "A" }, host.Gone.ToArray());
        }

        /// <summary>Queues one write behind a held gate, releases, and waits for the chain to drain.</summary>
        private static async Task RunDeferredAsync(DeferredGatedWriteChain chain, params GatedWrite[] writes)
        {
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                foreach (var w in writes)
                {
                    Assert.NotEqual(GatedWriteOutcome.Inline, chain.RunOrQueue(w, budgetMs: 50));
                }
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
        }

        /// <summary>
        /// A queued write that throws or reports failure is retried, with a Warning per failure, instead
        /// of being lost (Adversary, pipeline run 1). Here: throw, then false, then success.
        /// </summary>
        [Fact]
        public async Task A_failing_deferred_write_is_retried_until_it_lands()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain", retryBackoffMs: 0);
            int attempts = 0;
            Func<bool> flaky = () =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("database is locked");
                return attempts >= 3;
            };

            await RunDeferredAsync(chain, new GatedWrite("A", "k-a", () => { }, flaky, WhenGone: null));

            Assert.Equal(3, attempts);
            Assert.Equal(2, host.Warnings.Count(w => w.Contains("attempt", StringComparison.Ordinal)));
            Assert.DoesNotContain(host.Warnings, w => w.Contains("GIVEN UP", StringComparison.Ordinal));
            Assert.Contains(host.Info, m => m.Contains("deferred write completed", StringComparison.Ordinal));
        }

        /// <summary>
        /// Retry is bounded: a write that never lands is tried <see cref="DeferredGatedWriteChain.MaxDeferredAttempts"/>
        /// times, the give-up is logged at Warning, and the writes queued behind it still run.
        /// </summary>
        [Fact]
        public async Task A_write_that_never_lands_is_given_up_after_the_bound_and_the_queue_moves_on()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            host.Live["B"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain", retryBackoffMs: 0);
            int attempts = 0;
            var log = new List<string>();

            await RunDeferredAsync(
                chain,
                new GatedWrite("A", "k-a", () => { }, () => { attempts++; return false; }, WhenGone: null),
                Write("B", "k-b", log, "b"));

            Assert.Equal(DeferredGatedWriteChain.MaxDeferredAttempts, attempts);
            Assert.Contains(host.Warnings, w => w.Contains("GIVEN UP", StringComparison.Ordinal));
            Assert.Equal(new[] { "b" }, log.ToArray());
        }

        /// <summary>
        /// A deferred write can land its "online" half and then fail (the activity write throws). If a
        /// disconnect raced it, the name must still end offline: the post-write liveness re-check runs
        /// whatever the write returned (pipeline run 2, Debugger LOW). Before, a failure returned first,
        /// the retry saw the name gone and only skipped, and the profile stayed online for good.
        /// </summary>
        [Fact]
        public async Task A_write_that_fails_after_its_online_half_still_honours_a_racing_disconnect()
        {
            var host = new StubHost();
            host.Live["A"] = true;
            var chain = new DeferredGatedWriteChain(host, "Test.Chain", retryBackoffMs: 0);
            Func<bool> onlineThenThrow = () =>
            {
                host.Live["A"] = false; // the disconnect lands while the write runs
                throw new InvalidOperationException("activity write: database is locked");
            };

            await RunDeferredAsync(chain, new GatedWrite("A", "k-a", () => { }, onlineThenThrow, WhenGone: null));

            Assert.Contains("A", host.Gone);
        }

        /// <summary>
        /// A budgeted caller that defers on timeout (the chain) is not logged as "proceeding UNGATED",
        /// which would be false for it; a plain caller still is (Adversary, pipeline run 2).
        /// </summary>
        [Fact]
        public async Task A_deferring_caller_is_not_logged_as_proceeding_ungated()
        {
            var lines = new ConcurrentQueue<(DebugLogLevel Level, string Message)>();
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                SqliteWriteGate.LogObserverForTests = (level, message) => lines.Enqueue((level, message));
                SqliteWriteGate.EnterWrite("Test.Defers", null, 50, deferOnTimeout: true).Dispose();
                SqliteWriteGate.EnterWrite("Test.Plain", null, 50).Dispose();
            }
            finally
            {
                SqliteWriteGate.LogObserverForTests = null;
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            var defers = lines.Where(l => l.Message.Contains("Test.Defers", StringComparison.Ordinal)).ToList();
            var plain = lines.Where(l => l.Message.Contains("Test.Plain", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(defers);
            Assert.DoesNotContain(defers, l => l.Level == DebugLogLevel.Warning || l.Message.Contains("UNGATED", StringComparison.Ordinal));
            Assert.Contains(plain, l => l.Level == DebugLogLevel.Warning && l.Message.Contains("UNGATED", StringComparison.Ordinal));
        }
    }
}
