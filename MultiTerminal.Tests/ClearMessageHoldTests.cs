using System;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Ticket f7b472c9: when MT holds its own messages to a pane whose agent /clear is on the way. Pins the
    /// hold's timing only; MainForm's wiring (Begin at the request, ClearTyped just before typing, the replaying
    /// flush loop) and TerminalControl's (ClearRan, Typed) are checked live.
    /// </summary>
    public class ClearMessageHoldTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 11, 29, 16, 31, 0, DateTimeKind.Utc);

        [Fact]
        public void Nothing_is_held_without_a_request()
        {
            var hold = new ClearMessageHold();
            Assert.False(hold.IsHolding(T0));

            hold.ClearTyped(T0);
            hold.ClearRan(T0); // an Owner-typed /clear: no hold to shorten or start
            hold.Typed(T0, TimeSpan.FromSeconds(5));
            Assert.False(hold.IsHolding(T0.AddSeconds(1)));
        }

        /// <summary>
        /// The Owen case: requested at 16:31:00, a message 16 s later is held while the agent's turn runs on.
        /// Falsified: making Begin a no-op turns the second assertion red.
        /// </summary>
        [Fact]
        public void A_request_holds_until_the_clear_has_run_and_its_prompt_is_typed()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            Assert.True(hold.IsHolding(T0.AddSeconds(16)));

            hold.ClearTyped(T0.AddSeconds(20));
            hold.ClearRan(T0.AddSeconds(21));
            hold.Typed(T0.AddSeconds(23), TimeSpan.FromSeconds(9)); // a 450-char prompt at 20 ms a character

            Assert.True(hold.IsHolding(T0.AddSeconds(34)), "released before the post-clear prompt and its Enter were in");
            Assert.False(hold.IsHolding(T0.AddSeconds(23 + 9 + 3)));
        }

        /// <summary>
        /// Debugger review: a clear that runs while this request still waits for the agent's turn (the Owner's own
        /// /clear, a late hook) is not this request's and must not cut the hold to PromptWait. Falsified: removing
        /// the !_typed check in ClearRan turns the assertion red.
        /// </summary>
        [Fact]
        public void A_clear_that_ran_before_this_request_was_typed_does_not_shorten_the_hold()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            hold.ClearRan(T0.AddSeconds(5));
            hold.Typed(T0.AddSeconds(6), TimeSpan.Zero);

            Assert.True(hold.IsHolding(T0.AddSeconds(5 + ClearMessageHold.PromptWait.TotalSeconds + 1)));
        }

        [Fact]
        public void A_clear_whose_hook_never_reports_holds_for_ClearWait_only()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            hold.ClearTyped(T0.AddSeconds(5));

            Assert.True(hold.IsHolding(T0.AddSeconds(5 + ClearMessageHold.ClearWait.TotalSeconds - 1)));
            Assert.False(hold.IsHolding(T0.AddSeconds(5 + ClearMessageHold.ClearWait.TotalSeconds)));
        }

        /// <summary>
        /// Debugger review: two clear_my_context calls in a row; the first gives up (superseded or not typed) and must
        /// not end the second's hold. Falsified: dropping the generation check in Release turns the assertion red.
        /// </summary>
        [Fact]
        public void An_older_request_cannot_release_a_newer_ones_hold()
        {
            var hold = new ClearMessageHold();
            int first = hold.Begin(T0);
            int second = hold.Begin(T0.AddSeconds(2));

            Assert.False(hold.IsCurrent(first));
            Assert.True(hold.IsCurrent(second));

            hold.Release(first);
            Assert.True(hold.IsHolding(T0.AddSeconds(10)));

            hold.Release(second);
            Assert.False(hold.IsHolding(T0.AddSeconds(10)));
        }

        [Fact]
        public void A_clear_that_is_never_typed_holds_at_most_MaxHold()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            Assert.True(hold.IsHolding(T0 + ClearMessageHold.MaxHold - TimeSpan.FromSeconds(1)));
            Assert.False(hold.IsHolding(T0 + ClearMessageHold.MaxHold));
        }
    }
}
