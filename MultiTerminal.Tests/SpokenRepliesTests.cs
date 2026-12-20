// The fakes hold test-only signals that live as long as one test.
#pragma warning disable CA1001, CA2000, CA2213
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.API.Gateway;
using MultiTerminal.Controls;
using MultiTerminal.Services;
using MultiTerminal.Services.Speech;

namespace MultiTerminal.Tests
{
    /// <summary>Spoken replies (ticket 733eeaf4). The voice and the speakers are faked: nothing is downloaded or played.</summary>
    public sealed class SpokenRepliesTests : IDisposable
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
        private readonly string _folder = Directory.CreateTempSubdirectory("mt-speech-").FullName;

        public void Dispose() => Directory.Delete(_folder, recursive: true);

        // ── What is said ──────────────────────────────────────────────────────────

        private static string Said(string reply) => string.Join(" | ", SpokenReplyText.Sentences(reply));

        [Theory]
        [InlineData("The build is **ready**. All tests pass.", "The build is ready. | All tests pass.")]
        [InlineData("# Heading\n\nIt works", "It works.")]
        [InlineData("Done.\n\n```\ncode here. More code?\n```\n\nShall I go on?", "Done. | Shall I go on?")]
        [InlineData("Results:\n\n| a | b |\n|---|---|\n| One. | Two? |\n\nBoth pass.", "Both pass.")]
        [InlineData("See [the docs](https://example.com/a?b=c) first.", "See the docs first.")]
        [InlineData("Run `git push` now. Then open `Foo.Bar(x)` again.", "Run git push now. | Then open some code again.")]
        [InlineData("Fixed in 8c75b5f at H:\\Dev\\x.cs today.", "Fixed in a commit at a file today.")]
        [InlineData("See `MainForm.cs` (`8c75b5f`) or https://example.com/x for more.", "See a file (a commit) or a link for more.")]
        [InlineData("It can't and/or won't.", "It can't and/or won't.")]
        [InlineData("- First item.\n- Second item.", "First item. | Second item.")]
        [InlineData("It\u2019s done \u2705 \u2014 really.", "It's done, really.")]
        [InlineData("It took 1.5 s, e.g. twice.", "It took 1.5 s, e.g. twice.")]
        public void Speaks_the_words_and_leaves_out_the_rest(string reply, string expected) => Assert.Equal(expected, Said(reply));

        [Theory]
        [InlineData(null)]
        [InlineData("  \n ")]
        [InlineData("```\nonly code\n```")]
        [InlineData("```\nnever closed")]
        [InlineData("| only | a table |")]
        [InlineData("\u2705 12")]
        public void Says_nothing_when_there_is_nothing_to_say(string reply) => Assert.Empty(SpokenReplyText.Sentences(reply));

        [Fact]
        public void A_long_reply_is_its_opening_and_its_last_question()
        {
            string middle = string.Concat(Enumerable.Range(1, 40).Select(i => $"This is filler sentence number {i}. "));
            var said = SpokenReplyText.Sentences("The fix works. " + middle + "\n\nIs this one skipped? Yes.\n\nShall I merge it?\n\nNothing else is open.");
            Assert.Equal("The fix works.", said[0]);
            Assert.Equal("Shall I merge it?", said[^1]);
            Assert.DoesNotContain("Is this one skipped?", said);
            Assert.True(said.Sum(s => s.Length) <= SpokenReplyText.OpeningChars + SpokenReplyText.SentenceChars + 1);
        }

        [Theory]
        [InlineData("3 tests still fail.", true)]
        [InlineData("The second build didn't finish.", true)]
        [InlineData("I could not reach the server.", true)]
        [InlineData("Everything else is green.", false)]
        public void A_later_problem_is_never_left_out(string sentence, bool spoken)
        {
            string filler = string.Concat(Enumerable.Repeat("This sentence is only here to fill the space. ", 8));
            var said = SpokenReplyText.Sentences("Done. " + filler + "\n\n" + sentence + "\n\nShall I go on?");
            Assert.Equal(spoken, said.Contains(sentence));
            Assert.Equal("Shall I go on?", said[^1]);
        }

