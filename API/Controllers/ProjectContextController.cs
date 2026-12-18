using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// Full CRUD for projects and their associations (agents, MCP servers, specialists, paths, prompts, skills).
    /// Also provides the "everything an agent needs" /context endpoint.
    /// </summary>
    [ApiController]
    [Route("api/projects")]
    public class ProjectContextController : ControllerBase
    {
        private readonly ProjectContextService _contextService;
        private readonly ProjectDatabase _projectDb;
        private readonly MessageBroker _broker;

        public ProjectContextController(ProjectContextService contextService, ProjectDatabase projectDb, MessageBroker broker)
        {
            _contextService = contextService;
            _projectDb = projectDb;
            _broker = broker;
        }

        #region Projects

        /// <summary>
        /// GET /api/projects — List all projects (rich model).
        /// </summary>
        [HttpGet]
        public IActionResult ListProjects()
        {
            var projects = _projectDb.GetAllRichProjects();
            return Ok(new { count = projects.Count, projects });
        }

        /// <summary>
        /// POST /api/projects — Create a new project.
        /// Body: { name (required), path (required), description, teamLead, defaultTerminal,
        ///         projectType, currentVersion, createdBy }
        /// Returns: { projectId, name, path } on success, 409 when the folder already holds a project
        /// (.claude/project.json or a database row; the detail names its id), 400 on missing required.
        /// Same shared creation path as the UI "New Project" dialog (MessageBroker.CreateProject).
        /// </summary>
        [HttpPost]
        public IActionResult CreateProject([FromBody] CreateProjectRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Name))
                return Problem(detail: "Project name is required", statusCode: 400);
            if (string.IsNullOrWhiteSpace(request.Path))
                return Problem(detail: "Project path is required", statusCode: 400);

            // Create folder if it doesn't already exist — matches the UI button behavior
            // (Directory.CreateDirectory is a no-op for existing folders).
            // CA3003: path comes from an authenticated local API caller's project registration request.
            #pragma warning disable CA3003
            try { Directory.CreateDirectory(request.Path); }
            #pragma warning restore CA3003
            catch (System.Exception ex)
            {
                return Problem(detail: $"Failed to create project folder: {ex.Message}", statusCode: 400);
            }

            if (!MultiTerminal.Services.ExistingProjectChoice.IsValid(request.ExistingProject))
                return Problem(detail: "existingProject must be \"restore\" or \"new\"", statusCode: 400);

            var result = _broker.CreateProject(
                name: request.Name,
                description: request.Description,
                createdBy: string.IsNullOrEmpty(request.CreatedBy) ? "api" : request.CreatedBy,
                path: request.Path,
                teamLead: request.TeamLead,
                defaultTerminal: request.DefaultTerminal,
                projectType: request.ProjectType,
                currentVersion: request.CurrentVersion,
                existingProject: request.ExistingProject);

            // An occupied folder is a conflict, not a malformed request (task 9f95ab0c). The detail
            // names the existing id (or says the project.json is unreadable); nothing is reused or overwritten.
            if (!result.Success && result.FolderOccupied)
                return Problem(detail: result.Error, statusCode: 409);
            if (!result.Success)
                return Problem(detail: result.Error ?? "Failed to create project", statusCode: 400);

            return Ok(new
            {
                projectId = result.ProjectId,
                name = request.Name,
                path = request.Path,
            });
        }

        /// <summary>
        /// GET /api/projects/{projectId} — Get a single project (rich model).
        /// </summary>
        [HttpGet("{projectId}")]
        public IActionResult GetProject(string projectId)
        {
            // Don't match the literal segments "contexts"
            if (projectId == "contexts") return GetAllProjectContexts();

            var project = _projectDb.GetRichProject(projectId);
            if (project == null)
                return Problem(detail: $"Project '{projectId}' not found", statusCode: 404);

            return Ok(project);
        }

        /// <summary>
        /// PATCH /api/projects/{projectId} — Update individual project fields.
        /// Body: { "fields": { "name": "...", "deploy_path": "..." } }
        /// </summary>
        [HttpPatch("{projectId}")]
        public IActionResult UpdateProject(string projectId, [FromBody] UpdateProjectRequest request)
        {
            if (request?.Fields == null || request.Fields.Count == 0)
                return Problem(detail: "No fields provided", statusCode: 400);

            var updated = new List<string>();
            var rejected = new List<string>();

            bool claudeProfileWritten = false;
            foreach (var kvp in request.Fields)
            {
                // Extra Claude flags (ticket 5380b6fb) go onto other terminals' command lines (a --plugin-dir
                // loads hooks into every terminal of the project), so only the Owner sets them, in the project
                // settings form. This endpoint is what agents reach through update_project.
                if (IsClaudeExtraArgsField(kvp.Key))
                {
                    rejected.Add(kvp.Key);
                    continue;
                }

                // Max helpers at once (ticket 6294c8d9) is the limit on the agents that call this endpoint,
                // so an agent must not raise its own: Owner-only, like the extra flags above.
                string fieldError = MaxHelpersFieldError(kvp.Key)
                    // An agent must not switch off the checks on itself or its project (ticket f5ba0186).
                    ?? PermissionModeFieldError(kvp.Key)
                    // Icon and Icon colour get the settings form's check (GitHub #77), with the reason.
                    ?? IconFieldError(kvp.Key, kvp.Value);
                if (fieldError != null)
                {
                    rejected.Add($"{kvp.Key} ({fieldError})");
                    continue;
                }

                if (_projectDb.UpdateProjectField(projectId, kvp.Key, kvp.Value))
                {
                    updated.Add(kvp.Key);
                    claudeProfileWritten |= IsClaudeProfileField(kvp.Key);
                }
                else
                {
                    rejected.Add(kvp.Key);
                }
            }

            // The database row is the authority and is already written. Bring the project.json copy
            // along so it does not go stale (ticket c8ee0eec); a failure is logged and never fails the
            // request, because the edit DID happen.
            if (claudeProfileWritten)
                SyncProjectJsonClaudeProfile(projectId);

            return Ok(new { updated, rejected });
        }

        private static string IconFieldError(string field, string value)
        {
            if (string.Equals(field, "icon", System.StringComparison.OrdinalIgnoreCase))
                return MultiTerminal.Services.ProjectIcon.ValidateIcon(value);
            if (string.Equals(field, "iconColor", System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(field, "icon_color", System.StringComparison.OrdinalIgnoreCase))
                return MultiTerminal.Services.ProjectIcon.ValidateColor(value);
            return null;
        }

        /// <summary>
        /// The refusal for Max helpers at once on this endpoint (ticket 6294c8d9), or null for any other
        /// field. Every value is refused: the Owner sets it in the project's settings (saved through
        /// ProjectSettingsService, not this endpoint) or the New Project window.
        /// </summary>
        internal static string MaxHelpersFieldError(string field)
        {
            if (!string.Equals(field, "maxHelpers", System.StringComparison.OrdinalIgnoreCase)
                && !string.Equals(field, "max_helpers", System.StringComparison.OrdinalIgnoreCase))
                return null;
            return "Max helpers at once is set by the Owner in the project's settings or the New Project window, not here.";
        }

        /// <summary>
        /// The refusal for the permission mode on this endpoint (ticket f5ba0186), or null for any other field.
        /// Every value is refused: the Owner sets it in the project's settings, which do not save through here.
        /// </summary>
        internal static string PermissionModeFieldError(string field)
        {
            if (!string.Equals(field, "claudePermissionMode", System.StringComparison.OrdinalIgnoreCase)
                && !string.Equals(field, "claude_permission_mode", System.StringComparison.OrdinalIgnoreCase))
                return null;
            return "The permission mode is set by the Owner in the project's settings, not here.";
        }

        /// <summary>
        /// Why this endpoint will not delete <paramref name="project"/>, or null when it may. Deleting a project
        /// and registering its folder again would drop the Owner's permission mode for it, which is the same as
        /// changing it (ticket f5ba0186, security review). Deleting it in MultiTerminal does not go through here.
        /// </summary>
        internal static string PermissionModeDeleteError(MultiTerminal.Models.Project project) =>
            string.IsNullOrWhiteSpace(project?.ClaudePermissionMode) ? null
                : "This project has its own Permission mode, so only the Owner can delete it, in MultiTerminal.";

        private static bool IsClaudeProfileField(string field) =>
            string.Equals(field, "claudeProfile", System.StringComparison.OrdinalIgnoreCase)
            || string.Equals(field, "claude_profile", System.StringComparison.OrdinalIgnoreCase);

        internal static bool IsClaudeExtraArgsField(string field) =>
            string.Equals(field, "claudeExtraArgs", System.StringComparison.OrdinalIgnoreCase)
            || string.Equals(field, "claude_extra_args", System.StringComparison.OrdinalIgnoreCase);

        private void SyncProjectJsonClaudeProfile(string projectId)
        {
            try
            {
                var row = _projectDb.GetRichProject(projectId);
                var projectService = _broker?.ProjectService;
                if (row == null || projectService == null)
                    return;

                string staleReason = projectService.SyncProjectJsonClaudeProfile(row.Path, row.Id, row.ClaudeProfile);
                if (staleReason != null)
                    _broker.DebugLogService?.Warning("ProjectContextController", $"Project '{row.Name}' ({row.Id}): the Claude profile was saved in the database, but its project.json copy is stale: {staleReason}.");
            }
            catch (System.Exception ex)
            {
                _broker?.DebugLogService?.Warning("ProjectContextController", $"Project {projectId}: the Claude profile was saved in the database, but syncing its project.json copy failed: {ex.Message}");
            }
        }

        /// <summary>
        /// DELETE /api/projects/{projectId} — Unregister/delete a project.
        /// Query: deleteLocalConfig (default false — also delete the on-disk .claude/project.json),
        ///        deletedBy (default "api" — attributed in the activity feed).
        /// Routes through MessageBroker.DeleteProject (canonical path): unregisters the project
        /// (fires ProjectRemoved so CodeGraphWatcher drops its watcher), evicts its code-graph rows,
        /// and records activity. Associated tasks are NOT deleted.
        /// Returns 200 { success, projectId } on success, 404 on unknown id.
        /// </summary>
        [HttpDelete("{projectId}")]
        public IActionResult DeleteProject(string projectId, [FromQuery] bool deleteLocalConfig = false, [FromQuery] string deletedBy = null)
        {
            string ownerOnly = PermissionModeDeleteError(_projectDb.GetRichProject(projectId));
            if (ownerOnly != null)
                return Problem(detail: ownerOnly, statusCode: 403);

            var result = _broker.DeleteProject(
                projectId,
                string.IsNullOrWhiteSpace(deletedBy) ? "api" : deletedBy,
                deleteLocalConfig);

            if (!result.Success)
                return Problem(detail: result.Error ?? $"Project '{projectId}' not found", statusCode: 404);

            return Ok(new { projectId });
        }

        /// <summary>
        /// GET /api/projects/{projectId}/context — Full context with all associations.
        /// </summary>
        [HttpGet("{projectId}/context")]
        public IActionResult GetProjectContext(string projectId)
        {
            var context = _contextService.GetProjectContext(projectId);
            if (context == null)
                return Problem(detail: $"Project '{projectId}' not found", statusCode: 404);

            return Ok(context);
        }

        /// <summary>
        /// GET /api/projects/contexts — All projects with full association data.
        /// </summary>
        [HttpGet("contexts")]
        public IActionResult GetAllProjectContexts()
        {
            var contexts = _contextService.GetAllProjectContexts();
            return Ok(new { count = contexts.Count, contexts });
        }

        #endregion

        #region Agents

        /// <summary>
        /// POST /api/projects/{projectId}/agents
        /// Body: { "agentName": "...", "role": "...", "preferredModel": "..." }
        /// </summary>
        [HttpPost("{projectId}/agents")]
        public IActionResult AddAgent(string projectId, [FromBody] AddAgentRequest request)
        {
            _projectDb.SaveProjectAgent(new MultiTerminal.Models.ProjectAgent
            {
                ProjectId = projectId,
                AgentName = request.AgentName,
                Role = request.Role,
                PreferredModel = request.PreferredModel
            }, writeExtraArgs: false); // Owner-only (ticket 5380b6fb): an existing row keeps its extra flags.
            return Ok();
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/agents/{agentName}
        /// </summary>
        [HttpDelete("{projectId}/agents/{agentName}")]
        public IActionResult RemoveAgent(string projectId, string agentName)
        {
            var deleted = _projectDb.DeleteProjectAgent(projectId, agentName);
            if (!deleted)
                return Problem(detail: $"Agent '{agentName}' not found on project '{projectId}'", statusCode: 404);

            return Ok();
        }

        #endregion

        #region MCP Servers

        /// <summary>
        /// POST /api/projects/{projectId}/mcp-servers
        /// Body: { "serverName": "...", "isEnabled": true }
        /// </summary>
        [HttpPost("{projectId}/mcp-servers")]
        public IActionResult AddMcpServer(string projectId, [FromBody] AddMcpServerRequest request)
        {
            _projectDb.SaveProjectMcpServer(new MultiTerminal.Models.ProjectMcpServer
            {
                ProjectId = projectId,
                ServerName = request.ServerName,
                IsEnabled = request.IsEnabled
            });
            return Ok();
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/mcp-servers/{serverName}
        /// </summary>
        [HttpDelete("{projectId}/mcp-servers/{serverName}")]
        public IActionResult RemoveMcpServer(string projectId, string serverName)
        {
            var deleted = _projectDb.DeleteProjectMcpServer(projectId, serverName);
            if (!deleted)
                return Problem(detail: $"MCP server '{serverName}' not found on project '{projectId}'", statusCode: 404);

            return Ok();
        }

        #endregion

        #region Specialist Agents

        /// <summary>
        /// POST /api/projects/{projectId}/specialists
        /// Body: { "agentType": "...", "isEnabled": true, "customPrompt": "..." }
        /// </summary>
        [HttpPost("{projectId}/specialists")]
        public IActionResult AddSpecialist(string projectId, [FromBody] AddSpecialistRequest request)
        {
            _projectDb.SaveProjectSpecialistAgent(new MultiTerminal.Models.ProjectSpecialistAgent
            {
                ProjectId = projectId,
                AgentType = request.AgentType,
                IsEnabled = request.IsEnabled,
                CustomPrompt = request.CustomPrompt
            });
            return Ok();
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/specialists/{agentType}
        /// </summary>
        [HttpDelete("{projectId}/specialists/{agentType}")]
        public IActionResult RemoveSpecialist(string projectId, string agentType)
        {
            var deleted = _projectDb.DeleteProjectSpecialistAgent(projectId, agentType);
            if (!deleted)
                return Problem(detail: $"Specialist '{agentType}' not found on project '{projectId}'", statusCode: 404);

            return Ok();
        }

        #endregion

        #region Paths

        /// <summary>
        /// POST /api/projects/{projectId}/paths
        /// Body: { "pathType": "...", "pathValue": "...", "description": "..." }
        /// </summary>
        [HttpPost("{projectId}/paths")]
        public IActionResult AddPath(string projectId, [FromBody] AddPathRequest request)
        {
            var id = _projectDb.SaveProjectPath(new MultiTerminal.Models.ProjectPath
            {
                ProjectId = projectId,
                PathType = request.PathType,
                PathValue = request.PathValue,
                Description = request.Description
            });
            return Ok(new { id });
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/paths/{pathId}
        /// </summary>
        [HttpDelete("{projectId}/paths/{pathId:int}")]
        public IActionResult RemovePath(string projectId, int pathId)
        {
            var deleted = _projectDb.DeleteProjectPath(pathId);
            if (!deleted)
                return Problem(detail: $"Path {pathId} not found", statusCode: 404);

            return Ok();
        }

        #endregion

        #region Prompts

        /// <summary>
        /// POST /api/projects/{projectId}/prompts
        /// Body: { "promptType": "...", "promptText": "...", "displayOrder": 0 }
        /// </summary>
        [HttpPost("{projectId}/prompts")]
        public IActionResult AddPrompt(string projectId, [FromBody] AddPromptRequest request)
        {
            var id = _projectDb.SaveProjectPrompt(new MultiTerminal.Models.ProjectPromptEntry
            {
                ProjectId = projectId,
                PromptType = request.PromptType,
                PromptText = request.PromptText,
                DisplayOrder = request.DisplayOrder
            });
            return Ok(new { id });
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/prompts/{promptId}
        /// </summary>
        [HttpDelete("{projectId}/prompts/{promptId:int}")]
        public IActionResult RemovePrompt(string projectId, int promptId)
        {
            var deleted = _projectDb.DeleteProjectPrompt(promptId);
            if (!deleted)
                return Problem(detail: $"Prompt {promptId} not found", statusCode: 404);

            return Ok();
        }

        #endregion

        #region Skills

        /// <summary>
        /// POST /api/projects/{projectId}/skills
        /// Body: { "skillName": "...", "isEnabled": true }
        /// </summary>
        [HttpPost("{projectId}/skills")]
        public IActionResult AddSkill(string projectId, [FromBody] AddSkillRequest request)
        {
            _projectDb.SaveProjectSkill(new MultiTerminal.Models.ProjectSkill
            {
                ProjectId = projectId,
                SkillName = request.SkillName,
                IsEnabled = request.IsEnabled
            });
            return Ok();
        }

        /// <summary>
        /// DELETE /api/projects/{projectId}/skills/{skillName}
        /// </summary>
        [HttpDelete("{projectId}/skills/{skillName}")]
        public IActionResult RemoveSkill(string projectId, string skillName)
        {
            var deleted = _projectDb.DeleteProjectSkill(projectId, skillName);
            if (!deleted)
                return Problem(detail: $"Skill '{skillName}' not found on project '{projectId}'", statusCode: 404);

            return Ok();
        }

        #endregion

        #region Request DTOs

        public class CreateProjectRequest
        {
            public string Name { get; set; }
            public string Path { get; set; }
            public string Description { get; set; }
            public string TeamLead { get; set; }
            public string DefaultTerminal { get; set; }
            public string ProjectType { get; set; }
            public string CurrentVersion { get; set; }
            public string CreatedBy { get; set; }

            /// <summary>
            /// For a folder holding an unregistered project's .claude/project.json (GitHub #102): "restore" brings
            /// that project back, "new" sets the file aside and creates a new project. Null refuses with a 409.
            /// </summary>
            public string ExistingProject { get; set; }
        }

        public class UpdateProjectRequest
        {
            public Dictionary<string, string> Fields { get; set; }
        }

        public class AddAgentRequest
        {
            public string AgentName { get; set; }
            public string Role { get; set; }
            public string PreferredModel { get; set; }
        }

        public class AddMcpServerRequest
        {
            public string ServerName { get; set; }
            public bool IsEnabled { get; set; } = true;
        }

        public class AddSpecialistRequest
        {
            public string AgentType { get; set; }
            public bool IsEnabled { get; set; } = true;
            public string CustomPrompt { get; set; }
        }

        public class AddPathRequest
        {
            public string PathType { get; set; }
            public string PathValue { get; set; }
            public string Description { get; set; }
        }

        public class AddPromptRequest
        {
            public string PromptType { get; set; }
            public string PromptText { get; set; }
            public int DisplayOrder { get; set; }
        }

        public class AddSkillRequest
        {
            public string SkillName { get; set; }
            public bool IsEnabled { get; set; } = true;
        }

        #endregion
    }
}
