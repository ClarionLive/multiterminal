using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// REST endpoints for session lineage — importing session transcripts,
    /// querying session chains, and full-text searching across session messages.
    /// </summary>
    [ApiController]
    [Route("api/session-lineage")]
    public class SessionLineageController : ControllerBase
    {
        /// <summary>
        /// Hard budget for the janitor-findings enrichment inside POST register
        /// (task 1ce9ddaf). Registration must respond well inside the MCP
        /// client's 15s call timeout regardless of how expensive the janitor
        /// scans have grown; findings are advisory and degrade to
        /// status="unavailable" on overrun.
        /// </summary>
        private const int JanitorFindingsBudgetMs = 3000;

        private readonly MessageBroker _broker;

        public SessionLineageController(MessageBroker broker)
        {
            _broker = broker;
        }

        // Centralized service accessor — returns null when the service hasn't been wired yet.
        private SessionLineageService GetService() => _broker.SessionLineageService;

        private IActionResult ServiceUnavailable()
            => Problem(detail: "SessionLineageService is not available", statusCode: 503);

        /// <summary>
        /// Import a Claude Code session JSONL file and link it to a kanban task.
        /// </summary>
        [HttpPost("import")]
        public IActionResult ImportSession([FromBody] ImportSessionRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.SessionFilePath))
                return Problem(detail: "sessionFilePath is required", statusCode: 400);

            if (string.IsNullOrWhiteSpace(request.TaskId))
                return Problem(detail: "taskId is required", statusCode: 400);

            if (string.IsNullOrWhiteSpace(request.AgentName))
                return Problem(detail: "agentName is required", statusCode: 400);

            // Guard against path traversal — only allow files within the projects directory of a
            // configured Claude profile (ticket c8ee0eec: any profile, since this request names no pane
            // or project to take one from). The roots come from MT's settings, never from the request.
            if (!ClaudeProfileDataRoots.IsUnderAnyRoot(request.SessionFilePath, "projects", out _))
                return Problem(detail: "sessionFilePath must be within the Claude projects directory", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var result = service.ImportSession(
                request.SessionFilePath,
                request.TaskId,
                request.AgentName,
                request.ParentSessionId,
                request.SessionType
            );

            if (!result.Success)
                return Problem(detail: result.Error, statusCode: 400);

            return Ok(new
            {
                sessionId = result.SessionId,
                messageCount = result.MessageCount
            });
        }

        /// <summary>
        /// Get all session lineage records for a task, newest first.
        /// </summary>
        [HttpGet("task/{taskId}/sessions")]
        public IActionResult GetSessionsByTask(string taskId)
        {
            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var sessions = service.GetSessionsByTask(taskId);
            return Ok(sessions);
        }

        /// <summary>
        /// Get the full lineage chain for a session, ordered root to leaf.
        /// Walks parent_session_id links to reconstruct agent cycling history.
        /// </summary>
        [HttpGet("{sessionId}/chain")]
        public IActionResult GetSessionChain(string sessionId)
        {
            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var chain = service.GetSessionLineage(sessionId);
            return Ok(chain);
        }

        /// <summary>
        /// Incrementally sync sessions from a Claude project folder.
        /// Skips already-imported sessions for fast re-sync.
        /// </summary>
        [HttpPost("sync")]
        public IActionResult SyncSessions([FromBody] SyncSessionsRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.ClaudeProjectPath))
                return Problem(detail: "claudeProjectPath is required", statusCode: 400);

            // Guard against path traversal: a folder inside the projects directory of a configured
            // Claude profile (any profile; see ImportSession).
            if (!ClaudeProfileDataRoots.IsUnderAnyRoot(request.ClaudeProjectPath, "projects", out _))
                return Problem(detail: "claudeProjectPath must be within the Claude projects directory", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var result = service.SyncNewSessions(
                request.ClaudeProjectPath,
                request.AgentName ?? "Unknown",
                request.TaskId ?? "__unlinked__"
            );

            return Ok(new
            {
                imported = result.Imported,
                skipped = result.Skipped,
                failed = result.Failed,
                total = result.Total
            });
        }

        /// <summary>
        /// On-demand sync for a project by filesystem path (resolves to Claude project folder).
        /// Called by /clear handler to ensure the previous session's lineage is imported
        /// before the new session queries for it.
        /// </summary>
        [HttpPost("sync-project")]
        public IActionResult SyncProject([FromBody] SyncProjectRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.ProjectPath))
                return Problem(detail: "projectPath is required", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            // The terminal's own Claude profile when a live terminal is registered under that name, else
            // the folder decision (ticket c8ee0eec item 33).
            string claudeFolder = SessionLineageService.GetClaudeProjectFolderForAgent(request.ProjectPath, request.TerminalName);
            if (claudeFolder == null)
                return Problem(detail: "Claude project folder not found for the given path", statusCode: 404);

            var result = service.SyncNewSessions(claudeFolder, request.TerminalName ?? "Unknown");
            return Ok(new
            {
                imported = result.Imported,
                skipped = result.Skipped,
                failed = result.Failed,
                total = result.Total
            });
        }

        /// <summary>
        /// Returns the most recent session for a project folder.
        /// If the session has no cached summary, also returns the last 10 assistant messages
        /// so the caller can generate a summary lazily.
        /// </summary>
        [HttpGet("latest")]
        public IActionResult GetLatestSession(
            [FromQuery] string projectPath,
            [FromQuery] string agentName = null,
            [FromQuery] string excludeSessionId = null,
            [FromQuery] int skip = 0)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return Problem(detail: "projectPath is required", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var session = service.GetMostRecentSessionForProject(projectPath, agentName, excludeSessionId, skip);
            if (session == null)
                return Problem(detail: "No session found for the given project path", statusCode: 404);

            // Only fetch recent messages when there is no cached summary
            IList<object> recentMessages = null;
            if (string.IsNullOrEmpty(session.Summary))
            {
                var msgs = service.GetRecentSessionMessages(session.SessionId, limit: 10);
                recentMessages = msgs.Cast<object>().ToList();
            }

            return Ok(new
            {
                session,
                summary = session.Summary,
                recentMessages
            });
        }

        /// <summary>
        /// Returns sessions that have no cached summary for a given project path.
        /// Used by agents to batch-generate summaries at session start.
        /// </summary>
        [HttpGet("unsummarized")]
        public IActionResult GetUnsummarizedSessions(
            [FromQuery] string projectPath,
            [FromQuery] int limit = 10)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return Problem(detail: "projectPath is required", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var sessions = service.GetUnsummarizedSessions(projectPath, limit);
            return Ok(new
            {
                sessions,
                count = sessions.Count
            });
        }

        /// <summary>
        /// Saves a generated summary to a session lineage record.
        /// </summary>
        [HttpPut("{sessionId}/summary")]
        public IActionResult UpdateSessionSummary(string sessionId, [FromBody] UpdateSessionSummaryRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Summary))
                return Problem(detail: "summary is required", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            int rows = service.UpdateSessionSummary(sessionId, request.Summary);
            if (rows == 0)
                return Problem(detail: $"Session '{sessionId}' not found", statusCode: 404);

            return Ok();
        }

        /// <summary>
        /// Full-text search across session messages.
        /// Uses SQLite FTS5 when available, falls back to LIKE search.
        /// </summary>
        [HttpGet("search")]
        public IActionResult SearchSessionHistory(
            [FromQuery] string taskId,
            [FromQuery] string query,
            [FromQuery] string role,
            [FromQuery] string agentName,
            [FromQuery] int limit = 50)
        {
            if (string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(query))
                return Problem(detail: "At least one of taskId or query is required", statusCode: 400);

            if (limit <= 0 || limit > 1000) limit = 1000;

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var results = service.SearchSessionMessages(
                taskId: taskId,
                query: query,
                role: role,
                agentName: agentName,
                limit: limit
            );

            return Ok(new
            {
                results,
                totalCount = results.Count
            });
        }

        /// <summary>
        /// Backfills heuristic summaries. Without ?regenerate=true, only fills null/empty summaries.
        /// With ?regenerate=true, also overwrites existing summaries that match known-junk patterns
        /// (tool-result echoes, hook markers, trace prefixes).
        /// </summary>
        [HttpPost("backfill-summaries")]
        public IActionResult BackfillSummaries([FromQuery] bool regenerate = false)
        {
            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            int updated = service.BackfillSummaries(regenerate);
            return Ok(new { updated, regenerate });
        }

        /// <summary>
        /// Registers a new session as 'open' in the lifecycle pipeline.
        /// Also closes any previous 'open' sessions for the same agent+project.
        /// Call this at session start before any JSONL processing.
        /// </summary>
        [HttpPost("register")]
        public async System.Threading.Tasks.Task<IActionResult> RegisterSession([FromBody] RegisterSessionRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.SessionId))
                return Problem(detail: "sessionId is required", statusCode: 400);
            if (string.IsNullOrWhiteSpace(request?.AgentName))
                return Problem(detail: "agentName is required", statusCode: 400);

            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            // Task a5ac5f71: during MT startup, bulk indexers can hold the multiterminal.db write
            // lock past the 5s busy_timeout, so this write can lose the race and throw SQLITE_BUSY.
            // The write is idempotent (CloseOpenSessions is an UPDATE, SaveSessionLineage an upsert
            // keyed by session_id), so a bounded retry converts a transient loss into a slightly
            // slower success. If the retries are exhausted, answer 503 + Retry-After — registration
            // is the session-lifecycle entry point, and an unhandled 500 here reads as a broken
            // endpoint when the truth is "briefly contended, try again".
            SessionLineageRecord record;
            try
            {
                record = await SqliteBusyRetry.ExecuteAsync(
                    "RestApi POST /api/session-lineage/register",
                    () => service.RegisterSession(request.SessionId, request.AgentName, request.ProjectPath))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (WriteContentionDiagnostics.IsBusyException(ex))
            {
                Response.Headers.RetryAfter = "2";
                return Problem(
                    detail: "The registration write lost the database lock race (SQLITE_BUSY) even after retries — "
                        + "the database is briefly contended, most likely by startup indexing. Retry shortly.",
                    statusCode: 503);
            }

            if (record == null)
                return Problem(detail: "Failed to register session", statusCode: 500);

            // Task 94356803: surface the registering project's unresolved janitor
            // findings (pending merges, stranded worktree dirs) at session start, so
            // the next agent booting on an affected project sees them even if the
            // inbox alert scrolled by. Best-effort and null when the folder doesn't
            // resolve to a registered project — never blocks registration.
            //
            // Task 1ce9ddaf: "never blocks" is enforced with a hard budget. The
            // scans shell git per repo and their cost grows with board history —
            // unbudgeted they held this response ~43s at 228 pruned-done records
            // while every client abandoned the call at 15s (the registration DB
            // write above had already committed, so retries looked like an
            // endpoint wedge). On overrun the response ships status="unavailable"
            // (couldn't look ≠ nothing found, same tri-state as /stranded) and
            // the scan finishes in the background with its duration logged so
            // cost drift stays visible.
            // Task 36b0b9d5: the enrichment is passed as a FACTORY, not as an
            // already-invoked task. Invoking it here would run its synchronous
            // prologue (project enumeration + the ListPrunedWorktreesForDoneTasks
            // read, which now takes LockConn behind a5ac5f71's write gate) BEFORE
            // the budget clock starts — the budget would bound only the awaited
            // tail while the response still blew the client's 15s timeout.
            var findingsStopwatch = System.Diagnostics.Stopwatch.StartNew();
            var (janitorFindings, findingsTimedOut, findingsTask) = await RaceJanitorFindingsAsync(
                () => BuildJanitorFindingsAsync(request.ProjectPath), JanitorFindingsBudgetMs).ConfigureAwait(false);
            if (findingsTimedOut)
            {
                _ = findingsTask.ContinueWith(
                    t =>
                    {
                        findingsStopwatch.Stop();

                        // The faulted arm is DEAD TODAY and deliberately kept (task
                        // 36b0b9d5 item ⑤, 1ce9ddaf code-reviewer NIT). BuildJanitorFindingsAsync
                        // wraps its entire body in try/catch and returns the unavailable
                        // marker, so this task cannot fault as currently written.
                        //
                        // Kept rather than dropped because the shape around it changed:
                        // the enrichment is now invoked through a factory dispatched on
                        // Task.Run (item ①) and reaches the janitor through a coalescer
                        // (item ②), so a later edit that moves any work outside that
                        // try/catch makes this arm live. If it were dropped, that edit
                        // would silently log "completed" for a fault — a wrong log line
                        // is worse than an unused branch. SessionLineageRegisterRaceTests
                        // .FactoryThrowingSynchronously_PropagatesRatherThanBeingSwallowed
                        // pins the surrounding behaviour.
                        string outcome = t.IsFaulted ? $"faulted: {t.Exception?.GetBaseException().Message}" : "completed";
                        _broker?.DebugLogService?.Warning(
                            "SessionLineageController",
                            $"janitor findings exceeded the {JanitorFindingsBudgetMs}ms register budget ({outcome} after {findingsStopwatch.ElapsedMilliseconds}ms) — response shipped status=unavailable");
                    },
                    System.Threading.Tasks.TaskScheduler.Default);
            }

            return Ok(new
            {
                sessionId = record.SessionId,
                processingStatus = record.ProcessingStatus,
                message = "Session registered as 'open'. Previous sessions for this agent closed.",
                janitorFindings,
            });
        }

        /// <summary>
        /// Race the janitor-findings enrichment against its budget (task 1ce9ddaf).
        /// Returns the findings when they arrive in time; on overrun returns the
        /// <c>status="unavailable"</c> tri-state marker ("couldn't look", never a
        /// clean-looking null) with <c>TimedOut=true</c>, plus the still-running
        /// task so the caller can observe it. No CancellationTokenSource — the
        /// abandoned <see cref="System.Threading.Tasks.Task.Delay(int)"/> on the
        /// success path rides the shared timer queue (ratified Option A pattern,
        /// task b840ddee). Internal + static for direct test coverage without a broker.
        /// </summary>
        /// <remarks>
        /// TAKES A FACTORY, NOT A TASK (task 36b0b9d5 item ①, from 1ce9ddaf's Run-1
        /// adversary MEDIUM). A C# async method runs SYNCHRONOUSLY until its first
        /// incomplete await, so the previous <c>Task&lt;object&gt;</c> parameter forced
        /// the caller to execute the enrichment's whole synchronous prologue —
        /// <c>GetAllRegisteredProjects</c>, <c>ResolveByContainment</c>, and
        /// <c>ScanPendingMergesAsync</c>'s synchronous <c>ListPrunedWorktreesForDoneTasks</c>
        /// read — BEFORE the budget clock even started. The response could blow the MCP
        /// client's 15s timeout while this helper cheerfully reported TimedOut=true, i.e.
        /// the guard asserted a bound it never enforced.
        ///
        /// That exposure GREW with task a5ac5f71: the synchronous DB read takes
        /// <c>LockConn</c>, and the global <c>SqliteWriteGate</c> means it can now queue
        /// behind a write admission.
        ///
        /// The parameter is a factory rather than a task ON PURPOSE — it makes the broken
        /// call shape unrepresentable instead of merely documented. Order matters below:
        /// the timeout starts BEFORE the work is scheduled, and <c>Task.Run</c> moves the
        /// synchronous prologue off the request thread so it lands INSIDE the budget.
        /// </remarks>
        internal static async System.Threading.Tasks.Task<(object Findings, bool TimedOut, System.Threading.Tasks.Task<object> FindingsTask)> RaceJanitorFindingsAsync(
            Func<System.Threading.Tasks.Task<object>> findingsFactory, int budgetMs)
        {
            // Clock first, work second — the whole point of the factory.
            var timeoutTask = System.Threading.Tasks.Task.Delay(budgetMs);
            var findingsTask = System.Threading.Tasks.Task.Run(findingsFactory);

            var winner = await System.Threading.Tasks.Task.WhenAny(findingsTask, timeoutTask).ConfigureAwait(false);
            if (winner == findingsTask)
            {
                return (await findingsTask.ConfigureAwait(false), false, findingsTask);
            }

            return (UnavailableMarker(), true, findingsTask);
        }

        /// <summary>
        /// The tri-state "couldn't look" marker (task 36b0b9d5 item ⑤). One
        /// construction site so the register overrun path and the /stranded path
        /// cannot drift into two different shapes — clients match on this literal.
        /// </summary>
        private static object UnavailableMarker() => new { status = "unavailable" };

        /// <summary>
        /// Starts both operations before awaiting either, and returns both results (task cd0c3383).
        /// Each factory goes through <c>Task.Run</c> for the same reason
        /// <see cref="RaceJanitorFindingsAsync"/> does: an async method runs synchronously up to its
        /// first await, so calling the second factory directly would still wait for the first one's
        /// synchronous prologue (the pending-merge scan's DB read) before it even started. If either
        /// throws, the exception surfaces once both have finished, and the caller's catch turns it into
        /// the unavailable marker as before.
        /// </summary>
        internal static async System.Threading.Tasks.Task<(TFirst First, TSecond Second)> RunConcurrentlyAsync<TFirst, TSecond>(
            Func<System.Threading.Tasks.Task<TFirst>> first, Func<System.Threading.Tasks.Task<TSecond>> second)
        {
            var firstTask = System.Threading.Tasks.Task.Run(first);
            var secondTask = System.Threading.Tasks.Task.Run(second);
            await System.Threading.Tasks.Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);
            return (await firstTask.ConfigureAwait(false), await secondTask.ConfigureAwait(false));
        }

        /// <summary>
        /// Build the session-start janitor-findings block for the project containing
        /// <paramref name="projectPath"/> (containment resolution, same helper as the
        /// statusline poll — a worktree subfolder resolves to its parent project).
        /// Returns null when the path is empty, unregistered, or the janitor is absent;
        /// otherwise an object with the /stranded-style explicit <c>status</c> so a
        /// failed scan ("unavailable"/"partial") is never mistaken for "no findings".
        /// </summary>
        private async System.Threading.Tasks.Task<object> BuildJanitorFindingsAsync(string projectPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(projectPath)) return null;

                var janitor = _broker?.WorktreeJanitor;
                if (janitor == null) return null;

                var registered = _broker.ProjectService?.GetAllRegisteredProjects();
                var entry = MultiTerminal.Services.ProjectPathResolver.ResolveByContainment(registered, projectPath);
                if (entry == null) return null; // unregistered folder — nothing to scope findings to

                // Explicit null-Path guard (pipeline Run-1 debugger LOW): the resolver
                // only matches path-bearing entries today, but a resolved entry without
                // a Path cannot scope stranded dirs — treat like unregistered rather
                // than silently building a bare-"\" prefix that matches nothing.
                if (string.IsNullOrWhiteSpace(entry.Path)) return null;

                // Pending merges scoped to this project via each finding's task.ProjectId.
                // Coalesced with a short staleness allowance (task 36b0b9d5 item ②):
                // session start is a burst — several agents registering within seconds
                // share ONE scan instead of each spawning their own git fan-out. The
                // explicit /api/worktrees/* refresh endpoints pass 0 and always scan.
                // Both resolvers must match the OTHER production call site
                // (WorktreesController). Scans are coalesced on TYPE, so a joiner
                // receives the result built with the FIRST caller's delegates — wiring
                // these differently would hand a joiner a trunk answer it never asked
                // for. See the coalescing caveat on ScanPendingMergesAsync.
                //
                // Both scans run AT THE SAME TIME (task cd0c3383). They are independent (separate
                // coalescers, no shared state) and were awaited one after the other, which put
                // ~1.2-1.6s + ~1.7-2.2s end to end inside the 3s budget.
                var (mergeScan, strandedScan) = await RunConcurrentlyAsync(
                    () => janitor.ScanPendingMergesAsync(
                        id => _broker.TryGetProjectPathForTask(id),
                        MultiTerminal.Services.WorktreeJanitorService.SessionStartScanStalenessMs,
                        id => _broker.TryGetConfiguredTrunkForTask(id)),
                    () => janitor.ScanStrandedDirsAsync(
                        MultiTerminal.Services.WorktreeJanitorService.SessionStartScanStalenessMs)).ConfigureAwait(false);
                var pendingMerges = new System.Collections.Generic.List<object>();
                foreach (var pm in mergeScan.Items)
                {
                    var task = _broker.GetTask(pm.TaskId);
                    if (!string.Equals(task?.ProjectId, entry.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    pendingMerges.Add(new
                    {
                        taskId = pm.TaskId,
                        taskTitle = task?.Title,
                        branchName = pm.BranchName,
                        repoRoot = pm.RepoRoot,
                    });
                }

                // Leftover branches: merged into trunk but never deleted (task 0d7c3446).
                // COUNTED, not enumerated, and deliberately NOT part of the clean-bill-of-
                // health test below. Listing one line per branch would reproduce the exact
                // noise this ticket removed under a friendlier label — the project where the
                // bug was found had FIVE such branches, so a per-branch render would put five
                // lines in front of every agent at every session start, which is how the real
                // alarm got tuned out in the first place. A project whose ONLY finding is
                // leftovers still returns a clean bill of health and shows nothing.
                int leftoverBranchCount = 0;
                foreach (var lb in mergeScan.LeftoverBranches)
                {
                    var lbTask = _broker.GetTask(lb.TaskId);
                    if (!string.Equals(lbTask?.ProjectId, entry.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    leftoverBranchCount++;
                }

                // Stranded dirs scoped by path containment under the project root
                // (segment-bounded so a sibling name-prefix doesn't match).
                // Normalize entry.Path's separators BEFORE building the prefix
                // (e85eba13 adversary MEDIUM): a project registered with forward
                // slashes ("H:/Repo") otherwise yields a prefix no backslash
                // scan path can ever start with — silently dropping the
                // project's own strands from a clean-looking response.
                string rootPrefix = entry.Path.TrimEnd('\\', '/').Replace('/', System.IO.Path.DirectorySeparatorChar)
                    + System.IO.Path.DirectorySeparatorChar;
                var strandedDirs = new System.Collections.Generic.List<string>();
                foreach (var dir in strandedScan.Dirs)
                {
                    if (!string.IsNullOrEmpty(dir)
                        && dir.Replace('/', System.IO.Path.DirectorySeparatorChar)
                              .StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        strandedDirs.Add(dir);
                    }
                }

                // Per-PROJECT partiality (pipeline Run-1 debugger MEDIUM): the scans are
                // system-wide, so their global Complete flags would let an unrelated
                // project's failure mislabel THIS fully-scanned project as partial on
                // every register. Attribute each skip: a skipped merge record counts only
                // when its task belongs to this project (or can't be attributed at all —
                // an honest unknown degrades everyone); a skipped stranded group counts
                // only when its repo root IS this project's root.
                bool mergePartial = false;
                if (!mergeScan.Complete)
                {
                    // Listing-level failures leave no per-record ids — unattributable.
                    if (mergeScan.SkippedRecords > mergeScan.SkippedTaskIds.Count) mergePartial = true;
                    foreach (var skippedId in mergeScan.SkippedTaskIds)
                    {
                        if (mergePartial) break;
                        MultiTerminal.MCPServer.Models.KanbanTask skippedTask = null;
                        try { skippedTask = _broker.GetTask(skippedId); } catch { /* treat as unattributable */ }
                        if (skippedTask == null || string.IsNullOrEmpty(skippedTask.ProjectId)
                            || string.Equals(skippedTask.ProjectId, entry.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            mergePartial = true;
                        }
                    }
                }

                bool strandedPartial = false;
                if (!strandedScan.Complete)
                {
                    string projectRoot = entry.Path.TrimEnd('\\', '/').Replace('/', System.IO.Path.DirectorySeparatorChar);
                    if (strandedScan.SkippedGroups > strandedScan.SkippedGroupRepoRoots.Count) strandedPartial = true;
                    foreach (var skippedRoot in strandedScan.SkippedGroupRepoRoots)
                    {
                        if (strandedPartial) break;
                        if (string.IsNullOrEmpty(skippedRoot))
                        {
                            strandedPartial = true;
                            continue;
                        }

                        // Task e85eba13: the skipped entry may be a worktree PARENT
                        // dir rather than a repo root (an underivable-layout skip
                        // carries the only path it has). Segment-bounded containment
                        // — equal to the project root, or under it — attributes both
                        // shapes; bare equality missed the parent-dir shape entirely.
                        string skipped = skippedRoot.Replace('/', System.IO.Path.DirectorySeparatorChar).TrimEnd('\\');
                        if (string.Equals(skipped, projectRoot, StringComparison.OrdinalIgnoreCase)
                            || skipped.StartsWith(projectRoot + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            strandedPartial = true;
                        }
                    }
                }

                bool complete = !mergePartial && !strandedPartial;
                if (complete && pendingMerges.Count == 0 && strandedDirs.Count == 0)
                    return null; // clean bill of health — keep the register response lean

                return new
                {
                    status = complete ? "ok" : "partial",
                    projectId = entry.Id,
                    projectName = entry.Name,
                    pendingMerges,
                    strandedDirs,
                    leftoverBranchCount,
                };
            }
            catch (Exception ex)
            {
                _broker?.DebugLogService?.Warning("SessionLineageController", $"janitor findings enrichment failed: {ex.Message}");
                return UnavailableMarker();
            }
        }

        /// <summary>
        /// Drives a session through the processing pipeline to 'complete'.
        /// Checks the current processing_status and runs remaining steps on demand.
        /// Returns the fully processed session record with summary.
        /// </summary>
        [HttpPost("{sessionId}/ensure-ready")]
        public IActionResult EnsureSessionReady(string sessionId)
        {
            var service = GetService();
            if (service == null)
                return ServiceUnavailable();

            var record = service.EnsureSessionReady(sessionId, _broker.SessionMemoryDb);
            if (record == null)
                return Problem(detail: $"Session '{sessionId}' not found", statusCode: 404);

            return Ok(new
            {
                session = record,
                summary = record.Summary,
                processingStatus = record.ProcessingStatus
            });
        }
    }

    // Request models

    public class SyncSessionsRequest
    {
        public string ClaudeProjectPath { get; set; }
        public string AgentName { get; set; }
        public string TaskId { get; set; }
    }

    public class ImportSessionRequest
    {
        public string SessionFilePath { get; set; }
        public string TaskId { get; set; }
        public string AgentName { get; set; }
        /// <summary>Semantic type label (e.g., "coding", "review", "testing"). Optional.</summary>
        public string SessionType { get; set; }
        /// <summary>Parent session GUID for lineage chaining. Optional.</summary>
        public string ParentSessionId { get; set; }
    }

    public class UpdateSessionSummaryRequest
    {
        public string Summary { get; set; }
    }

    public class SyncProjectRequest
    {
        public string ProjectPath { get; set; }
        public string TerminalName { get; set; }
    }

    public class RegisterSessionRequest
    {
        public string SessionId { get; set; }
        public string AgentName { get; set; }
        public string ProjectPath { get; set; }
    }
}
