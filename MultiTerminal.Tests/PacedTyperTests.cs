using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MultiTerminal.Terminal;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Ticket f7b472c9: MT types into a pane from C# (<see cref="PacedTyper"/>), not with the page's per-character
    /// timers, which Chromium throttled in hidden panes. These pin the typing itself; that the renderer routes
    /// TypeInputViaXterm through it is checked live (a post-clear prompt into a background tab arrives at once).
    /// </summary>
    public class PacedTyperTests
    {
        private static string Text(IEnumerable<byte[]> sent) => string.Concat(sent.Select(b => Encoding.UTF8.GetString(b)));

        [Fact]
        public async Task Types_each_character_with_a_delay_between_and_one_after()
        {
            var sent = new List<byte[]>();
            var delays = new List<int>();
            var typer = new PacedTyper(sent.Add, ms => { delays.Add(ms); return Task.CompletedTask; });

            await typer.TypeAsync("ab\r", 20);

            Assert.Equal(new[] { "a", "b", "\r" }, sent.Select(b => Encoding.UTF8.GetString(b)));
            Assert.Equal(new[] { 20, 20, 20 }, delays);
        }

        /// <summary>
        /// An emoji or a combining sequence goes as one send: split, its halves are not valid UTF-8 on their own.
        /// </summary>
        [Fact]
        public async Task A_text_element_is_never_split()
        {
            var sent = new List<byte[]>();
            var typer = new PacedTyper(sent.Add, _ => Task.CompletedTask);

            await typer.TypeAsync("a🎵é", 0);

            Assert.Equal(new[] { "a", "🎵", "é" }, sent.Select(b => Encoding.UTF8.GetString(b)));
        }

        /// <summary>
        /// CR LF is one text element; sent as one write it looks like a paste, so it goes as CR then LF (code
        /// review). Falsified: dropping the split sends "\r\n" in one piece.
        /// </summary>
        [Fact]
        public async Task CR_LF_is_sent_as_two_characters()
        {
            var sent = new List<byte[]>();
            var typer = new PacedTyper(sent.Add, _ => Task.CompletedTask);

            await typer.TypeAsync("a\r\n", 0);

            Assert.Equal(new[] { "a", "\r", "\n" }, sent.Select(b => Encoding.UTF8.GetString(b)));
        }

        /// <summary>
        /// Two jobs started together type one after the other, never interleaved (task 7806024f: interleaving made
        /// two garbled submissions). The delay yields on every character, so without the gate the two would mix.
        /// Falsified: removing the gate in TypeAsync turns the assertion red ("interleaved: 1A2345BCDE").
        /// </summary>
        [Fact]
        public async Task Two_jobs_never_interleave()
        {
            var sent = new List<byte[]>();
            var typer = new PacedTyper(b => { lock (sent) sent.Add(b); }, async _ => await Task.Yield());

            await Task.WhenAll(typer.TypeAsync("12345", 1), typer.TypeAsync("ABCDE", 1));

            string all = Text(sent);
            Assert.True(all == "12345ABCDE" || all == "ABCDE12345", $"interleaved: {all}");
        }

        [Fact]
        public async Task A_pane_that_goes_away_stops_the_job_and_a_failure_does_not_wedge_the_next()
        {
            var sent = new List<byte[]>();
            bool gone = false;
            string logged = null;
            var typer = new PacedTyper(
                b =>
                {
                    if (Encoding.UTF8.GetString(b) == "x") throw new InvalidOperationException("boom");
                    sent.Add(b);
                },
                _ => Task.CompletedTask,
                () => gone,
                msg => logged = msg);

            await typer.TypeAsync("axb", 0);  // fails at "x"
            Assert.Contains("boom", logged);
            await typer.TypeAsync("cd", 0);   // the gate was released
            gone = true;
            await typer.TypeAsync("ef", 0);   // stops at once

            Assert.Equal("acd", Text(sent));
        }
    }
}
