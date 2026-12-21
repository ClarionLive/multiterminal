#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>How a graceful close ended its wait (task 7d977b9f).</summary>
    public enum GracefulCloseOutcome
    {
        /// <summary>The helper called ready_to_close.</summary>
        Acknowledged,

        /// <summary>The helper's turn ended after the notice was sent, without an acknowledgement.</summary>
        TurnEnded,

        /// <summary>Neither happened within the timeout.</summary>
        TimedOut,
    }

    /// <summary>
    /// The waiting half of <c>close_helper(graceful:true)</c> (task 7d977b9f). The close used to end the
    /// helper's process the moment it was asked, so a PM that sent "verified, closing you now" and closed in
    /// the same turn could not know the message was read, and whatever the helper was about to save was lost.
    ///
    /// <para>A graceful close tells the helper, then waits for the FIRST of: the helper acknowledging
    /// (ready_to_close), the helper's turn ending (it had its turn and stopped), or the timeout. The caller
    /// closes the pane afterwards either way and reports which one it was. The acknowledgement is keyed by
    /// the helper's pane DocId, which the helper proves with its own launch nonce, so no other pane can
    /// acknowledge on its behalf.</para>
    /// </summary>
    public sealed class GracefulCloseCoordinator
    {
        // Keyed by helper DocId, which MT mints per pane: exact by decision.
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new(StringComparer.Ordinal);

        /// <summary>
        /// Starts waiting for <paramref name="helperDocId"/>. False when a graceful close of that pane is
        /// already waiting: two would race to close one pane and report two different outcomes.
        /// </summary>
        public bool TryBegin(string? helperDocId)
        {
            if (string.IsNullOrEmpty(helperDocId))
                return false;

            return _pending.TryAdd(helperDocId, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        /// <summary>True while a graceful close of the pane is waiting.</summary>
        public bool IsPending(string? helperDocId) => !string.IsNullOrEmpty(helperDocId) && _pending.ContainsKey(helperDocId);

        /// <summary>
        /// The helper's acknowledgement. Returns whether a graceful close of its pane was waiting; false means
        /// nobody is closing it, so the helper should carry on.
        /// </summary>
        public bool Acknowledge(string? helperDocId)
        {
            if (string.IsNullOrEmpty(helperDocId) || !_pending.TryGetValue(helperDocId, out var tcs))
                return false;

            tcs.TrySetResult(true);
            return true;
        }

        /// <summary>Stops waiting for the pane. Always called by whoever called <see cref="TryBegin"/>.</summary>
        public void End(string? helperDocId)
        {
            if (!string.IsNullOrEmpty(helperDocId))
                _pending.TryRemove(helperDocId, out _);
        }

        /// <summary>
        /// Waits for the first of: an acknowledgement, <paramref name="turnEnded"/> answering true (polled
        /// every <paramref name="pollInterval"/>), or <paramref name="timeout"/>. The acknowledgement wins a
        /// tie with a turn end seen in the same poll, because it is the stronger signal: the helper said so.
        /// Requires a prior <see cref="TryBegin"/>; without one it can only time out or see a turn end.
        /// </summary>
        public async Task<GracefulCloseOutcome> WaitAsync(string helperDocId, Func<bool> turnEnded, TimeSpan timeout, TimeSpan pollInterval)
        {
            ArgumentNullException.ThrowIfNull(turnEnded);
            _pending.TryGetValue(helperDocId, out var tcs);
            Task ack = tcs?.Task ?? Task.Delay(Timeout.InfiniteTimeSpan);
            var clock = Stopwatch.StartNew();

            while (true)
            {
                if (ack.IsCompleted)
                    return GracefulCloseOutcome.Acknowledged;

                bool ended;
                try
                {
                    ended = turnEnded();
                }
#pragma warning disable CA1031 // A failing probe must not turn a close into an error; the timeout still bounds the wait.
                catch (Exception)
#pragma warning restore CA1031
                {
                    ended = false;
                }

                if (ack.IsCompleted)
                    return GracefulCloseOutcome.Acknowledged;
                if (ended)
                    return GracefulCloseOutcome.TurnEnded;

                TimeSpan left = timeout - clock.Elapsed;
                if (left <= TimeSpan.Zero)
                    return GracefulCloseOutcome.TimedOut;

                await Task.WhenAny(ack, Task.Delay(left < pollInterval ? left : pollInterval)).ConfigureAwait(false);
            }
        }
    }
}
