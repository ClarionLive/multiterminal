using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/spawn")]
    public class SpawnController : ControllerBase
    {
        /// <summary>The header a helper presents its launch nonce in: the same header name the GitHub token mint reads.</summary>
        internal const string LaunchNonceHeader = "X-MultiTerminal-Launch-Nonce";

        private readonly SpawnService _spawnService;
        private readonly ProjectDatabase _projectDatabase;
        private readonly MessageBroker _broker;
        private readonly BriefBlockStore _briefBlocks;
        private readonly ActivityFeedService _activityFeed;

        public SpawnController(SpawnService spawnService, ProjectDatabase projectDatabase, MessageBroker broker, BriefBlockStore briefBlocks = null, ActivityFeedService activityFeed = null)
        {
            _spawnService = spawnService;
            _projectDatabase = projectDatabase;
            _broker = broker;
            _briefBlocks = briefBlocks;
            _activityFeed = activityFeed;
        }

        /// <summary>
        /// Spawn a headless AgentProcess with piped stdin/stdout.
        /// The agent runs Claude Code in stream-json mode and its conversation
        /// is displayed in the Agent Panel for observation and interaction.
        /// </summary>
        [HttpPost("agent")]
        public async Task<IActionResult> SpawnAgent([FromBody] SpawnAgentProcessRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.AgentName))
                return Problem(detail: "agentName is required", statusCode: 400);

            // Canonical identity, once, at the top (task c28e6177) — and echoed back below, so the
            // caller is told the name that was actually used rather than the one it typed.
            string agentName = request.AgentName.Trim();

            var (success, agent, error) = await _spawnService.SpawnAgentAsync(
                agentName,
                request.WorkingDir,
                request.InitialPrompt,
                request.McpConfigPath,
                request.SpawnerName ?? "Unknown",
                request.TaskDescription,
                request.SubagentType);

            if (!success)
                return Problem(detail: error, statusCode: 400);

            return Ok(new
            {
                agentName,
                processId = agent?.ProcessId ?? -1,
                sessionId = agent?.SessionId
            });
        }

        /// <summary>
        /// Spawn a new ConPTY terminal with Claude Code.
        /// If projectId is provided, resolves the project's source path as working directory.
        /// Used by ClaudeRemote to launch terminals from the phone app.
        /// </summary>
        [HttpPost("terminal")]
        public async Task<IActionResult> SpawnTerminal(
            [FromBody] SpawnTerminalRequest request,
            [FromHeader(Name = LaunchNonceHeader)] string launchNonce = null)
        {
            if (string.IsNullOrWhiteSpace(request.AgentName))
                return Problem(detail: "agentName is required", statusCode: 400);

            // ⚠️ CANONICALISE BEFORE ANY OTHER CHECK READS IT (task c28e6177). This endpoint is the
            // phone app's spawn route, and a mobile keyboard's auto-space after a word is the most
            // plausible real source of a stray trailing space in the whole system.
            //
            // The ORDER is load-bearing, not tidiness: the Oracle guard below compares this name, and
            // an untrimmed "Oracle " would sail past an ordinal-ignore-case equality check and spawn a
            // second Oracle — the exact class of defect this ticket is about, in the guard that exists
            // to prevent it.
            string agentName = request.AgentName.Trim();

            // Oracle is always-on — managed by OracleService, not spawnable via API
            if (agentName.Equals(OracleService.OracleName, System.StringComparison.OrdinalIgnoreCase))
                return Problem(detail: "Oracle is always-on and managed by OracleService. Send messages to Oracle directly.", statusCode: 400);

            string workingDir = request.WorkingDir;

            // If projectId provided, look up project source path
            if (!string.IsNullOrWhiteSpace(request.ProjectId))
            {
                var project = _projectDatabase.GetRichProject(request.ProjectId);
                if (project == null)
                    return Problem(detail: $"Project '{request.ProjectId}' not found", statusCode: 404);

                if (string.IsNullOrWhiteSpace(project.SourcePath))
                    return Problem(detail: $"Project '{project.Name}' has no source path configured", statusCode: 400);

                workingDir = project.SourcePath;
            }

            // Attribute the spawn to whoever actually asked (task 77d1182f). The child reads
            // this as MULTITERMINAL_SPAWNER; the SessionStart hook keys isSpawnedAgent on it and
            // a helper fleet needs to know who spawned whom. "ClaudeRemote" was hardcoded here,
            // so a terminal spawned by Alice reported the phone app as its parent. The fallback
            // is kept for callers that send no name — the phone app's behaviour is unchanged.
            string spawnerName = string.IsNullOrWhiteSpace(request.SpawnerName)
                ? "ClaudeRemote"
                : request.SpawnerName.Trim();

            // The job travels WITH the spawn (task 77d1182f). It used to be hardcoded null here
            // and ignored in MainForm, so a spawner had to spawn and then drive the terminal via
            // /api/terminals/{name}/submit — which chunks above 500 bytes and was observed
            // cutting a command in half. Blank means "no prompt", not an empty prompt.
            string initialPrompt = string.IsNullOrWhiteSpace(request.InitialPrompt)
                ? null
                : request.InitialPrompt;

            // Size cap (pipeline Run 1, Codex security). Set when the prompt was TYPED one character at
            // a time and trace-logged; since task 8b270b37 the helper collects it in one call instead, so
            // the typing-time DoS is gone. The cap stays: an unbounded job is still an unbounded message
            // into another agent's context, and 16k chars is well past any prose job description —
            // anything larger belongs in a file the helper can read.
            if (initialPrompt != null && initialPrompt.Length > MaxInitialPromptChars)
            {
                return Problem(
                    detail: $"initialPrompt is {initialPrompt.Length} chars; the limit is {MaxInitialPromptChars}. Send a prose brief, and put anything longer in a file the helper can read.",
                    statusCode: 400);
            }

            // The model the spawner asked for (ticket b0d2f090). It becomes a command-line argument, so a name
            // the allow-pattern rejects is refused here, before anything is created. MainForm checks again.
            string requestedModel = ClaudeModelLaunchPolicy.Normalize(request.Model);
            if (requestedModel != null && !ClaudeModelLaunchPolicy.IsDefaultToken(requestedModel)
                && !ClaudeModelLaunchPolicy.IsValidModelName(requestedModel))
            {
                return Problem(
                    detail: "model is not a valid model name (letters, digits, dots and hyphens, with an optional [1m] suffix, e.g. \"opus\" or \"sonnet\"). No pane was created.",
                    statusCode: 400);
            }

            // The pane that is asking, from its launch nonce (never from spawnerName, which is whatever the
            // caller typed). Resolved before the spawn because the helper may inherit that pane's Claude
            // profile (ticket c8ee0eec), and used again below for close_helper.
            var provenSpawner = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);

            // Brief blocks (task 744d5641): {{block:name}} / {{block:name@N}} are replaced with the saved text
            // HERE, at spawn, not when the helper collects. So an unknown block or an oversized result is
            // refused before any pane or worktree exists, and the helper gets exactly the text the spawner
            // was told about. The typed brief keeps its 16,000 cap above; the expanded one has its own.
            //
            // An explicit briefProjectId wins over projectId (pipeline Run 1, debugger): projectId's job is the
            // helper's working directory, and a PM spawning into project B with its rules saved in project A says
            // so with briefProjectId. Letting projectId win silently pulled B's same-named block instead.
            string briefProjectId = !string.IsNullOrWhiteSpace(request.BriefProjectId) ? request.BriefProjectId.Trim() : request.ProjectId?.Trim();
            BriefBlockExpansion expansion = null;
            if (initialPrompt != null && initialPrompt.Contains("{{", StringComparison.Ordinal))
            {
                bool hasReferences = BriefBlockExpander.HasReferences(initialPrompt);
                if (hasReferences && string.IsNullOrEmpty(briefProjectId))
                    return Problem(detail: "initialPrompt references brief blocks ({{block:...}}) but no project was given to look them up in: pass projectId or briefProjectId.", statusCode: 400);
                if (hasReferences && _briefBlocks == null)
                    return Problem(detail: "Brief blocks are not available on this MultiTerminal, so {{block:...}} references cannot be expanded.", statusCode: 503);

                // With no well-formed reference the lookup is never called; the pass still reports near misses.
                expansion = BriefBlockExpander.Expand(initialPrompt, (name, version) => _briefBlocks.Get(briefProjectId, name, version), MaxExpandedPromptChars);
                if (expansion.Missing.Count > 0)
                    return Problem(detail: $"initialPrompt references brief blocks that do not exist in project '{briefProjectId}': {string.Join(", ", expansion.Missing)}. Nothing was spawned. list_brief_blocks shows what is saved.", statusCode: 400);
                if (expansion.OverLimit)
                    return Problem(detail: $"initialPrompt would be {expansion.ExpandedLength} chars once its brief blocks are expanded; the limit is {MaxExpandedPromptChars}. Nothing was spawned.", statusCode: 400);

                initialPrompt = expansion.Text;
            }

            // The helper's own worktree (task dbb3165a), made BEFORE the pane so a refusal spawns nothing.
            // Reused only when it is already on the requested branch; see HelperWorktreeProvisioner.
            HelperWorktreeResult worktree = null;
            bool wantsWorktree = !string.IsNullOrWhiteSpace(request.Branch)
                || !string.IsNullOrWhiteSpace(request.Worktree)
                || !string.IsNullOrWhiteSpace(request.WorktreePath)
                || !string.IsNullOrWhiteSpace(request.BaseRef);
            if (wantsWorktree)
            {
                if (string.IsNullOrWhiteSpace(request.Branch))
                    return Problem(detail: "branch is required when worktree or baseRef is given.", statusCode: 400);
                if (string.IsNullOrWhiteSpace(workingDir))
                    return Problem(detail: "A worktree needs a repository: pass workingDir or projectId.", statusCode: 400);

                // MainForm refuses these names too, but only after this block has made a branch and a worktree
                // (pipeline Run 1, debugger). Refuse here first so a spawn that cannot succeed creates nothing.
                if (agentName.Equals("Unassigned", StringComparison.OrdinalIgnoreCase) || agentName.StartsWith("Agent ", StringComparison.OrdinalIgnoreCase))
                    return Problem(detail: $"'{agentName}' cannot be a helper's name: it is a shared/temporary identity. Choose a distinct name.", statusCode: 400);

                // worktreePath is accepted as an alias for the name, and CHECKED rather than trusted: its last
                // segment is the name, and the provisioner refuses it unless it is exactly where that name goes
                // (pipeline Run 1, cross-model adversary: an unknown field used to be dropped silently).
                string worktreeName = request.Worktree;
                if (!string.IsNullOrWhiteSpace(request.WorktreePath))
                {
                    string fromPath = System.IO.Path.GetFileName(request.WorktreePath.Trim().TrimEnd('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(worktreeName) && !string.Equals(worktreeName.Trim(), fromPath, StringComparison.Ordinal))
                        return Problem(detail: $"worktree '{worktreeName}' and worktreePath '{request.WorktreePath}' disagree; pass one of them.", statusCode: 400);
                    worktreeName = fromPath;
                }

                worktree = await HelperWorktreeProvisioner.ProvisionAsync(workingDir, request.Branch, worktreeName, request.BaseRef, request.WorktreePath);
                if (!worktree.Success)
                    return Problem(detail: worktree.Error, statusCode: 400);
            }

            var (success, docId, error, terminalName) = await _spawnService.SpawnTeammateAsync(
                agentName,
                agentType: null,
                workingDir,
                initialPrompt: initialPrompt,
                spawnerName: spawnerName,
                spawnerDocId: provenSpawner?.DocId,
                requestedModel: requestedModel,
                helperWorktreePath: worktree?.WorktreePath);

            if (!success)
            {
                // Say what was left behind: the worktree is kept, and a retry with the same branch reuses it.
                string kept = worktree != null && worktree.CreatedWorktree
                    ? $" The worktree {worktree.WorktreePath} (branch {worktree.Branch}) was created and kept; spawning again with the same branch reuses it."
                    : string.Empty;
                return Problem(detail: error + kept, statusCode: 400);
            }

            // Remember which PANE asked, for close_helper (task 7f389704). The spawner is taken from the
            // caller's launch nonce, never from spawnerName, which is whatever the caller typed. No nonce
            // (the phone app, an older MCP server) or one that resolves to no connected pane records
            // nothing, and only the Owner can close this helper.
            //
            // Recorded after the pane exists. If the Owner closes it in the moment between, Forget runs
            // first and an orphan entry remains; the close endpoint's "pane already gone" branch drops it.
            // The proven pane's registered name rides along for the Attention rail (task d71bb221): it
            // is the broker's row for the nonce-proven pane, not the typed spawnerName above.
            bool closableBySpawner = _spawnService.Panes.Record(
                docId, terminalName, provenSpawner?.DocId, provenSpawner == null ? null : launchNonce, provenSpawner?.Name);

            // So get_active_worktree can answer for this helper, which has a worktree but no active task.
            _spawnService.HelperWorktrees.Record(docId, worktree?.WorktreePath, worktree?.Branch);

            // Which block versions this helper was given, so a later save can tell it (task 744d5641).
            _spawnService.BlockUsage.Record(docId, terminalName, briefProjectId, expansion?.Used);

            // A save that landed between the expansion above and this Record (the worktree and the pane take
            // seconds) could not have found this helper (pipeline Run 1, debugger). Look again now and REPORT
            // it rather than let the helper work from rules that were already replaced.
            var updatedDuringSpawn = new System.Collections.Generic.List<object>();
            if (expansion != null && _briefBlocks != null)
            {
                foreach (var use in expansion.Used.Where(u => !u.Pinned))
                {
                    var latest = _briefBlocks.Get(briefProjectId, use.Name);
                    if (latest != null && latest.Version > use.Version)
                        updatedDuringSpawn.Add(new { name = use.Name, versionGiven = use.Version, latestVersion = latest.Version });
                }
            }

            // What "success" means here (pipeline Run 1, cross-model adversary): the PANE exists and
            // MT has pre-registered the identity. The helper itself has NOT booted — claude has not
            // started, the plugin's SessionStart hook has not run, and there is no channel port yet.
            // Saying so is the contract; a caller that needs "ready" watches list_terminals for a
            // channel port. terminalName is the identity ACTUALLY registered — a held name comes
            // back suffixed.
            //
            // Do NOT reinstate "runs /session-start" here (live test 2026-09-14). A SPAWNED helper
            // never runs that skill: the plugin's SessionStart hook short-circuits on
            // MULTITERMINAL_SPAWNER (session-status-hook.js, "Skip kanban/plan context for spawned
            // agents") and returns a spawned-agent briefing INSTEAD of the auto-run instruction.
            // What actually registers the helper — and opens its channel — is that hook, not the
            // skill. The claim was invisible before this ticket because the flag-less spawn path
            // loaded no plugin at all, so the branch had never once executed for a spawned pane.
            return Ok(new
            {
                terminalName,

                // The CANONICAL requested name, not the raw one. Callers compare these two to decide
                // whether the broker suffixed a held name — mcp/index.js renders "X was already held,
                // so the helper is registered as Y" off exactly this. Echoing the untrimmed input would
                // make "Alice " vs "Alice" look like a collision and print that sentence about a name
                // nothing was holding.
                requestedName = agentName,
                docId,
                closableBySpawner,

                // Null when no worktree was asked for. The helper's shell starts inside worktree.path, and
                // MULTITERMINAL_TASK_WORKTREE is set to it.
                worktree = worktree == null ? null : new
                {
                    path = worktree.WorktreePath,
                    branch = worktree.Branch,
                    headCommit = worktree.HeadCommit,
                    createdWorktree = worktree.CreatedWorktree,
                    createdBranch = worktree.CreatedBranch,
                    warning = worktree.Warning,
                },

                // The block versions expanded into the job, and who wrote each: any local agent can save a
                // version, so the spawner is shown whose text it handed over (pipeline Run 1, security).
                briefBlocks = expansion == null
                    ? Array.Empty<object>()
                    : expansion.Used.Select(u => (object)new
                    {
                        name = u.Name,
                        version = u.Version,
                        pinned = u.Pinned,
                        createdBy = u.CreatedBy,

                        // Against the spawner PROVEN by its nonce, not the typed spawnerName (pipeline Run 2,
                        // security). False when the spawner is unproven, so the caller is warned, not reassured.
                        writtenBySpawner = provenSpawner != null
                            && string.Equals(u.CreatedBy, provenSpawner.Name, StringComparison.OrdinalIgnoreCase),
                    }).ToArray(),
                blocksUpdatedDuringSpawn = updatedDuringSpawn,

                // Reference-like text that is not a valid reference ({{block:Rules}}, {{ block:x }}) and was left
                // in the job as typed, so a typo is not mistaken for "no blocks used".
                unexpandedReferences = expansion?.NearMisses ?? (System.Collections.Generic.IReadOnlyList<string>)Array.Empty<string>(),
                jobChars = initialPrompt?.Length ?? 0,
                ready = false,
                readiness = "pane created; the helper boots and the plugin's SessionStart hook registers it in ~10-30s — it is messageable once list_terminals shows it with a channel port",
            });
        }

        /// <summary>
        /// Whether a pane has a job waiting: <c>pending</c>, <c>collected</c> or <c>no_job</c> (task 8b270b37).
        /// <para>Read-only, and it NEVER returns the job text. It exists for the plugin's SessionStart hook,
        /// which decides whether to tell a spawned helper to call <c>get_my_spawn_job</c> without consuming
        /// anything. Deliberately not nonce-checked: it discloses only whether a job is waiting, and the
        /// hook calls it without a nonce.</para>
        /// <para>⚠️ <b>The hook and the app can NOT be updated in either order.</b> Only one mix is safe.
        /// An old app with the new hook works: this route 404s and the hook falls back to its old wording.
        /// A NEW app with the OLD hook delivers no job at all, because nothing tells the helper to collect;
        /// every job goes uncollected and is reported after 120s. Ship the hook first, or together
        /// (pipeline Run 1, task 8b270b37).</para>
        /// </summary>
        [HttpGet("job/{docId}")]
        public IActionResult GetJobStatus(string docId)
        {
            var entry = _spawnService.Jobs.Get(docId);
            string status = entry == null ? "no_job" : entry.IsCollected ? "collected" : "pending";
            return Ok(new { status, docId });
        }

        /// <summary>
        /// A spawned helper collects its own job (task 8b270b37). Called by the helper's
        /// <c>get_my_spawn_job</c> tool with its <c>MULTITERMINAL_DOC_ID</c>.
        /// <para><b>Only the pane's own helper may collect.</b> The caller presents its launch nonce in the
        /// <c>X-MultiTerminal-Launch-Nonce</c> header, and the collect goes ahead only if that nonce belongs to
        /// a connected terminal whose docId is exactly <paramref name="docId"/>. Otherwise any local caller
        /// holding a docId could take the job, and MT would log a receipt for a job the helper never got
        /// and skip the 120s report (pipeline Run 1: Codex security HIGH, adversary MEDIUM). The API is
        /// loopback and unauthenticated, so this is an integrity check on the receipt, not a wall against a
        /// hostile local process, which could read the nonce from the helper's environment.</para>
        /// <para><c>status</c> is <c>collected</c> (with <c>job</c>; the receipt), <c>refetched</c> (with
        /// <c>job</c> and <c>collectedUtc</c>; NOT a receipt: a repeat within the re-fetch window, e.g. after
        /// a lost response), <c>already_collected</c> (with <c>collectedUtc</c>, no job), or <c>no_job</c>. All four
        /// are 200. A caller that fails the nonce check gets 401 with one message for every reason, and
        /// nothing in the store is touched, not even to say whether a job exists.</para>
        /// <para>POST, not GET, because the call changes state: a GET could be replayed by anything that
        /// treats GETs as safe, and that replay would consume the job.</para>
        /// </summary>
        [HttpPost("job/{docId}/collect")]
        public IActionResult CollectJob(string docId, [FromHeader(Name = LaunchNonceHeader)] string launchNonce)
        {
            var caller = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            if (caller == null || string.IsNullOrEmpty(docId) || !string.Equals(caller.DocId, docId, StringComparison.Ordinal))
            {
                // Identical for no nonce, a wrong nonce, and another pane's nonce: the difference only helps
                // someone probing. Checked before the store so a refused caller learns nothing about the job.
                return StatusCode(401, new
                {
                    error = "This request did not present the launch nonce of the pane it names. "
                          + "Only the helper MultiTerminal launched in that pane can collect its job.",
                });
            }

            var outcome = _spawnService.Jobs.TryCollect(docId, out var entry, out string job);
            return outcome switch
            {
                SpawnJobCollectOutcome.Collected => Ok(new
                {
                    status = "collected",
                    docId,
                    agentName = entry.AgentName,
                    spawnerName = entry.SpawnerName,
                    job,
                }),
                SpawnJobCollectOutcome.Refetched => Ok(new
                {
                    status = "refetched",
                    docId,
                    agentName = entry.AgentName,
                    spawnerName = entry.SpawnerName,
                    collectedUtc = entry.CollectedUtc,
                    job,
                }),
                SpawnJobCollectOutcome.AlreadyCollected => Ok(new
                {
                    status = "already_collected",
                    docId,
                    agentName = entry.AgentName,
                    spawnerName = entry.SpawnerName,
                    collectedUtc = entry.CollectedUtc,
                }),
                _ => Ok(new { status = "no_job", docId }),
            };
        }

        /// <summary>
        /// Close a helper pane the CALLER spawned (task 7f389704): the pane closes exactly as clicking its
        /// tab's ✕ does, which kills its process tree.
        /// <para>Authorized by pane, not by name. The caller proves its pane with its launch nonce, and the
        /// helper must be one that SpawnTerminal recorded for that same pane. There is no Owner override
        /// here: the Owner closes panes in the UI.</para>
        /// <para>401 when the nonce does not resolve to a connected pane. 404 when this pane spawned no
        /// open helper by that name: the same answer whether the name is someone else's helper, a pane
        /// spawned before MultiTerminal last started, or nothing at all, so a caller cannot probe for
        /// panes it does not own. 409 if the name matches more than one of the caller's helpers.</para>
        /// </summary>
        [HttpPost("terminal/close")]
        public async Task<IActionResult> CloseSpawnedTerminal(
            [FromBody] CloseSpawnedTerminalRequest request,
            [FromHeader(Name = LaunchNonceHeader)] string launchNonce = null)
        {
            var caller = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            if (caller == null || string.IsNullOrEmpty(caller.DocId))
            {
                return StatusCode(401, new
                {
                    error = "This request did not present the launch nonce of a connected MultiTerminal pane. "
                          + "Only the pane that spawned a helper can close it.",
                });
            }

            // Canonicalise at the boundary, as SpawnTerminal does; the registry lookup itself is exact.
            string name = request?.TerminalName?.Trim();
            if (string.IsNullOrEmpty(name))
                return Problem(detail: "terminalName is required", statusCode: 400);

            var matches = _spawnService.Panes.FindForSpawner(caller.DocId, launchNonce, name);
            if (matches.Count == 0)
            {
                return Problem(
                    detail: $"This pane has no open helper named '{name}' that it spawned. Only the pane that spawned a helper can close it; "
                          + "helpers spawned before MultiTerminal last started, or by the phone app, can only be closed by the Owner.",
                    statusCode: 404);
            }

            if (matches.Count > 1)
            {
                return Problem(detail: $"'{name}' matches {matches.Count} helpers this pane spawned; nothing was closed.", statusCode: 409);
            }

            var target = matches[0];

            // Graceful close (task 7d977b9f): only after the ownership check above, which is unchanged. The
            // immediate close below is what runs when graceful is not asked for.
            string outcome = "immediate";
            double waitedSeconds = 0;
            if (request.Graceful)
            {
                if (!_spawnService.GracefulClose.TryBegin(target.HelperDocId))
                    return Problem(detail: $"A graceful close of '{target.HelperName}' is already waiting; nothing more was done.", statusCode: 409);

                try
                {
                    (outcome, waitedSeconds) = await WaitForGracefulCloseAsync(caller, target, request.TimeoutSec);
                }
                finally
                {
                    _spawnService.GracefulClose.End(target.HelperDocId);
                }

                if (outcome == "waiting_on_owner")
                {
                    return StatusCode(409, new
                    {
                        closed = false,
                        terminalName = target.HelperName,
                        outcome,
                        waitedSeconds,
                        error = $"'{target.HelperName}' is waiting on the Owner (a question or a permission prompt), so it was NOT closed: "
                              + "closing now would lose the question. Ask the Owner to answer it, then close again, or close without graceful to end it anyway.",
                    });
                }
            }

            var (closed, error) = await _spawnService.CloseSpawnedPaneAsync(target.HelperDocId);
            if (error != null)
                return Problem(detail: error, statusCode: 500);

            if (!closed)
            {
                // The pane is gone already (closed some other way without its entry being dropped).
                _spawnService.Panes.Forget(target.HelperDocId);
                return Problem(detail: $"Helper '{target.HelperName}' is no longer open; nothing was closed.", statusCode: 404);
            }

            return Ok(new { closed = true, terminalName = target.HelperName, docId = target.HelperDocId, outcome, waitedSeconds });
        }

        /// <summary>Default wait for a graceful close, and its bounds, in seconds (task 7d977b9f).</summary>
        internal const int GracefulCloseDefaultSeconds = 60;
        internal const int GracefulCloseMinSeconds = 5;
        internal const int GracefulCloseMaxSeconds = 600;

        /// <summary>How often a graceful close checks for the helper's turn ending. Internal for tests.</summary>
        internal static TimeSpan GracefulClosePoll { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Tells the helper it is being closed, then waits for the first of: it calls ready_to_close, its
        /// turn ends, or the timeout (task 7d977b9f). Returns the outcome word the response reports:
        /// <c>acknowledged</c>, <c>turn_ended</c>, <c>timed_out</c>, <c>disconnected</c> (its session went away
        /// during the wait), or, when there was nobody to tell, <c>not_connected</c> / <c>notice_failed</c> (the
        /// close then goes ahead at once: a notice nobody can read buys nothing).
        /// </summary>
        private async Task<(string Outcome, double WaitedSeconds)> WaitForGracefulCloseAsync(MultiTerminal.MCPServer.Models.TerminalInfo caller, SpawnedPaneRegistry.Entry target, int? timeoutSec)
        {
            int seconds = Math.Clamp(timeoutSec ?? GracefulCloseDefaultSeconds, GracefulCloseMinSeconds, GracefulCloseMaxSeconds);

            // Addressed by DocId, and only if that exact pane is connected: a helper that never booted has no
            // session to read the notice.
            var helper = _broker?.GetTerminal(target.HelperDocId);
            if (helper == null || !string.Equals(helper.DocId, target.HelperDocId, StringComparison.Ordinal))
                return ("not_connected", 0);

            string helperName = helper.Name;

            // A helper that is MID-TURN when the notice arrives would end that turn without having read it, and
            // closing then gives it no turn to act (pipeline Run 1, verifier). So a busy helper must end TWO
            // turns: the one it was in, and the one the notice starts. "Busy" = its latest row is anything but
            // a main-thread TURN_END; any doubt (a subagent row, a quiet tool row) counts as busy, which only
            // ever means more time. No row at all (never active) counts as idle.
            //
            // Read BEFORE the watermark (pipeline Run 1, code-reviewer): a turn ending between the two reads is
            // then seen as busy AND counted after the watermark, costing at most one extra turn. The other order
            // saw it as idle and let that same, pre-notice turn end satisfy the close.
            var last = _activityFeed?.GetLastActivityByActor(helperName);
            bool busy = last != null && !IsMainThreadTurnEnd(last);
            int turnEndsNeeded = busy ? 2 : 1;

            // Taken BEFORE the notice, so a turn that ended earlier cannot count as the reply to it. Without an
            // activity feed (not expected: it is a DI singleton) no turn end can be seen, and only the
            // acknowledgement or the timeout ends the wait.
            long watermark = _activityFeed?.GetMaxActivityId() ?? long.MaxValue;

            // The clock starts BEFORE the notice (pipeline Run 1, debugger): the MCP call's own timeout is
            // timeoutSec + 15 s, so the send has to come out of the same budget or a slow delivery would outlast
            // the caller, which would then report a failure for a close that still went ahead.
            var clock = System.Diagnostics.Stopwatch.StartNew();

            string notice =
                $"🛑 {caller.Name} is closing your pane (graceful close). Finish the step you are on and save anything you need: "
                + "commit your work, write continuation notes, update the board. Then call ready_to_close. "
                + $"If you do not, your pane closes when this turn ends, or in {seconds}s at the latest.";
            var sent = await _broker.SendMessage(caller.Name, target.HelperDocId, notice, "high");
            if (!sent.Success)
                return ("notice_failed", 0);

            // The probe reads forward from a MOVING watermark and keeps a running count (pipeline Run 1,
            // code-reviewer): re-reading from the fixed one would stop at the feed's 200-row page, and a busy feed
            // would push the helper's TURN_END past it, so the close would silently degrade to a timeout.
            int turnEnds = 0;
            long readFrom = watermark;
            bool helperDisconnected = false;
            bool TurnEnded()
            {
                // A helper whose session disconnected mid-wait can neither end a turn nor acknowledge, so stop
                // waiting instead of running out the clock (pipeline Run 1, debugger). This is the SESSION, not
                // necessarily the pane: the Owner closing the pane disconnects it, and so does /clear or /exit in
                // a pane that stays open (pipeline Run 2, debugger). Hence "disconnected", not "gone"; the close
                // that follows then either closes the still-open pane or answers 404 for one already closed.
                var still = _broker.GetTerminal(target.HelperDocId);
                if (still == null || !string.Equals(still.DocId, target.HelperDocId, StringComparison.Ordinal))
                {
                    helperDisconnected = true;
                    return true;
                }

                if (_activityFeed == null)
                    return false;

                while (true)
                {
                    var page = _activityFeed.GetActivitiesAfterId(readFrom);
                    foreach (var row in page)
                    {
                        readFrom = Math.Max(readFrom, row.Id);
                        if (string.Equals(row.Actor, helperName, StringComparison.Ordinal) && IsMainThreadTurnEnd(row))
                            turnEnds++;
                    }

                    if (page.Count == 0 || turnEnds >= turnEndsNeeded)
                        return turnEnds >= turnEndsNeeded;
                }
            }

            TimeSpan left = TimeSpan.FromSeconds(seconds) - clock.Elapsed;
            var result = await _spawnService.GracefulClose.WaitAsync(
                target.HelperDocId,
                TurnEnded,
                left > TimeSpan.Zero ? left : TimeSpan.Zero,
                GracefulClosePoll);

            string word = result switch
            {
                GracefulCloseOutcome.Acknowledged => "acknowledged",
                GracefulCloseOutcome.TurnEnded => helperDisconnected ? "disconnected" : "turn_ended",
                _ => "timed_out",
            };

            // A helper that answered the notice by asking the Owner something is blocked, not idle: it writes no
            // TURN_END while it waits, so the wait times out with the question still open (pipeline Run 1,
            // cross-model adversary). Closing then would destroy the very thing graceful close exists to protect,
            // so the caller is told instead, and nothing is closed.
            if (result == GracefulCloseOutcome.TimedOut && IsBlockedOnOwner(helperName))
                word = "waiting_on_owner";
            return (word, Math.Round(clock.Elapsed.TotalSeconds, 1));
        }

        /// <summary>Whether the attention service has the helper blocked on the Owner (a question or a permission prompt).</summary>
        private bool IsBlockedOnOwner(string helperName)
        {
            var state = _broker?.AgentAttention.GetByAgent(helperName)?.State;
            return state == AttentionState.BlockedQuestion
                || state == AttentionState.BlockedPermission
                || state == AttentionState.BlockedUnknown;
        }

        /// <summary>
        /// Whether a row is a TURN_END by the MAIN thread. Subagent rows are excluded with the same rule the
        /// attention watcher uses: a subagent finishing says nothing about whether the helper itself stopped.
        /// The actor is compared ordinally everywhere here, the same as GetLastActivityByActor's SQL "=", so the
        /// busy check and the count cannot disagree about who the helper is (pipeline Run 1, code-reviewer).
        /// </summary>
        private static bool IsMainThreadTurnEnd(ActivityFeedEntry row)
            => string.Equals(row.ActivityType, AgentActivityWatcher.TurnEndType, StringComparison.OrdinalIgnoreCase)
               && !AgentActivityWatcher.LooksLikeSubagent(row.DetailsJson);

        /// <summary>
        /// A helper says it is ready to be closed (task 7d977b9f). The helper proves its OWN pane with its
        /// launch nonce, so no other pane can acknowledge on its behalf. <c>acknowledged</c> is false when no
        /// graceful close of this pane is waiting; the helper should then carry on.
        /// </summary>
        [HttpPost("terminal/ready-to-close")]
        public IActionResult ReadyToClose([FromHeader(Name = LaunchNonceHeader)] string launchNonce = null)
        {
            var caller = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            if (caller == null || string.IsNullOrEmpty(caller.DocId))
            {
                return StatusCode(401, new
                {
                    error = "This request did not present the launch nonce of a connected MultiTerminal pane.",
                });
            }

            bool acknowledged = _spawnService.GracefulClose.Acknowledge(caller.DocId);
            return Ok(new { acknowledged, terminalName = caller.Name });
        }

        /// <summary>Upper bound on <see cref="SpawnTerminalRequest.InitialPrompt"/>, in characters.</summary>
        internal const int MaxInitialPromptChars = 16_000;

        /// <summary>
        /// Upper bound on the job AFTER its brief blocks are expanded (task 744d5641): four full blocks' worth.
        /// Separate from <see cref="MaxInitialPromptChars"/> so a shared block no longer eats the typed brief's
        /// budget, while an expanded job is still bounded.
        /// </summary>
        internal const int MaxExpandedPromptChars = 64_000;
    }

    public class SpawnTerminalRequest
    {
        public string ProjectId { get; set; }
        public string AgentName { get; set; }
        public string WorkingDir { get; set; }

        /// <summary>
        /// Name of the agent requesting the spawn. Surfaces in the child as
        /// MULTITERMINAL_SPAWNER. Optional; omitted means "ClaudeRemote" (the phone app).
        /// </summary>
        public string SpawnerName { get; set; }

        /// <summary>
        /// The helper's job. Optional. MT holds it and the helper COLLECTS it with <c>get_my_spawn_job</c> as its
        /// first action (task 8b270b37); nothing is typed or pushed, so line breaks are kept. A job not collected
        /// within 120s is reported to the spawner as <c>spawn_failed</c>.
        /// </summary>
        public string InitialPrompt { get; set; }

        /// <summary>
        /// The model the helper starts on (ticket b0d2f090): an alias such as "opus", "sonnet", "haiku" or
        /// "fable", or a full model name, or "default" for Claude Code's own default. Optional; omitted means
        /// the project's helper model, else the global Helper model in Settings. An invalid name is a 400
        /// and creates no pane.
        /// </summary>
        public string Model { get; set; }

        /// <summary>
        /// Optional (task dbb3165a): the branch the helper works on. When set, MT creates (or reuses, only if
        /// it is already on this branch) a worktree under <c>.claude/worktrees/</c> and starts the helper
        /// inside it. Needs <see cref="WorkingDir"/> or <see cref="ProjectId"/> to name the repository.
        /// </summary>
        public string Branch { get; set; }

        /// <summary>Optional worktree NAME under <c>.claude/worktrees/</c>; defaults to the branch's last segment.</summary>
        public string Worktree { get; set; }

        /// <summary>
        /// Optional alternative to <see cref="Worktree"/>: the full path. Accepted only when it is exactly
        /// <c>&lt;main checkout&gt;/.claude/worktrees/&lt;name&gt;</c>; anything else is refused, not moved.
        /// </summary>
        public string WorktreePath { get; set; }

        /// <summary>
        /// Optional commit-ish a NEW branch starts at (default: the main checkout's branch). For a branch that
        /// already exists it is a check instead: the branch must contain it.
        /// </summary>
        public string BaseRef { get; set; }

        /// <summary>
        /// Optional (task 744d5641): the project whose brief blocks <c>{{block:name}}</c> in
        /// <see cref="InitialPrompt"/> refer to. It wins over <see cref="ProjectId"/>, which is used only when
        /// this is blank. spawn_helper fills it with the caller's own project.
        /// </summary>
        public string BriefProjectId { get; set; }
    }

    public class CloseSpawnedTerminalRequest
    {
        /// <summary>The helper's registered name, as spawn_helper returned it (terminalName).</summary>
        public string TerminalName { get; set; }

        /// <summary>
        /// Optional (task 7d977b9f): tell the helper first and wait for it to acknowledge, end its turn, or
        /// time out, then close. False (the default) closes at once, as before.
        /// </summary>
        public bool Graceful { get; set; }

        /// <summary>Longest graceful wait in seconds; default 60, clamped to [5, 600]. Ignored unless Graceful.</summary>
        public int? TimeoutSec { get; set; }
    }

    public class SpawnAgentProcessRequest
    {
        public string AgentName { get; set; }
        public string WorkingDir { get; set; }
        public string InitialPrompt { get; set; }
        public string McpConfigPath { get; set; }
        public string SpawnerName { get; set; }
        public string TaskDescription { get; set; }
        public string SubagentType { get; set; }
    }
}
