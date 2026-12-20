using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Phase 4 Track 3: periodic reconciliation of <c>task_worktrees</c> rows
    /// against on-disk reality + git branch state. Two passes per sweep:
    ///
    /// <para><b>Pass 1 — reconcile missing-on-disk:</b> rows in
    /// <c>status='active'</c> whose <c>WorktreePath</c> doesn't exist on disk
    /// (manual <c>rm -rf</c>, OS cleanup, drive remount, etc.) get marked
    /// pruned so the panel and the broker stop trying to use them.</para>
    ///
    /// <para><b>Pass 2 — pending-merge detection + bounded recovery:</b> rows in
    /// <c>status='pruned'</c> whose owning task is <c>done</c> AND whose
    /// <c>task/{id}</c> branch still exists in git. These are tasks where Phase
    /// 3's auto-merge failed and the dev hasn't resolved yet. When a
    /// <c>tryMergeForTask</c> callback is supplied, the janitor attempts the
    /// merge ONCE per sweep (task d75d7d6e) — bounded, not a loop — so branches
    /// orphaned by the now-fixed dirty-trunk blocker self-heal. A genuine
    /// conflict clean-aborts inside the merge service and the branch stays
    /// flagged to the activity feed for manual resolution.</para>
    ///
    /// <para><b>Pass 3 — orphan empty-dir sweep:</b> on Windows, when an agent
    /// terminal holds cwd inside a worktree at task-done time,
    /// <see cref="WorktreeManager.PruneForTaskAsync"/> unregisters the worktree
    /// from git but cannot rmdir the directory (OS holds a handle). Result:
    /// an empty directory shell remains on disk, and the next terminal spawned
    /// with that stale path in <c>MULTITERMINAL_TASK_WORKTREE</c> lands in a
    /// non-git dir. Pass 3 enumerates parent dirs that have ever hosted
    /// worktrees (derived from <c>task_worktrees</c>), cross-references
    /// <c>git worktree list --porcelain</c>, and rmdirs any empty children that
    /// git no longer knows about. Non-empty dirs are skipped — Pass 3 never
    /// deletes content.</para>
    ///
    /// <para>Nearly stateless — the only cross-sweep state is
    /// <see cref="_lastSweepActivityKeys"/>, a dedup memory that suppresses activity
    /// lines identical to the previous sweep's so a persistent wedge logs once, not
    /// every 5 min (task 7d140c8b). Decoupled from <see cref="MessageBroker"/> via two
    /// callbacks: <see cref="JanitorActivityCallback"/> for activity logging
    /// and a <see cref="Func{T,TResult}"/> for resolving project paths from
    /// task ids. The wire-up site (typically <c>MainForm</c>) provides both.</para>
    /// </summary>
    public class WorktreeJanitorService
    {
        private readonly TaskDatabase _db;

        // Cross-sweep dedup memory (task 7d140c8b): the (action|relatedId|content)
        // keys recorded on the PREVIOUS sweep. A persistently-notable condition — e.g.
        // a done-task branch that keeps failing to auto-merge (task d14048ef) — yields
        // the SAME activity line every 5-min sweep; without this the janitor spammed the
        // HUD activity feed once per sweep forever. We log such a condition ONCE and stay
        // quiet until its content changes or it clears. Accessed only inside SweepCoreAsync,
        // which the re-entrancy gate below serializes — so no lock is needed on this field.
        private HashSet<string> _lastSweepActivityKeys = new HashSet<string>(StringComparer.Ordinal);

        // Re-entrancy gate (codex adversary, task 7d140c8b): System.Threading.Timer does NOT
        // serialize its callbacks, so a slow sweep (e.g. a long git merge) can be overlapped
        // by the next 5-min tick. Running two sweeps concurrently would break the dedup
        // compare→record→swap transaction (duplicate emission + stale-state overwrite). The
        // public SweepAsync skips a tick whenever a sweep is already running, so SweepCoreAsync
        // runs single-threaded and the whole transaction is atomic by construction.
        private readonly object _sweepGate = new object();
        private bool _sweepRunning;

        // Scan coalescing (task 36b0b9d5 item ②). Both read-only scans are SYSTEM-WIDE —
        // neither takes a project argument; per-project scoping happens afterwards in the
        // caller — so one coalescer per scan TYPE is the correct granularity, not one per
        // project. Single-flight is unconditional (caps concurrent scans at one apiece);
        // TTL reuse is opt-in per call. See ScanCoalescer for why coalescing rather than
        // cancellation was chosen.
        private readonly ScanCoalescer<StrandedScanResult> _strandedScans = new ScanCoalescer<StrandedScanResult>();
        private readonly ScanCoalescer<PendingMergeScanResult> _pendingMergeScans = new ScanCoalescer<PendingMergeScanResult>();

        /// <summary>
        /// Staleness a session-start enrichment will accept from a coalesced scan
        /// (task 36b0b9d5 item ②). Sized to cover a multi-agent boot burst — several
        /// terminals registering within seconds share one scan instead of each paying
        /// for their own. Janitor findings change when tasks complete, not per second,
        /// so this is cheap staleness. Explicit refresh endpoints pass 0 instead.
        /// </summary>
        public const int SessionStartScanStalenessMs = 15000;

        public WorktreeJanitorService(TaskDatabase db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        /// <summary>
        /// Stops Codex plugin brokers holding an orphan dir so Pass 3 can remove it. Test seam
        /// (InternalsVisibleTo): tests swap in a reaper over a fake process table; null disables.
        /// </summary>
        internal CodexBrokerReaper BrokerReaper { get; set; } = CodexBrokerReaper.Default;

        /// <summary>
        /// Pass 3's rmdir of an empty, unregistered, MT-shaped orphan dir. When the rmdir is
        /// refused, a Codex plugin broker whose <c>--cwd</c> is in the dir is the usual holder
        /// (its process cwd pins the folder forever): stop those brokers and retry ONCE. When no
        /// broker was stopped the original failure is rethrown so the caller counts the strand.
        /// Only ever called after the registered-worktree check, so a dir git still lists is never
        /// touched here.
        /// </summary>
        private void DeleteOrphanDirReapingBrokers(string dir)
        {
            try
            {
                Directory.Delete(dir, recursive: false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                var reaper = BrokerReaper;
                if (reaper == null || reaper.StopBrokersIn(dir) == 0) throw;
                Debug.WriteLine($"[WorktreeJanitor] Pass 3: stopped Codex broker(s) holding {dir}; retrying rmdir");

                // One retry, with a short grace for the broker's children (codex.js / codex.exe),
                // whose exit the tree kill does not wait for, to release their cwd handles.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: false);
                        return;
                    }
                    catch (Exception retryEx) when ((retryEx is IOException || retryEx is UnauthorizedAccessException) && attempt < OrphanRetryAttempts)
                    {
                        System.Threading.Thread.Sleep(OrphanRetryDelayMs);
                    }
                }
            }
        }

        private const int OrphanRetryAttempts = 5;
        private const int OrphanRetryDelayMs = 200;

        /// <summary>
        /// Activity-log callback signature. Caller wires this to
        /// <c>ActivityService.RecordActivity</c> (or equivalent) without the
        /// janitor needing to depend on the broker / MCPServer namespace.
        /// Returns <c>true</c> when the activity was durably recorded and <c>false</c> when
        /// the write failed — the janitor's dedup only remembers delivered lines so a
        /// silently-failed write is retried next sweep rather than suppressed forever.
        /// </summary>
        public delegate bool JanitorActivityCallback(string action, string content, string relatedId);

        /// <summary>
        /// Public entry point. Serializes sweeps: if a sweep is already running (the 5-min
        /// timer can overlap a slow one — System.Threading.Timer callbacks aren't serialized),
        /// this tick is skipped and returns an empty result rather than running concurrently.
        /// That keeps the cross-sweep dedup transaction in <see cref="SweepCoreAsync"/> atomic.
        /// </summary>
        public async Task<JanitorResult> SweepAsync(
            Func<string, string> getProjectPathForTask,
            JanitorActivityCallback recordActivity,
            Func<string, Task<bool>> tryDeferredPruneRetry = null,
            Func<string, string, Task<MergeResult>> tryMergeForTask = null)
        {
            lock (_sweepGate)
            {
                if (_sweepRunning) return new JanitorResult(); // a sweep is in progress — skip this overlapping tick
                _sweepRunning = true;
            }
            try
            {
                return await SweepCoreAsync(getProjectPathForTask, recordActivity, tryDeferredPruneRetry, tryMergeForTask).ConfigureAwait(false);
            }
            finally
            {
                lock (_sweepGate) { _sweepRunning = false; }
            }
        }

        /// <summary>
        /// Run a single sweep. Safe to call from any thread; performs only
        /// small read+update DB operations. Logs notable events via
        /// <paramref name="recordActivity"/>; logs nothing when the sweep is a
        /// pure no-op (no missing dirs, no pending merges). Invoked only through
        /// <see cref="SweepAsync"/>, which guarantees one sweep runs at a time.
        /// </summary>
        /// <param name="getProjectPathForTask">Resolver: taskId → repo root, or
        /// null when the task's project can't be located. Janitor skips Pass 2
        /// rows for which this returns null.</param>
        /// <param name="recordActivity">Activity-feed sink. Pass null to suppress
        /// logging entirely (e.g. headless test runs).</param>
        /// <param name="tryDeferredPruneRetry">Callback to retry a deferred
        /// prune for a taskId (returns true on success). Pass null to disable
        /// the deferred-prune retry pass. Used by the cycle-3 defer-on-timeout
        /// flow: when the broker's pre-prune broadcast didn't complete in time,
        /// the prune is deferred; this callback lets the janitor retry on a
        /// later sweep once agents have likely released their cwd.</param>
        /// <param name="tryMergeForTask">Callback (taskId, repoRoot) → MergeResult
        /// that retries the Phase-3 auto-merge for a pending-merge branch. Pass
        /// null to keep Pass 2 in flag-only mode. When wired, Pass 2 attempts
        /// the merge ONCE per sweep (task d75d7d6e): now that the common
        /// dirty-trunk blocker auto-resolves, most pending merges succeed on
        /// retry; a genuine conflict clean-aborts inside the merge service and
        /// the branch stays flagged — bounded per sweep, never a retry loop.</param>
        private async Task<JanitorResult> SweepCoreAsync(
            Func<string, string> getProjectPathForTask,
            JanitorActivityCallback recordActivity,
            Func<string, Task<bool>> tryDeferredPruneRetry = null,
            Func<string, string, Task<MergeResult>> tryMergeForTask = null)
        {
            var result = new JanitorResult();

            // Source-side dedup (task 7d140c8b): route every activity record through a
            // filter that suppresses lines identical to one recorded on the PREVIOUS sweep,
            // so a persistent wedge (e.g. an unmergeable orphaned branch) logs once, not
            // every 5 min. Reassigning the parameter here routes ALL existing
            // recordActivity?.Invoke(...) sites below — per-pass lines AND the aggregate
            // summary — through the filter with no other edits. currentSweepKeys captures
            // everything seen THIS sweep (recorded or suppressed) so a still-present
            // condition stays suppressed next sweep too; a cleared condition drops out and
            // re-logs if it ever recurs.
            var rawRecord = recordActivity;
            var currentSweepKeys = new HashSet<string>(StringComparer.Ordinal);
            recordActivity = (action, content, relatedId) =>
            {
                // Join with a control char (U+0001) that cannot occur in activity text,
                // so distinct (action, relatedId, content) triples can never collide.
                var key = string.Join((char)1, action ?? string.Empty, relatedId ?? string.Empty, content ?? string.Empty);
                if (_lastSweepActivityKeys.Contains(key))
                {
                    currentSweepKeys.Add(key); // still present — keep it remembered so it stays suppressed
                    return true;
                }
                // New/changed this sweep: emit, and only REMEMBER the key once delivery is
                // confirmed. If the write silently failed (rawRecord returns false), we do NOT
                // dedup it — the identical actionable condition is retried next sweep instead of
                // being suppressed forever (codex adversary HIGH, task 7d140c8b). A null sink
                // (headless/tests) counts as delivered so those runs don't loop.
                bool delivered = rawRecord?.Invoke(action, content, relatedId) ?? true;
                if (delivered) currentSweepKeys.Add(key);
                return delivered;
            };

            // Deferred-prune retry pass (cycle-3): tasks whose worktree prune
            // was deferred at task-done time because the broker's pre-prune
            // broadcast timed out. The worktree row is still active even
            // though the task is done. Retry the prune via the supplied
            // callback — by now agents have likely released their cwd, so
            // git worktree remove can succeed cleanly. Skipped when no
            // callback is wired.
            if (tryDeferredPruneRetry != null)
            {
                try
                {
                    var deferredCandidates = _db.ListActiveWorktreesForDoneTasks();
                    foreach (var record in deferredCandidates)
                    {
                        try
                        {
                            bool ok = await tryDeferredPruneRetry(record.TaskId).ConfigureAwait(false);
                            if (ok)
                            {
                                result.DeferredPrunesCompleted++;
                                recordActivity?.Invoke(
                                    "janitor_deferred_prune",
                                    $"Retried deferred prune for task {record.TaskId.Substring(0, Math.Min(8, record.TaskId.Length))}: succeeded.",
                                    record.TaskId);
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Errors.Add($"Deferred-prune {record.TaskId}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Deferred-prune outer: {ex.Message}");
                }
            }

            // Pass 1: active records whose worktree dir is missing on disk.
            try
            {
                var activeRecords = _db.ListActiveWorktrees();
                foreach (var record in activeRecords)
                {
                    try
                    {
                        if (!Directory.Exists(record.WorktreePath))
                        {
                            // Per-agent isolation: mark only THIS agent's row pruned,
                            // not every worktree row for the task (a task may now have
                            // multiple agent worktrees).
                            _db.MarkWorktreePruned(record.TaskId, record.AgentName);
                            result.ReconciledMissing++;
                            recordActivity?.Invoke(
                                "janitor_reconciled_missing",
                                $"Worktree dir missing for task {record.TaskId.Substring(0, Math.Min(8, record.TaskId.Length))}; record marked pruned.",
                                record.TaskId);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Pass 1 reconcile {record.TaskId}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Pass 1 outer: {ex.Message}");
            }

            // Pass 2: pruned-but-task-done rows whose branch still exists in git.
            try
            {
                var prunedDone = _db.ListPrunedWorktreesForDoneTasks();

                // Batched branch existence (task 36b0b9d5 item ④, deferred by 1ce9ddaf's
                // plan): one `git for-each-ref` per DISTINCT repo instead of one
                // `git branch --list` per record — the same collapse Pass 1's read-only
                // scan already got, which took it from 228 spawns (~40s) to ~7.
                //
                // THIS PASS MUTATES, so two things differ from the read-only scan:
                //
                // 1. `seen` DEDUP IS LOAD-BEARING HERE, not just an optimisation. Pass 2
                //    MERGES AND DELETES branches as it goes, so a list cached at the top
                //    goes stale behind this pass's own mutations. A task with per-agent
                //    worktree rows can yield several records naming the SAME branch; with
                //    per-record probing the second one saw the branch already deleted and
                //    skipped, but a cached set would still say "exists" and drive a second
                //    merge attempt at an already-merged branch. Deduping on
                //    taskId|branchName means such a duplicate never reaches the cache.
                //
                //    BUT THE DEDUP IS NOT THE WHOLE DEFENCE — an earlier version of this
                //    comment claimed it was, and that was wrong (pipeline Run 1, debugger).
                //    The dedup key is (taskId, branchName); the MUTATION's key is taskId
                //    ALONE, because WorktreeMergeService derives CanonicalBranch(taskId)
                //    regardless of which record triggered it. So a canonical row
                //    (task/<id>) and a helper row (task/<id>--<agent>) produce DISTINCT
                //    dedup keys, both are visited, and the helper's merge deletes the
                //    CANONICAL branch — which the cache still lists. The eviction below,
                //    plus the merge service's own fresh re-probe, are what actually close
                //    that; the dedup only covers the same-key case.
                //
                //    ScanPendingMergesCoreAsync's equivalent dedup uses OrdinalIgnoreCase.
                //    This one uses Ordinal deliberately: git ref names ARE case-sensitive
                //    (the same rationale ParseBranchNames states), so folding case here
                //    could merge two genuinely distinct branches into one key. The sibling
                //    is the one that should change; that is filed, not done here, because
                //    it is 1ce9ddaf's code and its dedup semantics are not this ticket's
                //    to alter silently.
                //
                // 2. A LISTING FAILURE MUST NOT LOOK LIKE "GONE". ListTaskBranchesAsync
                //    THROWS on timeout/non-zero exit (unlike BranchExistsAsync, which
                //    returns false), so the repo goes into failedRepos and its records are
                //    left for the next sweep. Note this is strictly MORE visible than the
                //    old behaviour: a git failure used to surface as a silent false — no
                //    action, no record — and now leaves an Errors entry naming the repo.
                var taskBranchesByRepo = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                var failedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(StringComparer.Ordinal);

                foreach (var record in prunedDone)
                {
                    try
                    {
                        string projectPath = getProjectPathForTask?.Invoke(record.TaskId);
                        if (string.IsNullOrEmpty(projectPath)) continue;

                        if (!seen.Add(record.TaskId + "|" + record.BranchName)) continue;

                        string repoKey = NormalizePath(projectPath);
                        if (failedRepos.Contains(repoKey)) continue; // retry-later, never "gone"

                        bool branchExists;
                        if (record.BranchName != null && record.BranchName.StartsWith("task/", StringComparison.Ordinal))
                        {
                            if (!taskBranchesByRepo.TryGetValue(repoKey, out var taskBranches))
                            {
                                try
                                {
                                    taskBranches = await ListTaskBranchesAsync(projectPath).ConfigureAwait(false);
                                    taskBranchesByRepo[repoKey] = taskBranches;
                                }
                                catch (Exception ex)
                                {
                                    failedRepos.Add(repoKey);
                                    result.Errors.Add($"Pass 2 branch listing {projectPath}: {ex.Message}");
                                    continue;
                                }
                            }

                            branchExists = taskBranches.Contains(record.BranchName);
                        }
                        else
                        {
                            // Non-canonical branch name — outside the refs/heads/task/
                            // namespace the batch listing covers; keep the per-record probe.
                            branchExists = await BranchExistsAsync(projectPath, record.BranchName).ConfigureAwait(false);
                        }

                        if (branchExists)
                        {
                            // Bounded one-shot recovery: attempt the auto-merge
                            // once this sweep. With the dirty-trunk blocker now
                            // auto-resolved (task d75d7d6e), most orphaned
                            // branches merge cleanly on retry. A real conflict
                            // clean-aborts inside the merge service and we fall
                            // through to flagging — no retry loop.
                            // Hoisted out of the if-block so the pending-merge path
                            // below can surface retry.Stderr (the refusal reason).
                            MergeResult retry = null;
                            if (tryMergeForTask != null)
                            {
                                try
                                {
                                    retry = await tryMergeForTask(record.TaskId, projectPath).ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    result.Errors.Add($"Pass 2 merge-retry {record.TaskId}: {ex.Message}");
                                }

                                if (retry != null && retry.Merged)
                                {
                                    // A REAL merge landed the branch in trunk. On the
                                    // partial path (merge succeeded, branch -d failed)
                                    // Stderr is set and the branch is still alive — don't
                                    // claim "and deleted" (task 90c2acc6, Codex security
                                    // MEDIUM, mirroring the broker fix). The next sweep
                                    // re-detects the leftover branch and cleans it up as a
                                    // benign skip.
                                    result.MergesRecovered++;
                                    bool cleanupPending = !string.IsNullOrWhiteSpace(retry.Stderr);
                                    string shortId = record.TaskId.Substring(0, Math.Min(8, record.TaskId.Length));

                                    // Evict what this merge actually DELETED from the cached
                                    // set (task 36b0b9d5 pipeline Run 1, debugger LOW). The
                                    // merge is keyed on taskId and acts on
                                    // CanonicalBranch(taskId) whichever record triggered it,
                                    // so after a helper row's merge the canonical branch is
                                    // gone while the cache still lists it — and a later
                                    // record for that task would be judged "still alive" and
                                    // emit a false pending-merge for a branch THIS SWEEP just
                                    // deleted. The pre-batching per-record probe returned
                                    // false there and skipped, so this is a regression the
                                    // eviction closes, not a pre-existing gap.
                                    //
                                    // NOT evicted when cleanupPending: on that path the merge
                                    // landed but `branch -d` failed, so the branch is STILL
                                    // ALIVE and the cache is telling the truth. Evicting there
                                    // would hide a leftover branch the next record should see.
                                    if (!cleanupPending
                                        && taskBranchesByRepo.TryGetValue(repoKey, out var mergedRepoBranches))
                                    {
                                        mergedRepoBranches.Remove(WorktreeNaming.CanonicalBranch(record.TaskId));
                                    }
                                    recordActivity?.Invoke(
                                        "janitor_merge_recovered",
                                        cleanupPending
                                            ? $"Auto-merge recovered for done task {shortId}: branch {record.BranchName} merged into {retry.MergedInto ?? "trunk"}; branch cleanup pending (will be removed on the next sweep)."
                                            : $"Auto-merge recovered for done task {shortId}: branch {record.BranchName} merged into {retry.MergedInto ?? "trunk"} and deleted.",
                                        record.TaskId);
                                    continue;
                                }

                                // Success WITHOUT a merge (task 90c2acc6, Suspect A):
                                // a benign skip — no commits to merge, or the branch
                                // resolved itself (already deleted). Nothing landed,
                                // but nothing is pending either: do NOT flag it as a
                                // pending merge AND do NOT count it as a recovery. The
                                // old code conflated this with a real merge via
                                // .Success, reporting "merged into trunk" for a no-op.
                                if (retry != null && retry.Success)
                                {
                                    // Evict here TOO (task 36b0b9d5 pipeline Run 2, debugger
                                    // LOW — the Run 1 eviction was incomplete). Gating the
                                    // eviction on retry.Merged alone left this delete path
                                    // stale, so a later record for the same task whose merge
                                    // call fails for a NON-branch reason (task flipped out of
                                    // 'done', rev-parse failure, null callback) could still be
                                    // judged "still alive" off the stale set — the same false
                                    // pending-merge, reached by a different route.
                                    //
                                    // WHY UNCONDITIONAL IS SAFE (Run 3: all three gates flagged
                                    // the earlier "both sub-cases" wording as an undercount).
                                    // MergeForTaskAsync has THREE Success-without-Merged returns,
                                    // not two. The two REACHABLE FROM HERE both mean the branch
                                    // is GONE: `branch -d <canonical>` succeeded (not ahead of
                                    // trunk), or it was already deleted. The third — the
                                    // record == null "no worktree record" early-out — does NOT
                                    // delete the branch, so evicting on it WOULD hide a live
                                    // branch. It cannot occur here: these records come from
                                    // ListPrunedWorktreesForDoneTasks, so a task_worktrees row
                                    // provably exists, GetWorktreeForTask reads that same table
                                    // with no status filter, and task_worktrees has no DELETE
                                    // anywhere in TaskDatabase — so the row cannot vanish even
                                    // across a long async gap. That premise is what licenses the
                                    // unconditional evict, and it is stated because
                                    // tryMergeForTask is an INJECTED delegate: a future
                                    // implementation that can return Success without having
                                    // deleted the branch would invalidate this and must revisit
                                    // it. (MessageBroker.TryAutoMergeForTaskAsync, the production
                                    // callback, adds no such fourth case.)
                                    if (taskBranchesByRepo.TryGetValue(repoKey, out var settledRepoBranches))
                                    {
                                        settledRepoBranches.Remove(WorktreeNaming.CanonicalBranch(record.TaskId));
                                    }

                                    continue;
                                }
                            }

                            // Mutating-timeout hazard (Eval P5 pipeline Run 2): a
                            // timed-out merge is retry-later with an UNKNOWN outcome —
                            // NOT an ordinary "branch still alive, merge it" pending
                            // merge. And if the follow-up abort also failed, the checkout
                            // may be HALF-MERGED. Surface both cases loudly and
                            // distinctly rather than folding them into the generic
                            // pending-merge line (or, worse, proceeding silently).
                            if (retry != null && retry.TimedOut)
                            {
                                string tShort = record.TaskId.Substring(0, Math.Min(8, record.TaskId.Length));
                                result.PendingMerges.Add(record.TaskId);
                                recordActivity?.Invoke(
                                    retry.IndeterminateState ? "janitor_merge_indeterminate" : "janitor_merge_timeout",
                                    retry.IndeterminateState
                                        ? $"HALF-MERGED checkout — MANUAL CLEANUP NEEDED for done task {tShort}: {retry.Stderr}"
                                        : $"Auto-merge for done task {tShort} timed out and was rolled back; will retry next sweep. {retry.Stderr}",
                                    record.TaskId);
                                continue;
                            }

                            // Surface the actual refusal/failure reason from the retry
                            // (task 90c2acc6, Codex adversary MEDIUM): the wrong-branch
                            // and fail-closed refusals carry an actionable Stderr (e.g.
                            // "main checkout is on 'feature/x', expected 'master'"). The
                            // old generic message discarded it, so operators got the same
                            // unhelpful line every sweep with no clue to the real cause.
                            result.PendingMerges.Add(record.TaskId);
                            string failReason = retry != null && !string.IsNullOrWhiteSpace(retry.Stderr)
                                ? $" Reason: {retry.Stderr.Trim()}"
                                : "";
                            recordActivity?.Invoke(
                                "janitor_pending_merge",
                                $"Branch {record.BranchName} still alive for done task {record.TaskId.Substring(0, Math.Min(8, record.TaskId.Length))} — merge it manually or re-mark the task done to retry auto-merge.{failReason}",
                                record.TaskId);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Pass 2 check {record.TaskId}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Pass 2 outer: {ex.Message}");
            }

            // Pass 3: orphan empty-dir sweep. Enumerate the parent dirs that
            // have ever hosted a worktree, ask git which children are still
            // registered, and rmdir any empty children git doesn't know about.
            try
            {
                var allPaths = _db.ListAllWorktreePaths();
                var groups = DeriveWorktreeGroups(allPaths, out var underivableParents);

                // Task e85eba13: parents dropped by derivation are logged (not
                // fed to result.Errors — a dead repo's leftover rows would make
                // the sweep summary chronically noisy). The on-demand stranded
                // scan is the completeness reporter; it counts these as skips.
                foreach (var parent in underivableParents)
                {
                    Debug.WriteLine($"[WorktreeJanitor] Pass 3: repo root underivable for worktree parent {parent} — parent not scanned this sweep");
                }

                // Cycle-2 fix: opportunistically union in legacy parent dirs
                // for every known repo root. After WorktreeLayoutMigrationService
                // rewrites paths from sibling to child layout, the DB no longer
                // references the legacy parent — orphans there would otherwise
                // be permanently invisible to Pass 3. This sweep is conservative
                // (sibling dirs are only added when they exist on disk).
                AppendLegacyParentsFromActiveRepos(groups);

                foreach (var group in groups)
                {
                    if (!Directory.Exists(group.ParentDir)) continue;
                    if (!WorktreeLayout.IsLikelyGitRepoRoot(group.RepoRoot)) continue;

                    HashSet<string> registered;
                    try
                    {
                        registered = await ListRegisteredWorktreePathsAsync(group.RepoRoot).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // Conservative: if `git worktree list` failed, skip this
                        // group entirely rather than risk deleting registered dirs.
                        result.Errors.Add($"Pass 3 git-list {group.RepoRoot}: {ex.Message}");
                        continue;
                    }

                    foreach (var child in EnumerateChildren(group.ParentDir))
                    {
                        try
                        {
                            if (registered.Contains(NormalizePath(child))) continue;

                            // Child-shape gate (e85eba13, flagged independently by
                            // BOTH codex gates): the janitor owns only MT-shaped
                            // worktree dirs (8-hex id, optionally id--slug). Now
                            // that the modern .claude/worktrees parent is finally
                            // scanned, an empty non-MT dir placed there (a user
                            // folder, or a Claude-Code-created "agent-*" worktree
                            // husk) must NOT be swept up — the registered/.git
                            // guards validate the PARENT, not each child's
                            // ownership. Non-MT husks are their creator's to clean.
                            if (!WorktreeLayout.IsWorktreeIdSegment(Path.GetFileName(child))) continue;
                            if (!IsDirectoryEmpty(child)) continue;

                            DeleteOrphanDirReapingBrokers(child);
                            result.OrphansRemoved++;
                            recordActivity?.Invoke(
                                "janitor_orphan_removed",
                                $"Removed orphan empty worktree dir: {child}",
                                null);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            // Empty-looking but rmdir refused — handle held by
                            // another process (terminal cwd, antivirus). Leave
                            // it; the next sweep will retry. Count it as a strand
                            // that did NOT self-heal this round so the sweep
                            // summary can surface it (task 248cc2ce).
                            result.StrandedDirsRemaining++;
                            result.Errors.Add($"Pass 3 rmdir {child}: {ex.Message}");
                        }
                        catch (Exception ex)
                        {
                            result.Errors.Add($"Pass 3 child {child}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Pass 3 outer: {ex.Message}");
            }

            // Summary entry — only if anything notable happened. StrandedDirsRemaining
            // is included in the notable test (task 248cc2ce) so a wedged strand that
            // persists across sweeps stays visible even on an otherwise-quiet round.
            if (recordActivity != null
                && (result.ReconciledMissing > 0 || result.PendingMerges.Count > 0 || result.OrphansRemoved > 0 || result.DeferredPrunesCompleted > 0 || result.MergesRecovered > 0 || result.StrandedDirsRemaining > 0 || result.Errors.Count > 0))
            {
                // Actionable summaries (caught errors, or rmdir-blocked strands that need a
                // human to release the holding process) use a distinct action so the HUD tiers
                // them as IMPORTANT and they survive the Important filter — a plain
                // "janitor_sweep" is housekeeping and would be hidden otherwise (codex adversary,
                // task 7d140c8b). Routing importance via the action name (not display-text
                // parsing) keeps the dashboard classifier simple and robust.
                bool actionable = result.Errors.Count > 0 || result.StrandedDirsRemaining > 0;
                var summary = $"Worktree janitor: reconciled {result.ReconciledMissing} missing, {result.MergesRecovered} merges recovered, {result.PendingMerges.Count} pending merge, {result.OrphansRemoved} orphans removed, {result.StrandedDirsRemaining} rmdir-blocked this sweep (held — not a live total; query api/worktrees/stranded for that), {result.DeferredPrunesCompleted} deferred prunes completed, {result.Errors.Count} errors.";

                // Append the actual error text to the actionable summary. The base summary carries
                // only COUNTS, so two sweeps with the same error COUNT but DIFFERENT errors would
                // otherwise produce identical dedup keys and the second (new) error would be
                // suppressed (codex, task 7d140c8b). The summary content doubles as the cross-sweep
                // dedup key, so we must NOT let display truncation also truncate the dedup identity:
                // a bounded 300-char PREVIEW is shown, but a stable FNV-1a digest of the FULL ordered
                // error set is appended so the key reflects the complete identity — two error sets that
                // merely share the first 300 chars (e.g. long worktree paths with a common prefix) still
                // get distinct keys. Identical persistent error sets still dedup. (StrandedDirsRemaining
                // always pairs with an entry in Errors, so this also distinguishes stranded paths.)
                if (actionable && result.Errors.Count > 0)
                {
                    var joinedFull = string.Join(" | ", result.Errors);
                    var preview = joinedFull.Length > 300 ? joinedFull.Substring(0, 300) + "…" : joinedFull;
                    uint sig = 2166136261u; // FNV-1a over the FULL text — deterministic, not display-truncated
                    foreach (char c in joinedFull) { sig = (sig ^ c) * 16777619u; }
                    summary += $" Errors: {preview} [sig {sig:x8}]";
                }

                recordActivity(
                    actionable ? "janitor_sweep_attention" : "janitor_sweep",
                    summary,
                    null);
            }

            // Remember every activity key seen this sweep (recorded OR suppressed) so an
            // unchanged condition stays quiet next sweep, while a cleared one drops out and
            // re-logs if it recurs. Single-threaded (serialized by the SweepAsync gate).
            _lastSweepActivityKeys = currentSweepKeys;

            return result;
        }

        /// <summary>
        /// Read-only scan (task 248cc2ce): enumerate the parent dirs that have
        /// ever hosted a worktree, ask git which children are still registered,
        /// and return any empty children git no longer knows about — i.e. the
        /// de-registered-but-on-disk strands — WITHOUT deleting anything. Shares
        /// the same detection primitives as Pass 3 of <see cref="SweepAsync"/>;
        /// backs the on-demand stranded-dir count surface (REST + HUD) so
        /// reliability is observable rather than discovered by stumbling on an
        /// orphan dir. Best-effort: a group whose <c>git worktree list</c> fails
        /// is skipped (conservative — never reports a registered dir as stranded).
        /// </summary>
        /// <param name="maxStalenessMs">
        /// Accept a coalesced result this recent (task 36b0b9d5 item ②). 0 — the default,
        /// used by the explicit REST refresh endpoints — always scans, though it still
        /// JOINS any scan already in flight rather than starting a second one.
        /// </param>
        public Task<StrandedScanResult> ScanStrandedDirsAsync(int maxStalenessMs = 0)
            => _strandedScans.RunAsync(ScanStrandedDirsCoreAsync, maxStalenessMs);

        private async Task<StrandedScanResult> ScanStrandedDirsCoreAsync()
        {
            var result = new StrandedScanResult();
            var allPaths = _db.ListAllWorktreePaths();
            var groups = DeriveWorktreeGroups(allPaths, out var underivableParents);
            AppendLegacyParentsFromActiveRepos(groups);

            // Task e85eba13: a parent whose repo root can't be derived (unknown
            // layout, or .git gone at the candidate) is a couldn't-look — count
            // it as a skipped group so the scan degrades to 'partial' instead of
            // a silent authoritative-looking ok/0. Only when the parent still
            // exists on disk: a parent of a fully deleted repo has nothing left
            // to scan, and counting it would make every scan chronically partial
            // on old DB rows. The parent dir (not a repo root — deriving one is
            // exactly what failed) goes into SkippedGroupRepoRoots so per-project
            // attribution can containment-match it.
            foreach (var parent in underivableParents)
            {
                bool exists;
                try { exists = Directory.Exists(parent); }
                catch { exists = true; } // probe failure: assume present — report, don't hide
                if (!exists) continue;
                result.SkippedGroups++;
                result.SkippedGroupRepoRoots.Add(parent);
                Debug.WriteLine($"[WorktreeJanitor] ScanStrandedDirsAsync: repo root underivable for existing worktree parent {parent} — counted as skipped group");
            }

            foreach (var group in groups)
            {
                if (!Directory.Exists(group.ParentDir)) continue;
                if (!WorktreeLayout.IsLikelyGitRepoRoot(group.RepoRoot)) continue;

                HashSet<string> registered;
                try
                {
                    registered = await ListRegisteredWorktreePathsAsync(group.RepoRoot).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Conservative: skip the group rather than risk flagging a
                    // registered dir as stranded. But COUNT the skip + log it
                    // (task 248cc2ce): a skipped group makes the scan PARTIAL, and
                    // the caller must be able to tell "found none" from "couldn't
                    // look" — otherwise an empty result is a non-falsifiable zero.
                    result.SkippedGroups++;
                    result.SkippedGroupRepoRoots.Add(group.RepoRoot);
                    Debug.WriteLine($"[WorktreeJanitor] ScanStrandedDirsAsync skipped group {group.RepoRoot}: {ex.Message}");
                    continue;
                }

                // Materialize children with the scan's OWN guard (task 248cc2ce,
                // adversary run 2). The shared EnumerateChildren swallows enumeration
                // failures into an empty list — fine for Pass 3 (it has outer guards
                // and doesn't report completeness) but WRONG here: a swallowed failure
                // would be indistinguishable from a genuinely empty parent, letting a
                // failed scan read as status="ok"/count=0. Count the failure as a
                // skipped group instead so the result degrades to 'partial'.
                List<string> children;
                try
                {
                    children = new List<string>(Directory.EnumerateDirectories(group.ParentDir));
                }
                catch (Exception ex)
                {
                    result.SkippedGroups++;
                    result.SkippedGroupRepoRoots.Add(group.RepoRoot);
                    Debug.WriteLine($"[WorktreeJanitor] ScanStrandedDirsAsync child-enum failed for {group.ParentDir}: {ex.Message}");
                    continue;
                }

                foreach (var child in children)
                {
                    if (registered.Contains(NormalizePath(child))) continue;

                    // Child-shape gate (e85eba13): mirror Pass 3 — report only
                    // MT-shaped ids, so the API never advertises (and session-start
                    // never nags about) husks the janitor will refuse to remove.
                    if (!WorktreeLayout.IsWorktreeIdSegment(Path.GetFileName(child))) continue;

                    // Tri-state emptiness probe (task 248cc2ce, adversary run 3).
                    // The bare IsDirectoryEmpty swallows probe exceptions and returns
                    // false, which would silently drop a real (de-registered, empty)
                    // strand whose probe throws — leaving status="ok"/count=0. Here a
                    // probe FAILURE degrades the scan to 'partial' (same contract as a
                    // skipped group) so "ok" stays authoritative.
                    if (!TryIsDirectoryEmpty(child, out bool isEmpty))
                    {
                        result.SkippedGroups++;
                        result.SkippedGroupRepoRoots.Add(group.RepoRoot);
                        Debug.WriteLine($"[WorktreeJanitor] ScanStrandedDirsAsync empty-probe failed for {child}");
                        continue;
                    }
                    if (!isEmpty) continue;
                    result.Dirs.Add(child);
                }
            }

            return result;
        }

        /// <summary>
        /// Read-only scan (task 94356803): enumerate the pruned-worktree rows whose
        /// owning task is done and whose <c>task/{id}</c> branch STILL exists in git
        /// — i.e. the pending-merge findings Pass 2 flags to the activity feed — and
        /// return them WITHOUT attempting any merge. Backs the on-demand
        /// pending-merge surface (REST + session-start) so an unresolved finding is
        /// visible to the next agent booting on the project, not just to whoever
        /// happened to read the feed. Same falsifiability contract as
        /// <see cref="ScanStrandedDirsAsync"/>: a record that could not be checked
        /// (unresolvable project, git failure/timeout) increments
        /// <see cref="PendingMergeScanResult.SkippedRecords"/> and degrades the scan
        /// to partial — "found none" is never conflated with "couldn't look".
        /// </summary>
        /// <param name="getProjectPathForTask">Resolver: taskId → repo root, or null
        /// when the task's project can't be located (counted as a skipped record).</param>
        /// <param name="maxStalenessMs">
        /// Accept a coalesced result this recent (task 36b0b9d5 item ②). 0 — the default,
        /// used by the explicit REST refresh endpoints — always scans, though it still
        /// JOINS any scan already in flight rather than starting a second one.
        /// </param>
        /// <remarks>
        /// COALESCING CAVEAT (task 36b0b9d5 item ②): callers are coalesced on the scan
        /// TYPE, not on <paramref name="getProjectPathForTask"/> — a joiner receives the
        /// result produced with the FIRST caller's resolver. Safe today because both
        /// production call sites (session-start enrichment and GET /api/worktrees/pending-merges)
        /// pass the same <c>id =&gt; broker.TryGetProjectPathForTask(id)</c> lookup, so the
        /// resolvers are behaviourally identical. A future caller passing a resolver with
        /// DIFFERENT semantics must not rely on getting its own — key the coalescer or
        /// bypass it.
        /// </remarks>
        public Task<PendingMergeScanResult> ScanPendingMergesAsync(
            Func<string, string> getProjectPathForTask, int maxStalenessMs = 0,
            Func<string, string> getConfiguredTrunkForTask = null)
            => _pendingMergeScans.RunAsync(
                () => ScanPendingMergesCoreAsync(getProjectPathForTask, getConfiguredTrunkForTask), maxStalenessMs);

        private async Task<PendingMergeScanResult> ScanPendingMergesCoreAsync(
            Func<string, string> getProjectPathForTask,
            Func<string, string> getConfiguredTrunkForTask)
        {
            var result = new PendingMergeScanResult();

            List<MCPServer.Models.TaskWorktree> prunedDone;
            try
            {
                prunedDone = _db.ListPrunedWorktreesForDoneTasks();
            }
            catch (Exception ex)
            {
                // Couldn't even enumerate — the scan is partial-with-nothing, not "ok, none".
                result.SkippedRecords++;
                Debug.WriteLine($"[WorktreeJanitor] ScanPendingMergesAsync list failed: {ex.Message}");
                return result;
            }

            // A task can have multiple worktree rows (per-agent); report each live
            // (taskId, branch) pair once.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Per-scan cache of task/* branch names per repo root (task 1ce9ddaf):
            // one `git for-each-ref` per DISTINCT repo replaces one `git branch
            // --list` subprocess per record. At 228 pruned-done records the old
            // shape cost ~40s of sequential process spawns on every caller — and
            // this scan runs inline in POST /api/session-lineage/register, whose
            // clients abandon the request at 15s. A repo whose batch listing
            // fails or times out lands in failedRepos: every one of its records
            // counts as skipped (scan degrades to 'partial'), preserving the
            // timeout-is-retry-later-not-gone-evidence contract.
            var taskBranchesByRepo = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var failedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Per-scan cache of the MERGED branch set per repo (task 0d7c3446). Same
            // batching shape and the same reason as taskBranchesByRepo above: one
            // `git for-each-ref --merged <trunk>` per DISTINCT repo, never one ancestry
            // probe per record. A naive per-record `merge-base --is-ancestor` would
            // reintroduce exactly the ~40s-at-228-records shape that batching removed,
            // inside a scan that runs inline in a request abandoned at 15s.
            var mergedBranchesByRepo = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in prunedDone)
            {
                try
                {
                    string projectPath = getProjectPathForTask?.Invoke(record.TaskId);
                    if (string.IsNullOrEmpty(projectPath))
                    {
                        result.SkippedRecords++;
                        result.SkippedTaskIds.Add(record.TaskId);
                        continue;
                    }

                    if (!seen.Add(record.TaskId + "|" + record.BranchName)) continue;

                    string repoKey = NormalizePath(projectPath);
                    if (failedRepos.Contains(repoKey))
                    {
                        result.SkippedRecords++;
                        result.SkippedTaskIds.Add(record.TaskId);
                        continue;
                    }

                    bool branchExists;
                    if (record.BranchName != null && record.BranchName.StartsWith("task/", StringComparison.Ordinal))
                    {
                        if (!taskBranchesByRepo.TryGetValue(repoKey, out var taskBranches))
                        {
                            try
                            {
                                taskBranches = await ListTaskBranchesAsync(projectPath).ConfigureAwait(false);
                                taskBranchesByRepo[repoKey] = taskBranches;
                            }
                            catch (Exception ex)
                            {
                                failedRepos.Add(repoKey);
                                result.SkippedRecords++;
                                result.SkippedTaskIds.Add(record.TaskId);
                                Debug.WriteLine($"[WorktreeJanitor] ScanPendingMergesAsync branch listing failed for {projectPath}: {ex.Message}");
                                continue;
                            }
                        }

                        branchExists = taskBranches.Contains(record.BranchName);
                    }
                    else
                    {
                        // Non-canonical branch name — outside the refs/heads/task/
                        // namespace the batch listing covers; keep the per-record probe.
                        branchExists = await BranchExistsAsync(projectPath, record.BranchName).ConfigureAwait(false);
                    }

                    if (!branchExists) continue;

                    // ANCESTRY GATE (task 0d7c3446). "The branch still exists" and "the
                    // work never landed" are DIFFERENT FACTS, and until this gate the scan
                    // reported the first as if it were the second. Every branch that was
                    // merged without being deleted — a fast-forward push, a manual merge, a
                    // failed `branch -d` — was reported as unmerged forever, because nothing
                    // in the system ever deletes such a branch. Measured precision on the
                    // reporting project when this was found: 1 finding, 1 false positive.
                    if (!mergedBranchesByRepo.TryGetValue(repoKey, out var mergedBranches))
                    {
                        // Configured git_default_branch first, detection second — the same
                        // order the merge path uses. Detection ALONE resolves nothing on the
                        // repos configuration exists to serve, which would skip every record
                        // and leave the scan permanently partial.
                        string trunk = await GitTrunkResolver.ResolveAsync(
                            projectPath, getConfiguredTrunkForTask?.Invoke(record.TaskId)).ConfigureAwait(false);

                        // Unresolvable trunk is NOT "merged" and NOT "pending" — it is
                        // "could not look". Resolving it either way would trade this
                        // ticket's noise bug for a silence bug: the genuinely stranded
                        // branch would stop being reported at all, worktree already pruned.
                        if (string.IsNullOrWhiteSpace(trunk))
                        {
                            failedRepos.Add(repoKey);
                            result.SkippedRecords++;
                            result.SkippedTaskIds.Add(record.TaskId);
                            Debug.WriteLine($"[WorktreeJanitor] ScanPendingMergesAsync could not resolve trunk for {projectPath} — records skipped, scan partial");
                            continue;
                        }

                        try
                        {
                            mergedBranches = await ListMergedBranchesAsync(projectPath, trunk).ConfigureAwait(false);
                            mergedBranchesByRepo[repoKey] = mergedBranches;
                        }
                        catch (Exception ex)
                        {
                            // Timeout or git failure — retry-later, never evidence either way.
                            failedRepos.Add(repoKey);
                            result.SkippedRecords++;
                            result.SkippedTaskIds.Add(record.TaskId);
                            Debug.WriteLine($"[WorktreeJanitor] ScanPendingMergesAsync merged listing failed for {projectPath}: {ex.Message}");
                            continue;
                        }
                    }

                    var info = new PendingMergeInfo
                    {
                        TaskId = record.TaskId,
                        BranchName = record.BranchName,
                        RepoRoot = projectPath,
                    };

                    // Alive AND already in trunk: the work landed and only the branch is
                    // left over. Reported separately and quietly — it is a tidy-up, not the
                    // "your commits are stranded" alarm, and conflating the two is what
                    // discredited the alarm.
                    if (mergedBranches.Contains(record.BranchName))
                    {
                        result.LeftoverBranches.Add(info);
                    }
                    else
                    {
                        result.Items.Add(info);
                    }
                }
                catch (Exception ex)
                {
                    // Timeout or git failure — retry-later territory, count as skipped.
                    result.SkippedRecords++;
                    result.SkippedTaskIds.Add(record.TaskId);
                    Debug.WriteLine($"[WorktreeJanitor] ScanPendingMergesAsync check failed for {record.TaskId}: {ex.Message}");
                }
            }

            return result;
        }

        /// <summary>
        /// Group a list of worktree paths by their parent directory and derive
        /// the corresponding repo root for each group via
        /// <see cref="WorktreeLayout.DeriveRepoRootFromParent"/>. Paths whose
        /// parent doesn't match either layout (or whose derived repo root
        /// isn't a git repo) are skipped.
        /// </summary>
        internal static List<WorktreeGroup> DeriveWorktreeGroups(IEnumerable<string> worktreePaths)
            => DeriveWorktreeGroups(worktreePaths, out _);

        /// <summary>
        /// Overload with dropped-parent accounting (task e85eba13). A parent dir
        /// whose repo-root derivation fails is a "couldn't look", not a "found
        /// none": before this overload existed, such parents silently vanished
        /// here — BEFORE any group was formed — so neither Pass 3 nor
        /// <see cref="ScanStrandedDirsAsync"/> ever visited them, no skip counter
        /// fired, and the stranded scan reported an authoritative-looking
        /// ok/0/0 while real strands sat on disk (that is exactly how the
        /// <c>.claude/worktrees</c> layout blindness stayed invisible). Callers
        /// that report scan completeness MUST surface
        /// <paramref name="underivableParents"/>; kept side-effect-free (no
        /// <c>Directory.Exists</c> probe here) so it stays a pure, testable
        /// derivation — callers decide whether a missing-on-disk parent is worth
        /// reporting.
        /// </summary>
        internal static List<WorktreeGroup> DeriveWorktreeGroups(IEnumerable<string> worktreePaths, out List<string> underivableParents)
        {
            var groups = new Dictionary<string, WorktreeGroup>(StringComparer.OrdinalIgnoreCase);
            var dropped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            underivableParents = new List<string>();
            if (worktreePaths == null) return new List<WorktreeGroup>();

            foreach (var p in worktreePaths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;

                string parentDir;
                try
                {
                    parentDir = Path.GetDirectoryName(p);
                }
                catch
                {
                    continue;
                }
                if (string.IsNullOrEmpty(parentDir)) continue;

                string key = NormalizePath(parentDir);
                if (groups.ContainsKey(key) || dropped.ContainsKey(key)) continue;

                string repoRoot = WorktreeLayout.DeriveRepoRootFromParent(parentDir);
                if (string.IsNullOrEmpty(repoRoot))
                {
                    dropped[key] = parentDir;
                    continue;
                }

                groups[key] = new WorktreeGroup { ParentDir = parentDir, RepoRoot = repoRoot };
            }

            underivableParents.AddRange(dropped.Values);
            return new List<WorktreeGroup>(groups.Values);
        }

        /// <summary>
        /// Cycle-2 fix: after the migration service rewrites legacy paths to
        /// the new layout, the DB no longer references legacy sibling parents.
        /// For every repo root represented in the current group set, check if
        /// a sibling <c>{repoName}-worktrees</c> dir still exists on disk and
        /// add it as an additional group so orphan empty dirs left behind in
        /// the pre-migration parent get cleaned up. No-op when no repo roots
        /// have been derived yet (e.g. empty DB).
        /// </summary>
        internal static void AppendLegacyParentsFromActiveRepos(List<WorktreeGroup> groups)
        {
            if (groups == null || groups.Count == 0) return;

            var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var repoRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                if (!string.IsNullOrEmpty(g.ParentDir)) existingKeys.Add(NormalizePath(g.ParentDir));
                if (!string.IsNullOrEmpty(g.RepoRoot)) repoRoots.Add(g.RepoRoot);
            }

            foreach (var repoRoot in repoRoots)
            {
                string legacyParent = WorktreeLayout.DeriveLegacyParentForRepo(repoRoot);
                if (string.IsNullOrEmpty(legacyParent)) continue;
                if (!Directory.Exists(legacyParent)) continue;
                if (existingKeys.Contains(NormalizePath(legacyParent))) continue;

                groups.Add(new WorktreeGroup { ParentDir = legacyParent, RepoRoot = repoRoot });
                existingKeys.Add(NormalizePath(legacyParent));
            }
        }

        private static async Task<HashSet<string>> ListRegisteredWorktreePathsAsync(string repoRoot)
        {
            var result = await GitExec.RunAsync(repoRoot, "worktree", "list", "--porcelain").ConfigureAwait(false);
            // A timed-out `git worktree list` yields NO reliable registered-path
            // set. Treating that empty set as authoritative would make Pass 3 see
            // every on-disk worktree as unregistered (stranded) and rmdir it. Throw
            // a distinct TimeoutException so the caller's conservative catch skips
            // this group and retries next sweep — timeout is retry-later, NOT
            // stranded-worktree evidence.
            if (result.TimedOut)
            {
                throw new TimeoutException($"git worktree list timed out for {repoRoot} — retry next sweep");
            }
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"git worktree list exit {result.ExitCode}: {result.Stderr.Trim()}");
            }

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in result.Stdout.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    paths.Add(NormalizePath(line.Substring("worktree ".Length).Trim()));
                }
            }
            return paths;
        }

        private static IEnumerable<string> EnumerateChildren(string parentDir)
        {
            try
            {
                // Materialize EAGERLY (task 248cc2ce). Directory.EnumerateDirectories
                // is lazy: a deferred MoveNext() inside the caller's foreach can throw
                // IOException/DirectoryNotFoundException if a child is deleted mid-walk
                // (e.g. Pass 3's own Directory.Delete, or a concurrent ScanStrandedDirsAsync).
                // Forcing the read here means that throw is caught by this try and yields
                // an empty set, instead of escaping into a caller that may lack an outer
                // guard (the read-only scan did).
                return new List<string>(Directory.EnumerateDirectories(parentDir));
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static bool IsDirectoryEmpty(string dir)
        {
            try
            {
                using var en = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
                return !en.MoveNext();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Tri-state emptiness probe (task 248cc2ce): returns <c>true</c> when the
        /// probe succeeded (with the answer in <paramref name="isEmpty"/>) and
        /// <c>false</c> when the probe itself failed (transient IO/access/race).
        /// Unlike <see cref="IsDirectoryEmpty"/> — whose swallow-to-<c>false</c> is
        /// the safe choice for Pass 3's DELETE (a probe failure means "don't
        /// delete") — the read-only scan must NOT treat a probe failure as
        /// "non-empty", or it would silently drop a real strand from the count
        /// while reporting <c>status="ok"</c>. The scan uses this to degrade to
        /// <c>partial</c> on probe failure instead.
        /// </summary>
        private static bool TryIsDirectoryEmpty(string dir, out bool isEmpty)
        {
            try
            {
                using var en = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
                isEmpty = !en.MoveNext();
                return true;
            }
            catch
            {
                isEmpty = false;
                return false;
            }
        }

        private static string NormalizePath(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            try
            {
                return Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return p.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
            }
        }

        /// <summary>
        /// Internal pairing of a worktree parent directory with the repo root
        /// whose <c>git worktree list</c> output should be consulted.
        /// </summary>
        internal class WorktreeGroup
        {
            public string ParentDir { get; set; }

            public string RepoRoot { get; set; }
        }

        /// <summary>
        /// Batched branch listing (task 1ce9ddaf): every <c>refs/heads/task/</c>
        /// branch name of one repo in a single subprocess, so callers checking
        /// many records against the same repo don't pay one process spawn per
        /// record. Same contract as <see cref="BranchExistsAsync"/>: a timeout
        /// throws — retry-later, never evidence that branches are gone.
        /// </summary>
        /// <remarks>
        /// Formats with <c>%(refname)</c> and strips <c>refs/heads/</c> in
        /// <see cref="ParseBranchNames"/> (task 36b0b9d5 item ③, from 1ce9ddaf's Run-1
        /// debugger LOW). <c>%(refname:short)</c> was ambiguous: it shortens
        /// <c>refs/heads/task/foo</c> to <c>task/foo</c> only while nothing else claims
        /// that name, and a tag <c>refs/tags/task/foo</c> makes git emit
        /// <c>heads/task/foo</c> instead — whereupon the set lookup misses and a LIVE
        /// branch reads as GONE, silently dropping its pending-merge finding.
        /// <c>%(refname)</c> is unambiguous by construction, so the parse no longer
        /// depends on what else happens to exist in the repo.
        /// </remarks>
        private static async Task<HashSet<string>> ListTaskBranchesAsync(string repoRoot)
        {
            var result = await GitExec.RunAsync(repoRoot, "for-each-ref", "--format=%(refname)", "refs/heads/task/").ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw new TimeoutException($"git for-each-ref timed out for {repoRoot} — retry next sweep");
            }
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"git for-each-ref exit {result.ExitCode}: {result.Stderr.Trim()}");
            }
            return ParseBranchNames(result.Stdout);
        }

        /// <summary>
        /// Parse <c>git for-each-ref --format=%(refname)</c> output into a branch-name
        /// set, stripping the fully-qualified <c>refs/heads/</c> prefix so the entries
        /// match the plain <c>task/{id}</c> names the worktree records carry. Ordinal
        /// comparison — git ref names are case-sensitive. Internal for direct test coverage.
        /// </summary>
        /// <remarks>
        /// Only a LEADING <c>refs/heads/</c> is removed, and only once, so a branch whose
        /// own name happens to embed that string keeps it. Lines without the prefix are
        /// passed through unchanged — a defensive no-op that also keeps this tolerant of
        /// already-short input. See <see cref="ListTaskBranchesAsync"/> for why the
        /// format is <c>%(refname)</c> rather than <c>%(refname:short)</c> (task 36b0b9d5 ③).
        /// </remarks>
        internal static HashSet<string> ParseBranchNames(string stdout)
        {
            const string FullyQualifiedPrefix = "refs/heads/";

            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(stdout)) return set;
            foreach (var line in stdout.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim();
                if (name.StartsWith(FullyQualifiedPrefix, StringComparison.Ordinal))
                {
                    name = name.Substring(FullyQualifiedPrefix.Length);
                }

                if (name.Length > 0) set.Add(name);
            }
            return set;
        }

        /// <summary>
        /// Every local branch already contained in <paramref name="trunk"/>, in one
        /// subprocess per repo (task 0d7c3446). Membership in this set is the scan's
        /// ancestry oracle: a branch in it has landed, a branch absent from it has not.
        /// </summary>
        /// <remarks>
        /// <para>Same contract as <see cref="ListTaskBranchesAsync"/>: a timeout or a
        /// non-zero exit THROWS. Neither is evidence of anything, and returning an empty
        /// set would silently report every branch in the repo as unmerged.</para>
        /// <para><b>Scoped to <c>refs/heads/</c>, not <c>refs/heads/task/</c></b>, which is
        /// deliberate and not a copy-paste slip from the sibling listing. Records whose
        /// branch name is outside the task namespace take the per-record existence probe,
        /// and a task-scoped merged set could never contain them — so every one of them
        /// would test as "not merged" and be reported forever, recreating this ticket's
        /// exact false positive for that class of record.</para>
        /// <para>A trunk that is not a resolvable ref makes git exit non-zero, which throws
        /// and skips the record. That is the intended fail-closed outcome: a configured
        /// git_default_branch naming a branch that does not exist here is a configuration
        /// error, and guessing past it is how the wrong-branch class of bug starts.</para>
        /// </remarks>
        private static async Task<HashSet<string>> ListMergedBranchesAsync(string repoRoot, string trunk)
        {
            var result = await GitExec.RunAsync(
                repoRoot, "for-each-ref", "--format=%(refname)", "--merged", trunk, "refs/heads/").ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw new TimeoutException($"git for-each-ref --merged timed out for {repoRoot} — retry next sweep");
            }
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"git for-each-ref --merged exit {result.ExitCode}: {result.Stderr.Trim()}");
            }
            return ParseBranchNames(result.Stdout);
        }

        private static async Task<bool> BranchExistsAsync(string repoRoot, string branchName)
        {
            var result = await GitExec.RunAsync(repoRoot, "branch", "--list", branchName).ConfigureAwait(false);
            // A timed-out branch check is NOT a "branch is gone" signal — returning
            // false would let Pass 2 mishandle a still-alive branch. Throw so the
            // per-record catch skips this record and retries next sweep.
            if (result.TimedOut)
            {
                throw new TimeoutException($"git branch --list timed out for {branchName} — retry next sweep");
            }
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout);
        }

    }

    /// <summary>
    /// Outcome of a single janitor sweep.
    /// </summary>
    public class JanitorResult
    {
        public int ReconciledMissing { get; set; }

        public List<string> PendingMerges { get; } = new List<string>();

        /// <summary>Pass 3 — count of empty orphan dirs rmdir'd this sweep.</summary>
        public int OrphansRemoved { get; set; }

        /// <summary>Pass 2 — count of pending merges recovered (merged + branch deleted) this sweep (task d75d7d6e).</summary>
        public int MergesRecovered { get; set; }

        /// <summary>Cycle-3 — count of deferred prunes successfully retried this sweep.</summary>
        public int DeferredPrunesCompleted { get; set; }

        /// <summary>
        /// Task 248cc2ce — point-in-time count of empty, de-registered-but-on-disk
        /// worktree dirs that Pass 3 found but could NOT rmdir this sweep (a handle
        /// is still held — commonly a subagent cwd or AV). These are strands that
        /// are not self-healing this round; a non-zero value persisting across
        /// sweeps is the observable signal that something is wedged.
        /// </summary>
        public int StrandedDirsRemaining { get; set; }

        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Result of <see cref="WorktreeJanitorService.ScanStrandedDirsAsync"/> (task
    /// 248cc2ce). A POINT-IN-TIME, read-only view distinct from
    /// <see cref="JanitorResult.StrandedDirsRemaining"/> (which is a per-sweep
    /// count of dirs Pass 3 tried and failed to rmdir). <see cref="Dirs"/> is the
    /// set of empty, de-registered-but-on-disk worktree dirs currently visible.
    /// <see cref="SkippedGroups"/> counts repo groups skipped because EITHER their
    /// <c>git worktree list</c> OR their child-directory enumeration failed; when
    /// &gt; 0 the scan is <see cref="Complete"/> ==
    /// false (PARTIAL), so a caller must NOT read an empty <see cref="Dirs"/> as a
    /// trustworthy "no strands" — the whole falsifiability point is to never
    /// conflate "found none" with "couldn't look".
    /// </summary>
    public class StrandedScanResult
    {
        public List<string> Dirs { get; } = new List<string>();

        public int SkippedGroups { get; set; }

        /// <summary>
        /// Repo roots of the skipped groups (pipeline Run-1 debugger MEDIUM): every
        /// skip in this scan belongs to a concrete repo group, so a per-project
        /// consumer can attribute partiality to its own repo instead of inheriting
        /// every other repo's failures.
        /// </summary>
        public List<string> SkippedGroupRepoRoots { get; } = new List<string>();

        public bool Complete => SkippedGroups == 0;
    }

    /// <summary>
    /// One live pending-merge finding from
    /// <see cref="WorktreeJanitorService.ScanPendingMergesAsync"/>: a done task
    /// whose <see cref="BranchName"/> still exists in git at <see cref="RepoRoot"/>.
    /// </summary>
    public class PendingMergeInfo
    {
        public string TaskId { get; set; }

        public string BranchName { get; set; }

        public string RepoRoot { get; set; }
    }

    /// <summary>
    /// Result of <see cref="WorktreeJanitorService.ScanPendingMergesAsync"/> (task
    /// 94356803). Same falsifiability contract as <see cref="StrandedScanResult"/>:
    /// <see cref="SkippedRecords"/> counts rows that could not be checked
    /// (unresolvable project, git failure/timeout, or a failed enumeration); when
    /// &gt; 0 the scan is <see cref="Complete"/> == false (PARTIAL) and an empty
    /// <see cref="Items"/> must not be read as a trustworthy "no pending merges".
    /// </summary>
    public class PendingMergeScanResult
    {
        public List<PendingMergeInfo> Items { get; } = new List<PendingMergeInfo>();

        public int SkippedRecords { get; set; }

        /// <summary>
        /// Task ids of the skipped records (pipeline Run-1 debugger MEDIUM: lets a
        /// per-project consumer attribute partiality to ITS project instead of
        /// inheriting every other project's failures). A skipped enumeration (the
        /// whole listing failed) has no task id — that skip is attributable to no
        /// one and every project must treat the scan as partial.
        /// </summary>
        public List<string> SkippedTaskIds { get; } = new List<string>();

        /// <summary>
        /// Branches that are alive but ALREADY CONTAINED IN TRUNK (task 0d7c3446) —
        /// the work landed and only the branch is left over. Kept separate from
        /// <see cref="Items"/> on purpose: these are a tidy-up, not the "commits are
        /// stranded behind a pruned worktree" alarm, and reporting them as that alarm
        /// is what gave the check 0% precision and taught readers to ignore it.
        /// </summary>
        public List<PendingMergeInfo> LeftoverBranches { get; } = new List<PendingMergeInfo>();

        public bool Complete => SkippedRecords == 0;
    }
}
