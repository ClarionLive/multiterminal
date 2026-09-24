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

        public BriefBlocksController(BriefBlockStore store, SpawnService spawnService, MessageBroker broker)
        {
            _store = store;
            _spawnService = spawnService;
            _broker = broker;
        }

        /// <summary>
        /// Saves the next version of a block. With <c>notifyHelpers</c>, every helper that was spawned with an
        /// OLDER version of this block and is still connected in the same pane is sent the new text. The
        /// result lists who was told and who could not be.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Save([FromBody] SaveBriefBlockRequest request)
        {
            if (request == null)
                return Problem(detail: "A body is required.", statusCode: 400);

            string projectId = request.ProjectId?.Trim();
            string name = request.Name?.Trim();

            BriefBlock saved;
            try
            {
                saved = _store.Save(projectId, name, request.Content, request.UpdatedBy?.Trim());
            }
            catch (ArgumentException ex)
            {
                return Problem(detail: ex.Message, statusCode: 400);
            }

            var notified = new List<object>();
            var notNotified = new List<object>();
            var stale = _spawnService.BlockUsage.FindStale(projectId, name, saved.Version);
            // The broker sends only FROM a connected terminal, so the notice goes out under updatedBy's name.
            bool senderLive = !string.IsNullOrEmpty(saved.CreatedBy) && _broker?.GetTerminal(saved.CreatedBy) != null;
            if (request.NotifyHelpers && !senderLive)
            {
                foreach (var user in stale)
                    notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason = $"updatedBy '{saved.CreatedBy}' is not a connected terminal, so there is no one to send the notice from" });
            }
            else if (request.NotifyHelpers)
            {
                foreach (var user in stale)
                {
                    // Addressed by DocId, and only if that pane is still connected: a later pane can hold the
                    // same name, and it was never given the old text.
                    var live = _broker?.GetTerminal(user.HelperDocId);
                    if (live == null || !string.Equals(live.DocId, user.HelperDocId, StringComparison.Ordinal))
                    {
                        notNotified.Add(new { helper = user.HelperName, versionHeld = user.VersionHeld, reason = "no longer connected" });
                        continue;
                    }

                    string message =
                        $"📋 Brief block '{name}' changed: version {saved.Version} replaces version {user.VersionHeld}, which your job was built from"
                        + $"{(string.IsNullOrEmpty(saved.CreatedBy) ? string.Empty : $" (saved by {saved.CreatedBy})")}. "
                        + "From now on follow this text in place of the old one; the rest of your job is unchanged.\n\n"
                        + saved.Content;

                    var sent = await _broker.SendMessage(saved.CreatedBy, user.HelperDocId, message, "high");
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

        public string UpdatedBy { get; set; }

        /// <summary>Send the new text to connected helpers spawned with an older version of this block.</summary>
        public bool NotifyHelpers { get; set; }
    }
}
