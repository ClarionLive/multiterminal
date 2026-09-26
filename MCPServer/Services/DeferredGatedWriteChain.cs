using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// What <see cref="DeferredGatedWriteChain"/> needs from its owner: the liveness rule, what "gone"
    /// means for a name, and logging. Narrow on purpose (see .claude/rules/broker-extraction-pattern.md):
    /// the chain never sees the broker itself.
    /// </summary>
    internal interface IDeferredGatedWriteHost
    {
        /// <summary>True while some live terminal holds <paramref name="name"/>.</summary>
        bool IsNameLive(string name);

        /// <summary>Called when a deferred write has landed but the name is no longer live.</summary>
        void OnNameGoneAfterWrite(string name);

        void LogInfo(string message);

        void LogWarning(string message);

        void LogError(string message);
    }

    /// <summary>
    /// One write the chain may run now or later.
    /// </summary>
    /// <param name="Name">The terminal name the write is for; its liveness decides whether a deferred write runs.</param>
    /// <param name="Key">Coalescing key. Two queued writes with the same key must have the same effect;
    /// the later one replaces the earlier. Build it from every argument the write depends on.</param>
    /// <param name="Inline">Run when the gate is admitted within the caller's budget.</param>
    /// <param name="Deferred">Run later, from the queue, when the name is still live.</param>
    /// <param name="WhenGone">Run later instead of <paramref name="Deferred"/> when the name is no longer live. May be null.</param>
    internal sealed record GatedWrite(string Name, string Key, Action Inline, Action Deferred, Action WhenGone);

    /// <summary>
    /// <para>Runs writes on a request path under ONE write-gate admission with a caller-chosen budget,
    /// or queues them for a background worker when the budget runs out (task cd0c3383). Extracted from
    /// MessageBroker (pipeline run 1), which keeps one-line delegations.</para>
    ///
    /// <para><b>Order.</b> While anything is queued or running, new writes queue too: going first would
    /// put a newer write ahead of an older one. The busy check and the enqueue are one step under
    /// <see cref="_lock"/>. What is NOT ordered: two writes whose callers both find the chain idle and
    /// both go inline; they meet at the gate, like any two concurrent registrations always did.</para>
    ///
    /// <para><b>Bounded.</b> Queued writes coalesce by <see cref="GatedWrite.Key"/>: the later one
    /// replaces the earlier and takes its place at the back. So the queue holds at most one write per
    /// distinct key, however often a terminal re-registers (the channel server heartbeats every 30s).
    /// Keys carry every argument, so coalescing never merges two writes with different effects.</para>
    ///
    /// <para><b>Liveness.</b> A queued write runs only if the name is still live AFTER its gate wait
    /// (the wait is where the time passes, so a check before it answers for a moment already over), and
    /// is re-checked after it lands: a disconnect whose offline write raced it is then honoured through
    /// <see cref="IDeferredGatedWriteHost.OnNameGoneAfterWrite"/>.</para>
    /// </summary>
    internal sealed class DeferredGatedWriteChain
    {
        private readonly IDeferredGatedWriteHost _host;
        private readonly string _gateOwner;
        private readonly object _lock = new object();

        // Queue order, plus an index by key for coalescing. Both guarded by _lock.
        private readonly LinkedList<GatedWrite> _queue = new LinkedList<GatedWrite>();
        private readonly Dictionary<string, LinkedListNode<GatedWrite>> _byKey = new Dictionary<string, LinkedListNode<GatedWrite>>(StringComparer.Ordinal);

        // True while the worker is draining. Guarded by _lock.
        private bool _draining;

        // Completed whenever the chain is idle. Replaced with a fresh one when work is queued. Guarded by _lock.
        private TaskCompletionSource<bool> _idle = NewCompleted();

        public DeferredGatedWriteChain(IDeferredGatedWriteHost host, string gateOwner)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _gateOwner = gateOwner;
        }

        /// <summary>Completes when nothing is queued or running. Test seam.</summary>
        internal Task WhenIdle
        {
            get
            {
                lock (_lock)
                {
                    return _idle.Task;
                }
            }
        }

        /// <summary>Writes currently queued (not counting one being run). Test seam.</summary>
        internal int QueuedCount
        {
            get
            {
                lock (_lock)
                {
                    return _queue.Count;
                }
            }
        }

        /// <summary>
        /// Runs <paramref name="write"/> inline if the chain is idle and the gate is admitted within
        /// <paramref name="budgetMs"/>; otherwise queues it. Never throws for a busy gate.
        /// </summary>
        public void Run(GatedWrite write, int budgetMs)
        {
            lock (_lock)
            {
                if (_draining || _queue.Count > 0)
                {
                    EnqueueLocked(write, "earlier writes are still queued");
                    return;
                }
            }

            using (SqliteWriteGate.EnterWrite(_gateOwner, write.Name, timeoutMs: budgetMs))
            {
                // Admitted, or already inside a scope that holds the permit. A fall-through holds none.
                if (SqliteWriteGate.IsHeldByCurrentThread)
                {
                    write.Inline();
                    return;
                }
            }

            lock (_lock)
            {
                EnqueueLocked(write, $"write gate not acquired within {budgetMs}ms");
            }
        }

        private void EnqueueLocked(GatedWrite write, string reason)
        {
            if (_byKey.TryGetValue(write.Key, out var existing))
            {
                _queue.Remove(existing);
                _host.LogInfo($"'{write.Name}': queued write coalesced with an identical one already queued (key {write.Key}).");
            }

            _byKey[write.Key] = _queue.AddLast(write);
            _host.LogWarning(
                $"'{write.Name}': write deferred to the background ({reason}). " +
                "The terminal is registered and routable now; the write lands when the gate frees.");

            if (_idle.Task.IsCompleted)
            {
                _idle = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (!_draining)
            {
                _draining = true;
                _ = Task.Run(Drain);
            }
        }

        private void Drain()
        {
            while (true)
            {
                GatedWrite next;
                lock (_lock)
                {
                    if (_queue.Count == 0)
                    {
                        _draining = false;
                        _idle.TrySetResult(true);
                        return;
                    }

                    next = _queue.First.Value;
                    _queue.RemoveFirst();
                    _byKey.Remove(next.Key);
                }

                RunDeferred(next);
            }
        }

        private void RunDeferred(GatedWrite write)
        {
            try
            {
                // Default budget: nobody is waiting on this thread, so it queues like any other writer.
                using (SqliteWriteGate.EnterWrite(_gateOwner + ".Deferred", write.Name))
                {
                    if (!_host.IsNameLive(write.Name))
                    {
                        _host.LogInfo($"'{write.Name}': deferred write skipped, no live terminal holds the name any more.");
                        write.WhenGone?.Invoke();
                        return;
                    }

                    write.Deferred();

                    // A disconnect between the check above and the write landing wrote "offline" first
                    // (its profile write does not take this gate), and this write just overwrote it.
                    if (!_host.IsNameLive(write.Name))
                    {
                        _host.LogInfo($"'{write.Name}': disconnected while its deferred write ran; applying the disconnect again.");
                        _host.OnNameGoneAfterWrite(write.Name);
                    }
                }

                _host.LogInfo($"'{write.Name}': deferred write completed.");
            }
            catch (Exception ex)
            {
                _host.LogError($"'{write.Name}': deferred write failed: {ex.Message}");
            }
        }

        private static TaskCompletionSource<bool> NewCompleted()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.TrySetResult(true);
            return tcs;
        }
    }
}
