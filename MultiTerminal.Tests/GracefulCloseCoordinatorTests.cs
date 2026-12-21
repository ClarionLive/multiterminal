using System;
using System.Diagnostics;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// The wait behind close_helper(graceful:true) (task 7d977b9f). The timeouts here are short but every fact
    /// asserts WHICH outcome ended the wait, so a wait that simply ran out cannot pass a fact about an
    /// acknowledgement or a turn end.
    /// </summary>
    public sealed class GracefulCloseCoordinatorTests
    {
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

        [Fact]
        public async Task An_acknowledgement_ends_the_wait_before_the_timeout()
        {
            var c = new GracefulCloseCoordinator();
            Assert.True(c.TryBegin("D1"));
            var clock = Stopwatch.StartNew();

            var wait = c.WaitAsync("D1", () => false, TimeSpan.FromSeconds(10), Poll);
            await Task.Delay(100);
            Assert.True(c.Acknowledge("D1"));

            Assert.Equal(GracefulCloseOutcome.Acknowledged, await wait);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "the acknowledgement must end the wait, not the timeout");
        }

        [Fact]
        public async Task A_turn_end_ends_the_wait_when_nobody_acknowledges()
        {
            var c = new GracefulCloseCoordinator();
            c.TryBegin("D1");
            bool ended = false;

            var wait = c.WaitAsync("D1", () => ended, TimeSpan.FromSeconds(10), Poll);
            await Task.Delay(100);
            ended = true;

            Assert.Equal(GracefulCloseOutcome.TurnEnded, await wait);
        }

        [Fact]
        public async Task With_neither_signal_the_wait_times_out()
        {
            var c = new GracefulCloseCoordinator();
            c.TryBegin("D1");
            var clock = Stopwatch.StartNew();

            Assert.Equal(GracefulCloseOutcome.TimedOut, await c.WaitAsync("D1", () => false, TimeSpan.FromMilliseconds(200), Poll));
            Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(190), "a timeout must not fire early");
        }

        [Fact]
        public async Task An_acknowledgement_for_another_pane_does_not_end_this_wait()
        {
            var c = new GracefulCloseCoordinator();
            c.TryBegin("D1");
            c.TryBegin("D2");

            var wait = c.WaitAsync("D1", () => false, TimeSpan.FromMilliseconds(300), Poll);
            Assert.True(c.Acknowledge("D2"));

            Assert.Equal(GracefulCloseOutcome.TimedOut, await wait);
        }

        [Fact]
        public void A_second_graceful_close_of_the_same_pane_is_refused_until_the_first_ends()
        {
            var c = new GracefulCloseCoordinator();

            Assert.True(c.TryBegin("D1"));
            Assert.False(c.TryBegin("D1"));
            c.End("D1");
            Assert.True(c.TryBegin("D1"));
        }

        [Fact]
        public void Acknowledging_with_no_close_pending_says_so()
        {
            var c = new GracefulCloseCoordinator();

            Assert.False(c.Acknowledge("D1"));
        }

        [Fact]
        public async Task A_throwing_turn_end_probe_does_not_fail_the_close()
        {
            var c = new GracefulCloseCoordinator();
            c.TryBegin("D1");

            Assert.Equal(
                GracefulCloseOutcome.TimedOut,
                await c.WaitAsync("D1", () => throw new InvalidOperationException("db busy"), TimeSpan.FromMilliseconds(100), Poll));
        }
    }
}
