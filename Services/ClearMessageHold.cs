using System;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Whether MT should hold its own messages to a pane because an agent-requested <c>/clear</c> is on the way
    /// (ticket f7b472c9). Pure: told what happened and when, it answers whether to hold now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 2026-11-29, Owen: MT typed the agent's <c>/clear</c> while the agent was still in its turn, Claude Code
    /// queued it as typed text, and a message MT delivered 16 s later was submitted together with it as one
    /// prompt: no clear. Typing the <c>/clear</c> only once the pane is idle narrows that window; holding MT's
    /// own deliveries closes it for them. The hold also covers the post-clear prompt, which MT types a
    /// character at a time and which a message arriving meanwhile would merge with in the same way.
    /// </para>
    /// <para>
    /// Holds from <see cref="Begin"/> (the request) until the clear has run and the post-clear prompt is typed
    /// (<see cref="ClearRan"/>, then <see cref="Typed"/>), or <see cref="Release"/> (the <c>/clear</c> was not
    /// typed), and never longer than <see cref="MaxHold"/> after the request, so a clear that never runs cannot
    /// hold messages for good. Messages one Claude session sends straight to another's pipe do not pass
    /// through MT and are not held.
    /// </para>
    /// <para>One per pane, held by its <c>TerminalControl</c>. Locked: callers are the UI thread and delivery tasks.</para>
    /// </remarks>
    public sealed class ClearMessageHold
    {
        /// <summary>Longest hold after a request: the idle wait's own limit (5 min) plus the clear and its prompt.</summary>
        public static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(6);

        /// <summary>After the <c>/clear</c> was typed, how long to wait for its SessionStart hook before letting messages through.</summary>
        public static readonly TimeSpan ClearWait = TimeSpan.FromSeconds(30);

        /// <summary>After the clear ran, how long to hold while its post-clear prompt has not been typed yet.</summary>
        public static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(10);

        /// <summary>After the post-clear prompt is fully typed, how long to keep holding so its Enter lands first.</summary>
        public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

        private readonly object _lock = new object();
        private DateTime? _capUtc;
        private DateTime? _untilUtc;
        private bool _ran;

        /// <summary>An agent asked for a <c>/clear</c>: hold until it has run, at most <see cref="MaxHold"/>.</summary>
        public void Begin(DateTime nowUtc)
        {
            lock (_lock)
            {
                _capUtc = nowUtc + MaxHold;
                _untilUtc = _capUtc;
                _ran = false;
            }
        }

        /// <summary>
        /// The <c>/clear</c> was typed into the idle pane: hold for its SessionStart hook, at most
        /// <see cref="ClearWait"/>, so a clear whose hook never reports (an older plugin) does not hold messages for
        /// <see cref="MaxHold"/>. Ignored with no hold.
        /// </summary>
        public void ClearTyped(DateTime nowUtc)
        {
            lock (_lock)
            {
                // The clear is instant, so its hook may already have reported: then this must not lengthen the hold.
                if (_untilUtc == null || _ran) return;
                _untilUtc = Earliest(nowUtc + ClearWait, _capUtc);
            }
        }

        /// <summary>
        /// The clear ran (its SessionStart hook arrived): hold only for the post-clear prompt, at most
        /// <see cref="PromptWait"/> unless <see cref="Typed"/> says how long it takes. Ignored with no hold.
        /// </summary>
        public void ClearRan(DateTime nowUtc)
        {
            lock (_lock)
            {
                if (_untilUtc == null) return;
                _ran = true;
                _untilUtc = Earliest(nowUtc + PromptWait, _capUtc);
            }
        }

        /// <summary>
        /// The post-clear prompt is being typed and takes <paramref name="typingTime"/>: hold until it is typed
        /// and <see cref="Settle"/> more. Ignored with no hold.
        /// </summary>
        public void Typed(DateTime nowUtc, TimeSpan typingTime)
        {
            lock (_lock)
            {
                if (_untilUtc == null) return;
                if (typingTime < TimeSpan.Zero) typingTime = TimeSpan.Zero;
                _untilUtc = Earliest(nowUtc + typingTime + Settle, _capUtc);
            }
        }

        /// <summary>The <c>/clear</c> will not be typed: stop holding.</summary>
        public void Release()
        {
            lock (_lock)
            {
                _untilUtc = null;
                _capUtc = null;
                _ran = false;
            }
        }

        /// <summary>Whether a message to this pane should wait at <paramref name="nowUtc"/>.</summary>
        public bool IsHolding(DateTime nowUtc)
        {
            lock (_lock)
            {
                return _untilUtc is DateTime until && nowUtc < until;
            }
        }

        private static DateTime Earliest(DateTime a, DateTime? cap) => cap is DateTime c && c < a ? c : a;
    }
}
