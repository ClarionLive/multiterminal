using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Terminal
{
    /// <summary>
    /// Types text into a pane one character at a time, paced by .NET timers (ticket f7b472c9), one job at a time
    /// in call order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pacing used to be a setTimeout per character in terminal.html. Chromium throttles timers in a hidden
    /// page, down to about one a minute, so a post-clear prompt typed into a background pane (Owen, 2026-11-29)
    /// was still arriving hours later, and each later <c>/clear</c> was appended to the part typed so far and
    /// submitted with it. The page only relayed each character back as an "input" message, so the renderer now
    /// hands each character to its <c>DataReceived</c> route itself: the same bytes, at full speed whether the
    /// pane is visible or not.
    /// </para>
    /// <para>
    /// One job at a time: two jobs interleaving their characters produced two garbled submissions (task
    /// 7806024f), which the page's queue used to prevent. A job ends early when <c>isGone</c> answers true, or on
    /// an exception (logged); the gate is always released, so the pane never wedges. A character is a whole
    /// text element, so an emoji or a combining sequence is never split across two sends.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The gate is a SemaphoreSlim whose wait handle is never created; disposing it under a running job would throw in Release.")]
    public sealed class PacedTyper
    {
        private readonly Action<byte[]> _send;
        private readonly Func<int, Task> _delay;
        private readonly Func<bool> _isGone;
        private readonly Action<string> _logError;

        // Not disposed: a job still awaiting its delays would then throw in Release, and a SemaphoreSlim whose
        // AvailableWaitHandle is never read holds no unmanaged handle.
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        /// <param name="send">Receives each character's UTF-8 bytes (the renderer's DataReceived route).</param>
        /// <param name="delay">Waits the given milliseconds; <c>Task.Delay</c> when null.</param>
        /// <param name="isGone">True once the pane is gone: the job stops.</param>
        /// <param name="logError">Logs a job that failed.</param>
        public PacedTyper(Action<byte[]> send, Func<int, Task> delay = null, Func<bool> isGone = null, Action<string> logError = null)
        {
            _send = send ?? throw new ArgumentNullException(nameof(send));
            _delay = delay ?? (ms => Task.Delay(ms));
            _isGone = isGone ?? (() => false);
            _logError = logError ?? (_ => { });
        }

        /// <summary>
        /// Types <paramref name="text"/> after every earlier job has finished, waiting <paramref name="charDelayMs"/>
        /// between characters and once after the last, so successive jobs keep the same spacing. A .NET timer can
        /// take longer than asked (the Windows tick is about 15.6 ms), so the job can run longer than
        /// length x delay: callers that must know when it is done await the returned task, never an estimate.
        /// </summary>
        public async Task TypeAsync(string text, int charDelayMs)
        {
            if (string.IsNullOrEmpty(text)) return;

            await _gate.WaitAsync();
            try
            {
                TextElementEnumerator e = StringInfo.GetTextElementEnumerator(text);
                bool first = true;
                while (e.MoveNext())
                {
                    string element = e.GetTextElement();

                    // CR LF is one text element; sent as one two-byte write it looks like a paste (code review).
                    foreach (string piece in element == "\r\n" ? new[] { "\r", "\n" } : new[] { element })
                    {
                        if (_isGone()) return;
                        if (!first && charDelayMs > 0) await _delay(charDelayMs);
                        first = false;
                        _send(Encoding.UTF8.GetBytes(piece));
                    }
                }

                if (charDelayMs > 0) await _delay(charDelayMs);
            }
            catch (Exception ex)
            {
                _logError($"typing aborted: {ex.Message}");
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
