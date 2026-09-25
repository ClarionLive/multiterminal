using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// Brief blocks (task 744d5641): named, versioned text a PM saves once per project and references from
    /// spawn_helper jobs as <c>{{block:name}}</c>. SpawnController expands the references; this controller
    /// saves and reads the blocks, and can tell running helpers that a block they were given has changed.
    /// </summary>
    [ApiController]
    [Route("api/brief-blocks")]
    public class BriefBlocksController : ControllerBase
    {
        private readonly BriefBlockStore _store;
        private readonly SpawnService _spawnService;
        private readonly MessageBroker _broker;
        private readonly ProjectDatabase _projects;

        public BriefBlocksController(BriefBlockStore store, SpawnService spawnService, MessageBroker broker, ProjectDatabase projects = null)
        {
            _store = store;
            _spawnService = spawnService;
            _broker = broker;
            _projects = projects;
        }

        /// <summary>
        /// Saves the next version of a block. With <c>notifyHelpers</c>, the new text is sent to every helper
        /// THE CALLER SPAWNED that was given an older "latest" version of this block, is still connected in the
        /// same pane, and has collected its job. The result lists who was told and why anyone was not.
        /// <para><b>Identity comes from the launch nonce</b> (pipeline Runs 1-2, security + adversary). A save
        /// must come from a connected MultiTerminal pane proven by its nonce (401 otherwise). That pane's name is
        /// the version's author and the notice's sender, whatever <c>updatedBy</c> says, so every recorded author
        /// is a proven one and the spawn result's "written by you" check cannot be spoofed by typing a name. Only
        /// helpers that pane spawned are notified, and only they are named in the result; other PMs' helpers on
        /// an older version are only counted.</para>
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Save(
            [FromBody] SaveBriefBlockRequest request,
            [FromHeader(Name = SpawnController.LaunchNonceHeader)] string launchNonce = null)
        {
            if (request == null)
                return Problem(detail: "A body is required.", statusCode: 400);

            string projectId = request.ProjectId?.Trim();
            string name = request.Name?.Trim();

            var caller = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            if (caller == null || string.IsNullOrEmpty(caller.DocId))
            {
                return StatusCode(401, new
                {
                    error = "This request did not present the launch nonce of a connected MultiTerminal pane. "
                          + "Brief blocks become other agents' instructions, so only a proven pane can save one.",
                });
            }

            // A block in a project nobody registered can never be referenced by a spawn that resolves its
            // project, and only grows the table (pipeline Run 1, security).
            if (_projects != null && !string.IsNullOrEmpty(projectId) && _projects.GetRichProject(projectId) == null)
                return Problem(detail: $"Project '{projectId}' is not registered; nothing was saved.", statusCode: 404);

            BriefBlock saved;
            try
            {
                saved = _store.Save(projectId, name, request.Content, caller.Name);
            }
            catch (ArgumentException ex)
            {
                return Problem(detail: ex.Message, statusCode: 400);
            }

            // Only the caller's own helpers are named; others' are counted, so a save does not reveal who
            // another PM is running (pipeline Run 2, security).
            var notified = new List<object>();
            var notNotified = new List<object>();
            var allStale = _spawnService.BlockUsage.FindStale(projectId, name, saved.Version);
            var stale = allStale.Where(u => SpawnedBy(caller, launchNonce, u)).ToList();
            int othersStale = allStale.Count - stale.Count;
            if (request.NotifyHelpers)
            {
                foreach (var user in stale)
                {
                    string reason = WhyNotNotify(user, projectId, name, saved.Version);
                    if (reason != null)
                    {
                        notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason });
                        continue;
                    }

                    string message =
                        $"📋 Brief block '{name}' changed: version {saved.Version} replaces version {user.VersionHeld}, which your job was built from"
                        + $" (saved by {caller.Name}). "
                        + "From now on follow this text in place of the old one; the rest of your job is unchanged. "
                        // Two saves close together can deliver their notices out of order; the version number
                        // lets the helper keep the newest (pipeline Run 2, debugger).
                        + $"If you have already been sent a version of '{name}' newer than {saved.Version}, ignore this one.\n\n"
                        + saved.Content;

                    var sent = await _broker.SendMessage(caller.Name, user.HelperDocId, message, "high");
                    if (sent.Success)
                    {
                        _spawnService.BlockUsage.MarkUpdated(user.HelperDocId, name, saved.Version);
                        notified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld });
                    }
                    else
                    {
                        notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason = sent.Error ?? "send failed" });
                    }
                }
            }

            return Ok(new
            {
                projectId = saved.ProjectId,
                name = saved.Name,
                version = saved.Version,
                chars = saved.Content.Length,

                // YOUR helpers on an older version. When notifyHelpers was false this is who WOULD have been told.
                helpersOnOlderVersion = stale.Select(s => new { helper = s.HelperName, versionHeld = s.VersionHeld }).ToArray(),
                otherHelpersOnOlderVersion = othersStale,
                notified,
                notNotified,
            });
        }

        /// <summary>
        /// Whether the proven caller is the recorded spawner of this helper pane. send_message can already reach
        /// anyone, but a block notice is worded by MT as "follow this text", so it only goes where the caller
        /// spawned the helper.
        /// </summary>
        private bool SpawnedBy(MultiTerminal.MCPServer.Models.TerminalInfo caller, string launchNonce, BriefBlockUsageRegistry.StaleUser user)
            => _spawnService.Panes.FindForSpawner(caller.DocId, launchNonce, user.HelperName)
                .Any(e => string.Equals(e.HelperDocId, user.HelperDocId, StringComparison.Ordinal));

        /// <summary>Why one of the caller's stale helpers is NOT sent the new version, or null when it should be.</summary>
        private string WhyNotNotify(BriefBlockUsageRegistry.StaleUser user, string projectId, string name, int version)
        {
            // Addressed by DocId, and only if that exact pane is connected: a later pane can hold the same name.
            var live = _broker?.GetTerminal(user.HelperDocId);
            if (live == null || !string.Equals(live.DocId, user.HelperDocId, StringComparison.Ordinal))
                return "no longer connected";

            // A helper that has not collected its job yet would get the notice before (or instead of) the job it
            // refers to, and a notice sent before its session listens is dropped while the send reports success.
            var job = _spawnService.Jobs.Get(user.HelperDocId);
            if (job != null && !job.IsCollected)
                return "it has not collected its job yet; its job still carries the older version";

            // Two saves close together: do not send a version that a newer save has already replaced.
            var latest = _store.Get(projectId, name);
            if (latest != null && latest.Version != version)
                return $"version {latest.Version} was saved meanwhile";

            return null;
        }

        /// <summary>The latest version of every block in a project, with a short preview instead of the text.</summary>
        [HttpGet]
        public IActionResult List([FromQuery] string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return Problem(detail: "projectId is required.", statusCode: 400);

            var blocks = _store.ListLatest(projectId.Trim()).Select(b => new
            {
                name = b.Name,
                version = b.Version,
                chars = b.Content.Length,
                createdBy = b.CreatedBy,
                createdUtc = b.CreatedUtc,
                preview = b.Content.Length <= 160 ? b.Content : b.Content.Substring(0, 160) + "…",
            }).ToArray();

            return Ok(new { projectId = projectId.Trim(), blocks });
        }

        /// <summary>One block's full text: the latest version, or <paramref name="version"/>.</summary>
        [HttpGet("{projectId}/{name}")]
        public IActionResult Get(string projectId, string name, [FromQuery] int? version = null)
        {
            var b = _store.Get(projectId?.Trim(), name?.Trim(), version);
            if (b == null)
            {
                return Problem(
                    detail: version.HasValue
                        ? $"Project '{projectId}' has no version {version} of brief block '{name}'."
                        : $"Project '{projectId}' has no brief block named '{name}'.",
                    statusCode: 404);
            }

            return Ok(new
            {
                projectId = b.ProjectId,
                name = b.Name,
                version = b.Version,
                content = b.Content,
                createdBy = b.CreatedBy,
                createdUtc = b.CreatedUtc,
            });
        }
    }

    public class SaveBriefBlockRequest
    {
        public string ProjectId { get; set; }

        public string Name { get; set; }

        public string Content { get; set; }

        /// <summary>
        /// Informational only. The version's createdBy is always the name of the pane proven by the launch nonce;
        /// this typed value is never recorded (pipeline Run 2, security: a typed author could be spoofed).
        /// </summary>
        public string UpdatedBy { get; set; }

        /// <summary>Send the new text to connected helpers spawned with an older version of this block.</summary>
        public bool NotifyHelpers { get; set; }
    }
}
