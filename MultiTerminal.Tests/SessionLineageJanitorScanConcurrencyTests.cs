using System;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.API.Controllers;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// register_session's two janitor scans (pending merges, stranded dirs) run at the same time
    /// (task cd0c3383 item 3), through <see cref="SessionLineageController.RunConcurrentlyAsync"/>.
    ///
    /// <para>Structural, not timed: each operation records that it started and then waits for the OTHER
    /// to have started. Run concurrently, both see each other. Run one after the other, the first waits
    /// out its bound and reports that it never saw the second. The wait is in the operation's
    /// SYNCHRONOUS prologue on purpose, because that is the case plain "call both, then await both"
    /// gets wrong: an async method runs synchronously to its first await, so the second call would not
    /// even begin until the first one's prologue finished. Both shapes were run against this fact and
    /// both went red.</para>
    ///
    /// <para>What this does NOT pin: that <c>BuildJanitorFindingsAsync</c> calls the helper. That link
    /// is by reading the controller; the scans' collaborators are concrete classes with no seam.</para>
    /// </summary>
    public class SessionLineageJanitorScanConcurrencyTests
    {
        private const int RendezvousMs = 10000;

        private static Func<Task<bool>> SawTheOther(TaskCompletionSource<bool> mine, TaskCompletionSource<bool> other)
            => () =>
            {
                mine.TrySetResult(true);
                bool saw = SpinWait.SpinUntil(() => other.Task.IsCompleted, RendezvousMs);
                return Task.FromResult(saw);
            };

        [Fact]
        public async Task Both_scans_are_running_before_either_finishes()
        {
            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var run = SessionLineageController.RunConcurrentlyAsync(
                SawTheOther(firstStarted, secondStarted),
                SawTheOther(secondStarted, firstStarted));

            // Bounded: a regression must fail, never hang the suite.
            Assert.True(await Task.WhenAny(run, Task.Delay(RendezvousMs * 4)) == run, "the scans never finished");

            var (first, second) = await run;
            Assert.True(first, "the pending-merge scan never saw the stranded scan start: they ran one after the other");
            Assert.True(second, "the stranded scan never saw the pending-merge scan start");
        }

        [Fact]
        public async Task A_scan_that_throws_still_fails_the_pair()
        {
            // BuildJanitorFindingsAsync relies on this to fall into its catch and report "unavailable".
            await Assert.ThrowsAsync<InvalidOperationException>(() => SessionLineageController.RunConcurrentlyAsync<int, int>(
                () => throw new InvalidOperationException("merge scan failed"),
                () => Task.FromResult(1)));
        }
    }
}
