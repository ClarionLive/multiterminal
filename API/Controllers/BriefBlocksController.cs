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
        /// <para><b>Identity comes from the launch nonce</b> (pipeline Run 1, security + adversary). When the
        /// caller's nonce resolves to a connected pane, that pane's name is recorded as the author and is the
        /// notice's sender, whatever <c>updatedBy</c> says; and only helpers recorded as spawned by that pane
        /// are notified. Without a proven pane the block is still saved, under the typed <c>updatedBy</c>, but
        /// nobody is notified: MT does not send "follow this text" to a helper on an unproven name's behalf.</para>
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

            // A block in a project nobody registered can never be referenced by a spawn that resolves its
            // project, and only grows the table (pipeline Run 1, security).
            if (_projects != null && !string.IsNullOrEmpty(projectId) && _projects.GetRichProject(projectId) == null)
                return Problem(detail: $"Project '{projectId}' is not registered; nothing was saved.", statusCode: 404);

            var caller = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            string author = caller?.Name ?? request.UpdatedBy?.Trim();

            BriefBlock saved;
            try
            {
                saved = _store.Save(projectId, name, request.Content, author);
            }
            catch (ArgumentException ex)
            {
                return Problem(detail: ex.Message, statusCode: 400);
            }

            var notified = new List<object>();
            var notNotified = new List<object>();
            var stale = _spawnService.BlockUsage.FindStale(projectId, name, saved.Version);
            if (request.NotifyHelpers && caller == null)
            {
                foreach (var user in stale)
                    notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason = "the request did not prove its pane with a launch nonce, so no notice was sent" });
            }
            else if (request.NotifyHelpers)
            {
                foreach (var user in stale)
                {
                    string reason = WhyNotNotify(caller, launchNonce, user, projectId, name, saved.Version);
                    if (reason != null)
                    {
                        notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason });
                        continue;
                    }

                    string message =
                        $"📋 Brief block '{name}' changed: version {saved.Version} replaces version {user.VersionHeld}, which your job was built from"
                        + $" (saved by {caller.Name}). "
                        + "From now on follow this text in place of the old one; the rest of your job is unchanged.\n\n"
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

                // Helpers on an older version. When notifyHelpers was false this is who WOULD have been told.
                helpersOnOlderVersion = stale.Select(s => new { helper = s.HelperName, versionHeld = s.VersionHeld }).ToArray(),
                notified,
                notNotified,
            });
        }

        /// <summary>Why a stale helper is NOT sent the new version, or null when it should be.</summary>
        private string WhyNotNotify(MultiTerminal.MCPServer.Models.TerminalInfo caller, string launchNonce, BriefBlockUsageRegistry.StaleUser user, string projectId, string name, int version)
        {
            // Only the caller's own helpers: send_message can already reach anyone, but this notice is worded by
            // MT as "follow this text", so it goes only where the caller is the recorded spawner.
            bool mine = _spawnService.Panes.FindForSpawner(caller.DocId, launchNonce, user.HelperName)
                .Any(e => string.Equals(e.HelperDocId, user.HelperDocId, StringComparison.Ordinal));
            if (!mine)
                return "not a helper you spawned";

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
        /// Who is saving. Recorded as the version's createdBy, since every save creates a version. Used only when
        /// the request carries no launch nonce; a proven pane's own name replaces it.
        /// </summary>
        public string UpdatedBy { get; set; }

        /// <summary>Send the new text to connected helpers spawned with an older version of this block.</summary>
        public bool NotifyHelpers { get; set; }
    }
}
