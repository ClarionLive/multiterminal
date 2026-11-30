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
    /// (<see cref="ClearTyped"/>, <see cref="ClearRan"/>, <see cref="Typed"/>), or <see cref="Release"/> (the
    /// <c>/clear</c> was not typed), and never longer than <see cref="MaxHold"/> after the request, so a clear
    /// that never runs cannot hold messages for good. A clear that ran before this request's <c>/clear</c> was
    /// typed (the Owner's own, or a late hook) does not shorten the hold. Each <see cref="Begin"/> returns a
    /// generation, and <see cref="Release"/> of an older one is ignored, so a second request's hold cannot be
    /// ended by the first's give-up. Messages one Claude session sends straight to another's pipe do not pass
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
        private bool _typed;
        private bool _ran;
        private int _generation;

        /// <summary>
        /// An agent asked for a <c>/clear</c>: hold until it has run, at most <see cref="MaxHold"/>. Returns this
        /// request's generation, for <see cref="Release"/>.
        /// </summary>
        public int Begin(DateTime nowUtc)
        {
            lock (_lock)
            {
                _capUtc = nowUtc + MaxHold;
                _untilUtc = _capUtc;
                _typed = false;
                _ran = false;
                return ++_generation;
            }
        }

        /// <summary>
        /// This request's <c>/clear</c> is being typed into the idle pane (called just before, because the clear
        /// then runs at once): hold for its SessionStart hook, at most <see cref="ClearWait"/>, so a clear whose
        /// hook never reports (an older plugin) does not hold messages for <see cref="MaxHold"/>. Ignored with no hold.
        /// </summary>
        public void ClearTyped(DateTime nowUtc)
        {
            lock (_lock)
            {
                if (_untilUtc == null || _typed) return;
                _typed = true;
                _untilUtc = Earliest(nowUtc + ClearWait, _capUtc);
            }
        }

        /// <summary>
        /// A clear ran (its SessionStart hook arrived): if it is this request's (typed), hold only for the
        /// post-clear prompt, at most <see cref="PromptWait"/> unless <see cref="Typed"/> says how long it takes.
        /// Ignored with no hold, and before this request's <c>/clear</c> was typed.
        /// </summary>
        public void ClearRan(DateTime nowUtc)
        {
            lock (_lock)
            {
                if (_untilUtc == null || !_typed) return;
                _ran = true;
                _untilUtc = Earliest(nowUtc + PromptWait, _capUtc);
            }
        }

        /// <summary>
        /// The post-clear prompt is being typed and takes <paramref name="typingTime"/>: hold until it is typed
        /// and <see cref="Settle"/> more. Ignored unless this request's clear has run.
        /// </summary>
        public void Typed(DateTime nowUtc, TimeSpan typingTime)
        {
            lock (_lock)
            {
                if (_untilUtc == null || !_ran) return;
                if (typingTime < TimeSpan.Zero) typingTime = TimeSpan.Zero;
                _untilUtc = Earliest(nowUtc + typingTime + Settle, _capUtc);
            }
        }

        /// <summary>Request <paramref name="generation"/>'s <c>/clear</c> will not be typed: stop holding, unless a newer request holds.</summary>
        public void Release(int generation)
        {
            lock (_lock)
            {
                if (generation != _generation) return;
                _untilUtc = null;
                _capUtc = null;
                _typed = false;
                _ran = false;
            }
        }

        /// <summary>Whether <paramref name="generation"/> is still the newest request (no later <see cref="Begin"/>).</summary>
        public bool IsCurrent(int generation)
        {
            lock (_lock)
            {
                return generation == _generation;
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