        [Theory]
        [InlineData("Alice", "Alice here.")]
        [InlineData(" Quinn-2 ", "Quinn 2 here.")]
        [InlineData("code_reviewer", "code reviewer here.")]
        [InlineData(null, null)]
        [InlineData("  ", null)]
        [InlineData("<b>x</b>", null)]
        [InlineData("12", null)]
        public void Says_the_agents_name_first(string agent, string first)
        {
            var said = SpokenReplyText.WithName(new[] { "Done." }, agent);
            Assert.Equal(first == null ? new[] { "Done." } : new[] { first, "Done." }, said);
            Assert.Empty(SpokenReplyText.WithName(Array.Empty<string>(), "Alice"));
        }

        [Fact]
        public void Saying_the_name_is_on_unless_turned_off()
        {
            var settings = new SettingsService(_folder);
            Assert.True(settings.GetSpeechSayName());
            settings.SetSpeechSayName(false);
            Assert.False(new SettingsService(_folder).GetSpeechSayName());
            settings.Set("SpeechSayName", "garbage");
            Assert.True(settings.GetSpeechSayName());
        }

        [Fact]
        public void A_huge_or_endless_reply_stays_short()
        {
            Assert.True(Assert.Single(SpokenReplyText.Sentences(string.Join(' ', Enumerable.Repeat("word", 200_000)))).Length <= SpokenReplyText.SentenceChars + 1);
            foreach (string hostile in new[] { new string('[', 100_000), new string('`', 100_000), string.Concat(Enumerable.Repeat("a/", 50_000)), new string('a', 100_000) })
                Assert.True(SpokenReplyText.Sentences(hostile).Sum(s => s.Length) <= 3 * SpokenReplyText.SentenceChars + 3);
        }

        // ── Who speaks, and when it stops ─────────────────────────────────────────

        private sealed class FakeEngine : ISpeechEngine
        {
            public readonly ConcurrentQueue<string> Made = new();
            public readonly SemaphoreSlim Unloaded = new(0);
            public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Func<string, bool> Fails = _ => false;
            private int _inside;

            public int SampleRate => 24_000;

