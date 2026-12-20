using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MultiTerminal.Services.Speech
{
    /// <summary>
    /// Says replies aloud, one terminal at a time (ticket 733eeaf4). Each terminal has at most one reply waiting, and its
    /// newer reply replaces the older one. The next sentence is made while the current one plays. The voice loads at the
    /// first sentence and is freed after <see cref="IdleUnload"/>. Reply text is never logged.
    /// </summary>
    public sealed class SpeechService : IDisposable
    {
        public static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(5);

        private readonly ISpeechEngine _engine;
        private readonly ISpeechPlayer _player;
        private readonly Func<(string Voice, float Speed)> _choice;
        private readonly TimeSpan _idleUnload;
        private readonly Timer _idleTimer;
        private readonly object _lock = new();
        private readonly List<Utterance> _waiting = new();
        private Utterance _current;
        private bool _running;
        private bool _disposed;

        public SpeechService(ISpeechEngine engine, ISpeechPlayer player, Func<(string Voice, float Speed)> choice, TimeSpan? idleUnload = null)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _choice = choice ?? throw new ArgumentNullException(nameof(choice));
            _idleUnload = idleUnload ?? IdleUnload;
            _idleTimer = new Timer(_ => UnloadIfIdle());
        }

        /// <summary>A reply could not be spoken: the terminal, and the reason in words for the Owner. Raised on a worker thread.</summary>
        public event Action<string, string> Failed;

        /// <summary>A terminal's reply started to be heard (its first sentence began playing). Raised on a worker thread.</summary>
        public event Action<string> Started;

        /// <summary>That reply ended: finished, stopped or failed. Raised once for each <see cref="Started"/>, on a worker thread.</summary>
        public event Action<string> Ended;

        /// <summary>How many replies one terminal may have waiting; a newer one beyond this drops its oldest waiting one.</summary>
        public const int MaxWaitingPerTerminal = 3;

        /// <summary>
        /// Says the sentences for this terminal after everything already waiting (ticket 41e0cb05: an agent never cuts
        /// itself off). With <paramref name="interrupt"/>, it replaces what this terminal is saying or has waiting instead.
        /// </summary>
        /// <param name="terminal">Who is speaking: a pane's id, or Settings' Test button.</param>
        /// <param name="sentences">What to say, one sentence at a time.</param>
        /// <param name="choice">A voice and speed to use instead of the saved ones.</param>
        /// <param name="interrupt">Cut in, for a sample the Owner just asked to hear.</param>
        public void Speak(string terminal, IReadOnlyList<string> sentences, (string Voice, float Speed)? choice = null, bool interrupt = false)
        {
            if (string.IsNullOrEmpty(terminal) || sentences == null || sentences.Count == 0) return;
            lock (_lock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    StopLocked(terminal);
                }
                else
                {
                    var mine = _waiting.Where(u => u.Terminal == terminal).ToList();
                    for (int i = 0; i <= mine.Count - MaxWaitingPerTerminal; i++) _waiting.Remove(mine[i]);
                }

                _waiting.Add(new Utterance(terminal, sentences, choice));
                _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_running) return;
                _running = true;
                _ = Task.Run(RunAsync);
            }
        }

        /// <summary>Silences this terminal at once and drops its waiting replies. Others keep their turn.</summary>
        public void Stop(string terminal)
        {
            lock (_lock) StopLocked(terminal);
        }

        public void Dispose()
        {
            bool idle;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _waiting.Clear();
                _current?.Cancel.Cancel();
                idle = !_running;
            }

            _idleTimer.Dispose();

            // While a sentence is being made, RunAsync frees the engine when it ends, so closing MT never waits for it.
            if (idle) _engine.Dispose();
        }

        private void StopLocked(string terminal)
        {
            _waiting.RemoveAll(u => u.Terminal == terminal);
            if (_current?.Terminal == terminal) _current.Cancel.Cancel();
        }

        private void UnloadIfIdle()
        {
            lock (_lock)
            {
                if (_running || _disposed) return;
            }

            // Outside the lock, which a key press on the UI thread also takes. A reply that starts now waits for the
            // engine's own lock and loads the voice again.
            _engine.Unload();
        }

        private async Task RunAsync()
        {
            while (true)
            {
                Utterance next;
                lock (_lock)
                {
                    next = _waiting.FirstOrDefault();
                    if (next == null)
                    {
                        _running = false;
                        if (_disposed) _engine.Dispose();
                        else _idleTimer.Change(_idleUnload, Timeout.InfiniteTimeSpan);
                        return;
                    }

                    _waiting.RemoveAt(0);
                    _current = next;
                }

                try
                {
                    await SayAsync(next).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopped on purpose.
                }
                catch (Exception ex)
                {
                    // Speech is an extra: no failure in it may reach the app.
                    Failed?.Invoke(next.Terminal, ex is SpeechException ? ex.Message : "The reply could not be spoken: " + ex.Message);
                }
                finally
                {
                    lock (_lock)
                    {
                        _current = null;
                        next.Cancel.Dispose();
                    }

                    if (next.Heard) Ended?.Invoke(next.Terminal);
                }
            }
        }

        private async Task SayAsync(Utterance utterance)
        {
            var token = utterance.Cancel.Token;
            var (voice, speed) = utterance.Choice ?? _choice();
            var ready = Channel.CreateBounded<float[]>(1);
            var making = Task.Run(async () =>
            {
                Exception failure = null;
                try
                {
                    foreach (string sentence in utterance.Sentences)
                        await ready.Writer.WriteAsync(_engine.Synthesize(sentence, voice, speed, token), token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex; // the reader below throws it
                }

                ready.Writer.Complete(failure);
            });

            try
            {
                await foreach (float[] samples in ready.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (!utterance.Heard)
                    {
                        utterance.Heard = true;
                        Started?.Invoke(utterance.Terminal);
                    }

                    await _player.PlayAsync(samples, _engine.SampleRate, token).ConfigureAwait(false);
                }
            }
            finally
            {
                // A player failure must not leave the maker waiting for room, and the engine takes one caller at a time.
                await utterance.Cancel.CancelAsync().ConfigureAwait(false);
                await making.ConfigureAwait(false);
            }
        }

        private sealed class Utterance
        {
            public Utterance(string terminal, IReadOnlyList<string> sentences, (string Voice, float Speed)? choice)
            {
                Terminal = terminal;
                Sentences = sentences;
                Choice = choice;
            }

            public string Terminal { get; }

            public IReadOnlyList<string> Sentences { get; }

            public (string Voice, float Speed)? Choice { get; }

            public CancellationTokenSource Cancel { get; } = new();

            /// <summary>Its first sentence began playing.</summary>
            public bool Heard { get; set; }
        }
    }
}
