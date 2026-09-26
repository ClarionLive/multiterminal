using System;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The code-graph pass hands the write gate to a waiting writer between chunks (task cd0c3383
    /// item 2).
    ///
    /// <para>The gate's semaphore is not FIFO: a thread that releases and re-acquires at once usually
    /// beats a waiter that was just woken. <see cref="SqliteWriteGate.YieldToWaiters"/> waits until the
    /// permit is actually taken. The handover fact below runs several rounds because the broken case is
    /// a race: one round could go the waiter's way by luck, so the fact needs the chunker to re-win at
    /// least once. With the yield in place every round is deterministic.</para>
    /// </summary>
    [Collection(WriteGateSerialCollection.Name)]
    public sealed class WriteGateChunkYieldTests
    {
        private static readonly TimeSpan Generous = TimeSpan.FromSeconds(20);

        private static async Task<bool> CompletesAsync(Task task)
            => await Task.WhenAny(task, Task.Delay(Generous)).ConfigureAwait(false) == task;

        [Fact]
        public async Task A_waiting_writer_is_admitted_before_the_next_chunk()
        {
            const int Rounds = 5;
            long sequence = 0;

            for (int round = 0; round < Rounds; round++)
            {
                long competitorAdmittedAt = 0;
                long nextChunkAt = 0;
                var inFirstChunk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                // Shaped like ChunkedWritePass: chunk, release, yield, next chunk at once.
                var chunker = Task.Run(() =>
                {
                    var firstChunk = SqliteWriteGate.EnterWrite("Test.Chunk1");
                    try
                    {
                        inFirstChunk.TrySetResult(SqliteWriteGate.IsHeldByCurrentThread);
                        SpinWait.SpinUntil(() => SqliteWriteGate.HasWaiters, 10000);
                    }
                    finally
                    {
                        firstChunk.Dispose();
                    }

                    SqliteWriteGate.YieldToWaiters(2000);

                    using (SqliteWriteGate.EnterWrite("Test.Chunk2"))
                    {
                        Interlocked.Exchange(ref nextChunkAt, Interlocked.Increment(ref sequence));
                    }
                });

                Assert.True(await CompletesAsync(inFirstChunk.Task), "chunker never entered its first chunk");
                Assert.True(await inFirstChunk.Task, "chunker fell through instead of holding the gate");

                var competitor = Task.Run(() =>
                {
                    using (SqliteWriteGate.EnterWrite("Test.Competitor", detail: null, timeoutMs: 10000))
                    {
                        Interlocked.Exchange(ref competitorAdmittedAt, Interlocked.Increment(ref sequence));
                        Thread.Sleep(50);
                    }
                });

                Assert.True(await CompletesAsync(chunker), "chunker did not finish");
                Assert.True(await CompletesAsync(competitor), "competitor did not finish");

                Assert.True(competitorAdmittedAt > 0 && nextChunkAt > 0, "a writer never recorded its admission");
                Assert.True(
                    competitorAdmittedAt < nextChunkAt,
                    $"round {round}: the chunker re-took the gate (#{nextChunkAt}) ahead of the waiting writer (#{competitorAdmittedAt})");
            }
        }

        /// <summary>
        /// With nobody waiting the yield returns at once, so an uncontended reindex pays nothing per chunk.
        /// </summary>
        [Fact]
        public void Yield_with_nobody_waiting_returns_at_once()
        {
            var sw = Stopwatch.StartNew();
            bool handedOver = SqliteWriteGate.YieldToWaiters(5000);
            sw.Stop();

            Assert.False(handedOver);
            Assert.True(sw.ElapsedMilliseconds < 1000, $"yield with no waiter took {sw.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>
    /// The startup staleness sweep waits <c>MULTITERMINAL_CODEGRAPH_STARTUP_DELAY_MS</c>; a real edit
    /// does not (task cd0c3383 item 2). Reads the watcher's pending state through test seams rather than
    /// timing the file system, so nothing here depends on how fast a FileSystemWatcher or a timer fires.
    /// </summary>
    [Collection(WriteGateSerialCollection.Name)]
    public sealed class CodeGraphWatcherStartupDelayTests : IDisposable
    {
        private const string DelayVar = "MULTITERMINAL_CODEGRAPH_STARTUP_DELAY_MS";

        private readonly string _dbPath;
        private readonly string _projectDir;
        private readonly ProjectDatabase _projectDb;
        private readonly ProjectService _projects;
        private readonly CodeGraphDatabase _cgDb;
        private readonly CodeGraphIndexCoordinator _coordinator;
        private readonly CodeGraphQuery _query;

        public CodeGraphWatcherStartupDelayTests()
        {
            var stamp = Guid.NewGuid().ToString("N");
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_cgdelay_{stamp}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);

            _projectDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"mt_cgdelay_proj_{stamp}"));
            Directory.CreateDirectory(_projectDir);
            File.WriteAllText(Path.Combine(_projectDir, "Proj.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(_projectDir, "A.cs"), "class A { }");

            _projectDb = new ProjectDatabase();
            _projectDb.SaveRichProject(MultiTerminal.Models.Project.Create("CgDelayProj", _projectDir));
            _projects = new ProjectService(_projectDb);
            _cgDb = new CodeGraphDatabase();
            _query = new CodeGraphQuery(_cgDb);
            _coordinator = new CodeGraphIndexCoordinator(_cgDb, _query);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(DelayVar, null);
            _coordinator.Dispose();
            _cgDb.Dispose();
            _projects.Dispose();
            _projectDb.Dispose();
            SQLiteConnection.ClearAllPools();
            foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                try
                {
                    if (File.Exists(f)) File.Delete(f);
                }
                catch (IOException)
                {
                    // A pooled handle can outlive the dispose for a moment; a leftover temp file is harmless.
                }
            }

            try
            {
                Directory.Delete(_projectDir, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }

            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            GC.SuppressFinalize(this);
        }

        private CodeGraphWatcher NewWatcher(string delayMs)
        {
            Environment.SetEnvironmentVariable(DelayVar, delayMs);
            return new CodeGraphWatcher(_projects, _cgDb, _query, _coordinator);
        }

        [Fact]
        public void Startup_sweep_waits_for_the_delay_but_a_real_edit_does_not()
        {
            using var watcher = NewWatcher("3600000");
            watcher.Start();

            // The sweep is scheduled, not queued: nothing is pending for the root yet.
            Assert.Contains(_projectDir, watcher.StartupSweepRootsForTests, StringComparer.OrdinalIgnoreCase);
            Assert.Null(watcher.PendingBootstrapForTests(_projectDir));

            // A real edit during the delay is queued as a real edit, on its own debounce.
            watcher.RaiseEditForTests(_projectDir, Path.Combine(_projectDir, "A.cs"));
            Assert.False(watcher.PendingBootstrapForTests(_projectDir));

            // When the sweep fires it does not downgrade that edit to skip-if-fresh bootstrap work.
            watcher.FireStartupSweepForTests();
            Assert.Empty(watcher.StartupSweepRootsForTests);
            Assert.False(watcher.PendingBootstrapForTests(_projectDir));
        }

        [Fact]
        public void Zero_delay_queues_the_sweep_at_start_as_before()
        {
            using var watcher = NewWatcher("0");
            watcher.Start();

            // Checked immediately: the shared timer is armed for StartupSweepDelayMs (2s) and would
            // snapshot-and-clear the pending set when it fires.
            Assert.Empty(watcher.StartupSweepRootsForTests);
            Assert.True(watcher.PendingBootstrapForTests(_projectDir));
        }
    }
}