            public float[] Synthesize(string sentence, string voice, float speed, CancellationToken cancellationToken)
            {
                Assert.Equal(1, Interlocked.Increment(ref _inside));
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Fails(sentence)) throw new SpeechException("no voice");
                    Made.Enqueue($"{voice}@{speed}:{sentence}");
                    return new[] { (float)int.Parse(sentence, System.Globalization.CultureInfo.InvariantCulture) };
                }
                finally
                {
                    Interlocked.Decrement(ref _inside);
                }
            }

            public void Unload() => Unloaded.Release();

            public void Dispose() => Disposed.TrySetResult();
        }

        /// <summary>Each clip plays until the test ends it or it is stopped.</summary>
        private sealed class FakePlayer : ISpeechPlayer
        {
            public readonly BlockingCollection<Clip> Started = new();

            public async Task PlayAsync(float[] samples, int sampleRate, CancellationToken cancellationToken)
            {
                var clip = new Clip((int)samples[0]);
                Started.Add(clip, CancellationToken.None);
                using (cancellationToken.Register(() => clip.Stopped.TrySetResult()))
                    await Task.WhenAny(clip.Ended.Task, clip.Stopped.Task);
                cancellationToken.ThrowIfCancellationRequested();
            }

            public Clip Next()
            {
                Assert.True(Started.TryTake(out var clip, Limit), "nothing was played");
                return clip;
            }
        }

        private sealed record Clip(int Id)
        {
            public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly FakeEngine _engine = new();
        private readonly FakePlayer _player = new();
        private readonly BlockingCollection<string> _errors = new();

        private SpeechService Service(TimeSpan? idle = null)
        {
            var speech = new SpeechService(_engine, _player, () => ("v", 1f), idle);
            speech.Failed += (terminal, problem) => _errors.Add(terminal + ": " + problem);
            return speech;
        }

        [Fact]
        public void Terminals_take_turns_in_order()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1", "2" });
            var first = _player.Next();
            speech.Speak("b", new[] { "3" });
            Assert.Equal(1, first.Id);
            first.Ended.SetResult();
            var second = _player.Next();
            Assert.Equal(2, second.Id);
            second.Ended.SetResult();
            Assert.Equal(3, _player.Next().Id);
        }

        [Fact]
        public async Task An_agent_never_cuts_itself_off_its_replies_wait_in_order()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1", "2" });
            var first = _player.Next();
            speech.Speak("a", new[] { "3" });
            speech.Speak("b", new[] { "4" });
            await Task.Delay(200);
            Assert.False(first.Stopped.Task.IsCompleted, "a newer reply from the same agent stopped the one being spoken");
            foreach (int expected in new[] { 2, 3, 4 })
            {
                first.Ended.SetResult();
                first = _player.Next();
                Assert.Equal(expected, first.Id);
            }
        }

        [Fact]
        public async Task An_agent_keeps_at_most_three_replies_waiting_and_stop_drops_them()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1" });
            var playing = _player.Next();
            foreach (string n in new[] { "2", "3", "4", "5" }) speech.Speak("a", new[] { n });
            foreach (int expected in new[] { 3, 4, 5 })
            {
                playing.Ended.SetResult();
                playing = _player.Next();
                Assert.Equal(expected, playing.Id);
            }

            speech.Speak("a", new[] { "6" });
            speech.Stop("a");
            await playing.Stopped.Task.WaitAsync(Limit);
            Assert.False(_player.Started.TryTake(out var late, 300), "a dropped reply played: " + late?.Id);
        }

        [Fact]
        public async Task A_sample_cuts_in_on_its_own_terminal()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1", "2" });
            var old = _player.Next();
            speech.Speak("a", new[] { "3" });
            speech.Speak("a", new[] { "9" }, interrupt: true);
            await old.Stopped.Task.WaitAsync(Limit);
            Assert.Equal(9, _player.Next().Id);
            Assert.False(_player.Started.TryTake(out var late, 300), "the replaced reply still played: " + late?.Id);
        }

        [Fact]
        public async Task Stop_silences_only_that_terminal()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1", "2" });
            var clip = _player.Next();
            speech.Speak("b", new[] { "3" });
            speech.Speak("c", new[] { "4" });
            speech.Stop("c");
            speech.Stop("nobody");
            Assert.False(clip.Stopped.Task.IsCompleted);
            speech.Stop("a");
            await clip.Stopped.Task.WaitAsync(Limit);
            var b = _player.Next();
            Assert.Equal(3, b.Id);
            b.Ended.SetResult();
            speech.Speak("d", new[] { "5" });
            Assert.Equal(5, _player.Next().Id);
        }

        [Fact]
        public void Who_is_speaking_is_reported_once_per_reply_including_when_stopped()
        {
            var events = new BlockingCollection<string>();
            using var speech = Service();
            speech.Started += t => events.Add("start " + t);
            speech.Ended += t => events.Add("end " + t);

            speech.Speak("a", new[] { "1", "2" });
            var first = _player.Next();
            Assert.True(events.TryTake(out var e1, Limit));
            Assert.Equal("start a", e1);
            first.Ended.SetResult();
            _player.Next().Ended.SetResult(); // the second sentence starts nothing new
            Assert.True(events.TryTake(out var e2, Limit));
            Assert.Equal("end a", e2);

            speech.Speak("b", new[] { "3" });
            _player.Next();
            speech.Stop("b");
            Assert.True(events.TryTake(out var e3, Limit));
            Assert.True(events.TryTake(out var e4, Limit));
            Assert.Equal(("start b", "end b"), (e3, e4));

            _engine.Fails = s => s == "4";
            speech.Speak("c", new[] { "4" });
            Assert.True(_errors.TryTake(out _, Limit));
            Assert.False(events.TryTake(out var none, 300), "a reply never heard is not reported: " + none);
        }

        [Fact]
        public void A_failure_is_reported_and_the_next_reply_still_plays()
        {
            _engine.Fails = s => s == "1";
            using var speech = Service();
            speech.Speak("a", new[] { "1" });
            Assert.True(_errors.TryTake(out var error, Limit));
            Assert.Equal("a: no voice", error);
            speech.Speak("a", new[] { "2" });
            Assert.Equal(2, _player.Next().Id);
        }

        [Fact]
        public void Uses_the_saved_voice_unless_one_is_given()
        {
            using var speech = Service();
            speech.Speak("a", new[] { "1" });
            _player.Next().Ended.SetResult();
            speech.Speak("test", new[] { "2" }, ("other", 1.5f));
            _player.Next();
            Assert.Equal(new[] { "v@1:1", $"other@{1.5f}:2" }, _engine.Made);
        }

        [Fact]
        public async Task The_voice_is_freed_when_idle_and_never_while_speaking()
        {
            using var speech = Service(TimeSpan.FromMilliseconds(50));
            speech.Speak("a", new[] { "1" });
            var clip = _player.Next();
            Assert.False(await _engine.Unloaded.WaitAsync(300));
            clip.Ended.SetResult();
            Assert.True(await _engine.Unloaded.WaitAsync(Limit));
        }

        [Fact]
        public async Task Closing_stops_the_speech_then_frees_the_voice()
        {
            var speech = Service();
            speech.Speak("a", new[] { "1", "2" });
            var clip = _player.Next();
            speech.Dispose();
            await clip.Stopped.Task.WaitAsync(Limit);
            await _engine.Disposed.Task.WaitAsync(Limit);
            speech.Speak("a", new[] { "3" });
            Assert.False(_player.Started.TryTake(out _, 200));
        }

        [Fact]
        public async Task Closing_when_silent_frees_the_voice()
        {
            Service().Dispose();
            await _engine.Disposed.Task.WaitAsync(Limit);
        }

        [Theory]
        [InlineData("\u001b[I", true)]
        [InlineData("\u001b[O", true)]
        [InlineData("\u001b[<35;10;5M", true)]
        [InlineData(" ", false)]
        [InlineData("\r", false)]
        [InlineData("\u001b", false)]
        [InlineData("\u001b[A", false)]
        public void Focus_and_mouse_reports_are_not_typing(string sent, bool report) =>
            Assert.Equal(report, TerminalControl.IsTerminalReport(System.Text.Encoding.UTF8.GetBytes(sent)));

        // ── The voice file ────────────────────────────────────────────────────────

        private sealed class FakeServer(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(SpeechModelStore.Url, request.RequestUri.ToString());
                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
            }
        }

        private static readonly byte[] Model = RandomNumberGenerator.GetBytes(200_000);

        private SpeechModelStore Store(byte[] served, HttpStatusCode status = HttpStatusCode.OK) =>
            new(_folder, Model.Length, Convert.ToHexString(SHA256.HashData(Model)), new FakeServer(served, status));

        [Fact]
        public async Task The_right_file_is_kept_and_cannot_be_changed_while_open()
        {
            var store = Store(Model);
            Assert.False(store.IsPresent);
            await store.DownloadAsync(null, CancellationToken.None);
            Assert.True(store.IsPresent);
            using (store.OpenVerified())
            {
                Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(store.FilePath, Model));
                Assert.Equal(Model.Length, File.ReadAllBytes(store.FilePath).Length);
            }

            Assert.Equal(new[] { store.FilePath }, Directory.GetFiles(_folder));
        }

        [Fact]
        public async Task A_wrong_download_is_never_kept()
        {
            var changed = (byte[])Model.Clone();
            changed[^1] ^= 1;
            foreach (byte[] served in new[] { changed, Model[..^1], Model.Append((byte)0).ToArray() })
            {
                await Assert.ThrowsAsync<SpeechException>(() => Store(served).DownloadAsync(null, CancellationToken.None));
                Assert.Empty(Directory.GetFiles(_folder));
            }

            await Assert.ThrowsAsync<SpeechException>(() => Store(Model, HttpStatusCode.NotFound).DownloadAsync(null, CancellationToken.None));
            Assert.Empty(Directory.GetFiles(_folder));
        }

        [Fact]
        public void A_damaged_file_is_refused()
        {
            var store = Store(Model);
            Assert.Throws<SpeechException>(() => store.OpenVerified());
            var changed = (byte[])Model.Clone();
            changed[0] ^= 1;
            File.WriteAllBytes(store.FilePath, changed);
            Assert.True(store.IsPresent);
            Assert.Throws<SpeechException>(() => store.OpenVerified());
        }

        // ── Settings, route, packaging ────────────────────────────────────────────

        [Fact]
        public void Voice_and_speed_survive_a_restart_and_bad_values_read_as_normal()
        {
            var settings = new SettingsService(_folder);
            Assert.Equal((SpeechVoices.Default, 1f), (settings.GetSpeechVoice(), settings.GetSpeechSpeed()));
            settings.SetSpeechVoice("bf_alice");
            settings.SetSpeechSpeed(1.2f);
            var again = new SettingsService(_folder);
            Assert.Equal(("bf_alice", 1.2f), (again.GetSpeechVoice(), again.GetSpeechSpeed()));
            again.Set("SpeechVoice", "..\\..\\evil");
            again.Set("SpeechSpeed", "NaN");
            Assert.Equal((SpeechVoices.Default, 1f), (again.GetSpeechVoice(), again.GetSpeechSpeed()));
            again.Set("SpeechSpeed", "99");
            Assert.Equal(2f, again.GetSpeechSpeed());
        }

        [Fact]
        public void Each_agent_keeps_its_own_voice_and_the_rest_use_the_Settings_voice()
        {
            var settings = new SettingsService(_folder);
            settings.SetSpeechVoice("bf_emma");
            settings.SetSpeechVoiceFor("Frank", "bm_george");
            settings.SetSpeechVoiceFor(" Alice ", "bf_alice");

            var again = new SettingsService(_folder);
            Assert.Equal("bm_george", again.GetSpeechVoiceFor("FRANK"));
            Assert.Equal("bf_alice", again.GetSpeechVoiceFor("Alice"));
            Assert.Equal("bf_emma", again.GetSpeechVoiceFor("Nora"));
            Assert.Equal("bf_emma", again.GetSpeechVoiceFor(null));
            Assert.Null(again.GetOwnSpeechVoice("Nora"));

            again.SetSpeechVoiceFor("Frank", null);
            again.SetSpeechVoiceFor("Alice", "..\\evil");
            Assert.Equal(("bf_emma", "bf_emma"), (again.GetSpeechVoiceFor("Frank"), again.GetSpeechVoiceFor("Alice")));
            Assert.Empty(again.GetSpeechAgentVoices());

            again.Set("SpeechAgentVoices", "{\"Kate\":\"af_sky\",\"Bob\":\"no_such_voice\"}");
            Assert.Equal(new[] { "Kate" }, again.GetSpeechAgentVoices().Keys);
            again.Set("SpeechAgentVoices", "{not json");
            Assert.Equal("bf_emma", again.GetSpeechVoiceFor("Kate"));
        }

        [Fact]
        public void Every_offered_voice_ships()
        {
            string[] shipped = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "voices"), "*.npy").Select(Path.GetFileNameWithoutExtension).Order().ToArray();
            Assert.Equal(SpeechVoices.All.Select(v => v.Id).Order(), shipped);
        }

        [Fact]
        public void The_phone_gateway_does_not_offer_the_speech_route() =>
            Assert.DoesNotContain(typeof(SpeechController), MultiRemoteGatewayHost.MountedControllers);

        [Theory]
        [InlineData(null, "text")]
        [InlineData("doc", " ")]
        public void The_route_refuses_an_empty_request(string docId, string text)
        {
            var result = new SpeechController(null).Reply(new SpokenReplyRequest { DocId = docId, Text = text });
            Assert.Equal(400, Assert.IsType<ObjectResult>(result).StatusCode);
        }
    }
}
