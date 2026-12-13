using System;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.MCPServer.Services
{
    /// <summary>
    /// Service for spawning new terminals programmatically.
    /// Provides callback mechanism for MainForm to handle actual terminal creation.
    /// Supports both ConPTY terminals and headless AgentProcess instances.
    /// </summary>
    public class SpawnService
    {
        /// <summary>
        /// Callback to spawn a new ConPTY terminal.
        /// Parameters: (agentName, agentType, workingDir, initialPrompt, spawnerName, spawnerDocId, requestedModel, helperWorktreePath).
        /// requestedModel is spawn_helper's optional model (ticket b0d2f090); null means the project's or
        /// the global helper model. A name the model allow-pattern rejects is refused with an error and no pane.
        /// spawnerDocId is the pane the caller's launch nonce PROVED, or null (ticket c8ee0eec: a helper
        /// in a folder no project owns inherits that pane's Claude profile); spawnerName is only what
        /// the caller said its name was.
        /// helperWorktreePath (task dbb3165a) is null, or a worktree SpawnController already made: the helper
        /// starts inside it, while workingDir stays the repository the project and launch command come from.
        /// Returns: (success, docId, errorMessage, terminalName) — terminalName is the identity the
        /// broker ACTUALLY registered (task 77d1182f): a requested name that was already held comes
        /// back suffixed ("Name-2"), so callers must report and address the returned name, not the
        /// one they asked for.
        /// </summary>
        public Func<string, string, string, string, string, string, string, string, Task<(bool success, string docId, string error, string terminalName)>> OnSpawnRequested { get; set; }

        /// <summary>
        /// Callback for a terminal the Owner starts from the phone (ticket 00166111):
        /// (agentName, workingDir, spawnerName). Separate from <see cref="OnSpawnRequested"/> so that "from the
        /// phone" is decided by the ROUTE that called, never by the spawner name, which any agent can type: such
        /// a terminal is not limited by, and does not count toward, "Max helpers at once".
        /// </summary>
        public Func<string, string, string, Task<(bool success, string docId, string error, string terminalName)>> OnPhoneSpawnRequested { get; set; }

        /// <summary>
        /// Callback to spawn a headless AgentProcess.
        /// Parameters: (agentName, workingDir, initialPrompt, mcpConfigPath, spawnerName, taskDescription, subagentType)
        /// Returns: (success, agentProcess, errorMessage)
        /// </summary>
        public Func<string, string, string, string, string, string, string, Task<(bool success, AgentProcess agent, string error)>> OnSpawnAgentRequested { get; set; }

        /// <summary>
        /// Spawned helpers' jobs, held until each helper collects its own (task 8b270b37). Lives here
        /// because this service is the singleton MainForm (which stores a job) and SpawnController (which
        /// serves the collect and status routes) already share. The MultiRemote gateway has no job route.
        /// </summary>
        public SpawnJobStore Jobs { get; } = new SpawnJobStore();

        /// <summary>
        /// Which proven pane spawned which helper pane (task 7f389704): SpawnController records into it
        /// and authorizes close_helper against it; MainForm forgets a pane when it leaves the dock.
        /// </summary>
        public SpawnedPaneRegistry Panes { get; } = new SpawnedPaneRegistry();

        /// <summary>
        /// Which helper pane was spawned into which worktree (task dbb3165a): SpawnController records into it,
        /// WorktreesController answers get_active_worktree from it for a helper with no active task, and
        /// MainForm forgets a pane when it leaves the dock.
        /// </summary>
        public HelperWorktreeRegistry HelperWorktrees { get; } = new HelperWorktreeRegistry();

        /// <summary>
        /// Which helper pane's job was expanded from which brief block versions (task 744d5641): SpawnController
        /// records into it, BriefBlocksController reads it to tell helpers a block changed, and MainForm forgets
        /// a pane when it leaves the dock.
        /// </summary>
        public BriefBlockUsageRegistry BlockUsage { get; } = new BriefBlockUsageRegistry();

        /// <summary>
        /// Graceful closes waiting on a helper (task 7d977b9f): SpawnController begins and ends them and serves
        /// the helper's ready_to_close acknowledgement.
        /// </summary>
        public GracefulCloseCoordinator GracefulClose { get; } = new GracefulCloseCoordinator();

        /// <summary>
        /// Callback that closes a terminal pane by DocId, set by MainForm (task 7f389704). It closes the
        /// pane exactly as clicking its tab's ✕ does, which kills the pane's process tree. Returns
        /// whether a pane with that DocId was open. Authorization is the caller's job, not this one's.
        /// </summary>
        public Func<string, Task<bool>> OnCloseRequested { get; set; }

        /// <summary>
        /// Closes the helper pane <paramref name="helperDocId"/>. The caller must already have checked
        /// that the requester spawned it. Returns (closed, error): error is set when MainForm has not
        /// registered the callback or the close threw; closed is false with no error when no pane with
        /// that DocId was open.
        /// </summary>
        public async Task<(bool closed, string error)> CloseSpawnedPaneAsync(string helperDocId)
        {
            if (OnCloseRequested == null)
            {
                return (false, "Close callback not registered. MainForm not initialized.");
            }

            try
            {
                return (await OnCloseRequested(helperDocId), null);
            }
            catch (Exception ex)
            {
                // MainForm closes inside Control.Invoke, which wraps what the close threw.
                return (false, $"Close failed: {(ex.InnerException ?? ex).Message}");
            }
        }

        /// <summary>
        /// Request to spawn a new teammate terminal (ConPTY mode).
        /// </summary>
        public async Task<(bool success, string docId, string error, string terminalName)> SpawnTeammateAsync(
            string agentName,
            string agentType,
            string workingDir,
            string initialPrompt,
            string spawnerName,
            string spawnerDocId = null,
            string requestedModel = null,
            string helperWorktreePath = null)
        {
            if (OnSpawnRequested == null)
            {
                return (false, null, "Spawn callback not registered. MainForm not initialized.", null);
            }

            if (string.IsNullOrWhiteSpace(agentName))
            {
                return (false, null, "Agent name is required", null);
            }

            // ⚠️ THE CANONICAL IDENTITY IS MINTED HERE (task c28e6177). Every comparison downstream —
            // the broker's uniqueness scan and row lookup, the plugin channel server's roster lookup and
            // isAddressedToMe — is untrimmed, deliberately. So " Alice" and "Alice" are two different
            // terminals from the moment a row exists, and the ONLY safe place to reconcile them is
            // before one does. Normalising here cannot merge two existing identities, because there is
            // nothing to merge yet; normalising in any of those comparisons would, which is why this
            // fix lives at the boundary and not there (task c28e6177 records the refusal).
            //
            // This is the choke point, not the only trim: all three HTTP surfaces (SpawnController's
            // two endpoints and the phone gateway's /api/spawn) trim before calling, because they echo
            // a requestedName back to the caller and it must be the name that was actually used. Those
            // are the same idempotent operation, not a second rule that could disagree — by the time
            // execution reaches here the value is usually already canonical. This line is what makes it
            // true for a caller that has not been written yet.
            agentName = agentName.Trim();

            try
            {
                var result = await OnSpawnRequested(agentName, agentType, workingDir, initialPrompt, spawnerName, spawnerDocId, requestedModel, helperWorktreePath);
                return result;
            }
            catch (Exception ex)
            {
                return (false, null, $"Spawn failed: {ex.Message}", null);
            }
        }

        /// <summary>
        /// Starts a terminal for the Owner's phone. Called ONLY by the phone gateway's <c>/api/spawn</c>
        /// (ticket 00166111); see <see cref="OnPhoneSpawnRequested"/>.
        /// </summary>
        public async Task<(bool success, string docId, string error, string terminalName)> SpawnFromPhoneAsync(
            string agentName, string workingDir, string spawnerName)
        {
            if (OnPhoneSpawnRequested == null)
                return (false, null, "Spawn callback not registered. MainForm not initialized.", null);
            if (string.IsNullOrWhiteSpace(agentName))
                return (false, null, "Agent name is required", null);

            try
            {
                // Trimmed for the same reason as SpawnTeammateAsync (task c28e6177).
                return await OnPhoneSpawnRequested(agentName.Trim(), workingDir, spawnerName);
            }
            catch (Exception ex)
            {
                return (false, null, $"Spawn failed: {ex.Message}", null);
            }
        }

        /// <summary>
        /// Request to spawn a headless AgentProcess (piped stdin/stdout mode).
        /// This is 100% reliable message delivery — no ConPTY injection needed.
        /// </summary>
        public async Task<(bool success, AgentProcess agent, string error)> SpawnAgentAsync(
            string agentName,
            string workingDir,
            string initialPrompt,
            string mcpConfigPath,
            string spawnerName,
            string taskDescription = null,
            string subagentType = null)
        {
            if (OnSpawnAgentRequested == null)
            {
                return (false, null, "Agent spawn callback not registered. MainForm not initialized.");
            }

            if (string.IsNullOrWhiteSpace(agentName))
            {
                return (false, null, "Agent name is required");
            }

            // Same canonical-identity rule as SpawnTeammateAsync above — a headless agent is registered
            // with the broker too, so it can hold a whitespace-variant name just as a pane can.
            agentName = agentName.Trim();

            try
            {
                var result = await OnSpawnAgentRequested(agentName, workingDir, initialPrompt, mcpConfigPath, spawnerName, taskDescription, subagentType);
                return result;
            }
            catch (Exception ex)
            {
                return (false, null, $"Agent spawn failed: {ex.Message}");
            }
        }
    }
}
