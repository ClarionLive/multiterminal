using System;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Ticket f7b472c9: when MT holds its own messages to a pane whose agent /clear is on the way. Pins the
    /// hold's timing only; MainForm's wiring (Begin at the request, ClearTyped after typing, the flush loop)
    /// and TerminalControl's (ClearRan, Typed) are checked live.
    /// </summary>
    public class ClearMessageHoldTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 11, 29, 16, 31, 0, DateTimeKind.Utc);

        [Fact]
        public void Nothing_is_held_without_a_request()
        {
            var hold = new ClearMessageHold();
            Assert.False(hold.IsHolding(T0));

            hold.ClearRan(T0); // an Owner-typed /clear: no hold to shorten or start
            hold.Typed(T0, TimeSpan.FromSeconds(5));
            hold.ClearTyped(T0);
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
        /// The clear is instant, so its hook can report before MainForm notes that it typed the /clear; that late
        /// note must not stretch the hold back to 30 s. Falsified: removing the _ran check in ClearTyped turns the
        /// last assertion red.
        /// </summary>
        [Fact]
        public void A_late_typed_note_does_not_lengthen_a_hold_the_clear_already_shortened()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            hold.ClearRan(T0.AddSeconds(10));
            hold.ClearTyped(T0.AddSeconds(10.2));

            Assert.False(hold.IsHolding(T0.AddSeconds(10 + ClearMessageHold.PromptWait.TotalSeconds)));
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

        [Fact]
        public void A_clear_that_is_never_typed_holds_at_most_MaxHold_and_Release_ends_it_at_once()
        {
            var hold = new ClearMessageHold();
            hold.Begin(T0);
            Assert.True(hold.IsHolding(T0 + ClearMessageHold.MaxHold - TimeSpan.FromSeconds(1)));
            Assert.False(hold.IsHolding(T0 + ClearMessageHold.MaxHold));

            hold.Begin(T0);
            hold.Release();
            Assert.False(hold.IsHolding(T0.AddSeconds(1)));
        }
    }
}
