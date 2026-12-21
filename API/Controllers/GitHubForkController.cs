using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// <c>POST /api/github/fork</c>: fork a repository into one of the Owner's saved accounts (task 5268da3a).
    /// Nothing is made until the Owner presses "Make the fork" in an MT window, and the account's login stays
    /// inside MT (<see cref="GitHubForkService"/>). The caller proves its pane with its launch nonce, so the
    /// window names the pane that is really asking. Its own controller so the phone gateway never mounts it.
    /// </summary>
    [ApiController]
    [Route("api/github/fork")]
    public class GitHubForkController : ControllerBase
    {
        private readonly GitHubForkService _forks;
        private readonly MessageBroker _broker;

        public GitHubForkController(GitHubForkService forks, MessageBroker broker)
        {
            _forks = forks;
            _broker = broker;
        }

        [HttpPost]
        public async Task<IActionResult> Fork(
            [FromBody] GitHubForkRequest request,
            [FromHeader(Name = SpawnController.LaunchNonceHeader)] string launchNonce = null,
            CancellationToken cancellationToken = default)
        {
            var remote = HttpContext?.Connection?.RemoteIpAddress;
            if (remote != null && !IPAddress.IsLoopback(remote))
                return Problem(detail: "Forks can only be asked for from this computer.", statusCode: 403);

            var pane = _broker?.GetConnectedPaneByLaunchNonce(launchNonce);
            if (pane == null)
            {
                // One message for every reason, as the token mint does: the difference only helps someone probing.
                return Problem(detail: "This request did not present the launch nonce of a connected MultiTerminal pane.", statusCode: 401);
            }

            var result = await _forks.ForkAsync(pane.Name, request?.Login, request?.Owner, request?.Repo, cancellationToken).ConfigureAwait(false);
            return ToResponse(result);
        }

        /// <summary>The HTTP form of a result. Internal for the tests.</summary>
        internal IActionResult ToResponse(GitHubForkResult result)
        {
            switch (result.Status)
            {
                case GitHubForkStatus.Done:
                    return Ok(new { result = "done", fullName = result.FullName, url = result.Url, message = result.Message });
                case GitHubForkStatus.StillCopying:
                    return StatusCode(202, new { result = "copying", fullName = result.FullName, url = result.Url, message = result.Message });
                case GitHubForkStatus.NotApproved:
                    return Ok(new { result = "not_approved", message = result.Message });
                case GitHubForkStatus.BadRequest:
                    return Problem(detail: result.Message, statusCode: 400);
                case GitHubForkStatus.NoAccount:
                    return Problem(detail: result.Message, statusCode: 404);
                case GitHubForkStatus.Busy:
                    return Problem(detail: result.Message, statusCode: 503);
                default:
                    return Problem(detail: result.Message, statusCode: 502);
            }
        }
    }

    /// <summary>Body of a fork request. The nonce travels in a header.</summary>
    public sealed class GitHubForkRequest
    {
        /// <summary>The saved GitHub account the fork goes into.</summary>
        public string Login { get; set; }

        /// <summary>The original repository's owner.</summary>
        public string Owner { get; set; }

        /// <summary>The original repository's name.</summary>
        public string Repo { get; set; }
    }
}
