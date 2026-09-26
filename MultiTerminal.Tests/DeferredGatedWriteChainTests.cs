using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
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

            public bool IsNameLive(string name) => Live.TryGetValue(name, out var live) && live;

            public void OnNameGoneAfterWrite(string name) => Gone.Enqueue(name);

            public void LogInfo(string message) => Info.Enqueue(message);

            public void LogWarning(string message)
            {
            }

            public void LogError(string message)
            {
            }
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
            return new GatedWrite(name, key, run, run, whenGone);
        }

        /// <summary>
        /// Coalescing bounds the queue by key: re-queuing the same key replaces the earlier write and
        /// moves it to the back, so it runs once, after writes queued in between.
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
                chain.Run(Write("A", "k-a", log, "a1"), budgetMs: 50);
                chain.Run(Write("B", "k-b", log, "b"), budgetMs: 50);
                chain.Run(Write("A", "k-a", log, "a2"), budgetMs: 50);
                chain.Run(Write("A", "k-a", log, "a3"), budgetMs: 50);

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
                chain.Run(Write("A", "k-1", log, "1"), budgetMs: 50);

                var sw = Stopwatch.StartNew();
                chain.Run(Write("A", "k-2", log, "2"), budgetMs: 5000);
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
                chain.Run(Write("A", "k-a", log, "a", whenGone: () => fallback = true), budgetMs: 50);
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
            Action write = () => host.Live["A"] = false;

            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = HoldGate(held, release.Task);
            try
            {
                Assert.True(await CompletesAsync(held.Task));
                chain.Run(new GatedWrite("A", "k-a", write, write, WhenGone: null), budgetMs: 50);
            }
            finally
            {
                release.TrySetResult(true);
                await CompletesAsync(holder);
            }

            Assert.True(await CompletesAsync(chain.WhenIdle), "chain never drained");
            Assert.Equal(new[] { "A" }, host.Gone.ToArray());
        }
    }
}
