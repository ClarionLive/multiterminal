using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Models;

namespace MultiTerminal.Services
{
    /// <summary>What <see cref="GitHubForkService.ForkAsync"/> did.</summary>
    public enum GitHubForkStatus
    {
        /// <summary>The fork is there (made now, or it was there already).</summary>
        Done,

        /// <summary>GitHub accepted the fork and was still copying it when MT stopped waiting.</summary>
        StillCopying,

        /// <summary>A name in the request is not a GitHub account or repository name.</summary>
        BadRequest,

        /// <summary>The Owner pressed Don't, closed the window, or did not answer.</summary>
        NotApproved,

        /// <summary>Another fork request is waiting, or MT's window is not ready.</summary>
        Busy,

        /// <summary>No saved account (with a login stored) has that name.</summary>
        NoAccount,

        /// <summary>GitHub refused or could not be reached.</summary>
        GitHubFailed,
    }

    /// <summary>The answer to a fork request. <c>Message</c> is MT's own wording, never GitHub's text.</summary>
    public sealed record GitHubForkResult(GitHubForkStatus Status, string Message, string FullName = null, string Url = null);

    /// <summary>What the confirmation window shows.</summary>
    /// <param name="AskedBy">The MT name of the pane that asked.</param>
    /// <param name="Repository">The original, <c>owner/name</c>, as GitHub spells it.</param>
    /// <param name="Login">The account the fork goes into.</param>
    /// <param name="IsPublic">Whether the original, and so the fork, is public.</param>
    public sealed record GitHubForkQuestion(string AskedBy, string Repository, string Login, bool IsPublic);

    /// <summary>
    /// Forks a GitHub repository into one of the Owner's saved accounts, after the Owner says yes in an MT
    /// window (task 5268da3a). The account's token is read here, in process, and sent only to api.github.com
    /// (a fixed host, no redirects); it is never returned, logged or put in a message. One request at a time,
    /// and one yes makes one fork.
    /// </summary>
    public sealed class GitHubForkService : IDisposable
    {
        private const string Api = "https://api.github.com";
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _oneAtATime = new SemaphoreSlim(1, 1);
        private volatile CancellationTokenSource _pending;
        private readonly int _pollAttempts;
        private readonly TimeSpan _pollDelay;

        public GitHubForkService()
            : this(null, 15, TimeSpan.FromSeconds(2))
        {
        }

        /// <param name="handler">Null for the real network; tests pass a stub.</param>
        /// <param name="pollAttempts">How often to look for the new fork.</param>
        /// <param name="pollDelay">The wait between looks.</param>
        internal GitHubForkService(HttpMessageHandler handler, int pollAttempts, TimeSpan pollDelay)
        {
            // No redirects: the token goes to api.github.com and nowhere else.
            // CA2000: the HttpClient owns the handler it is given here (disposeHandler: true).
#pragma warning disable CA2000
            _http = handler == null
                ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: true)
                : new HttpClient(handler, disposeHandler: false);
#pragma warning restore CA2000
            _http.Timeout = Timeout.InfiniteTimeSpan; // the per-request token is the one timeout
            _pollAttempts = pollAttempts;
            _pollDelay = pollDelay;
        }

        /// <summary>The saved accounts. MainForm sets it.</summary>
        public Func<IReadOnlyList<SourceControlAccount>> Accounts { get; set; }

        /// <summary>The stored login for an account id, or null. MainForm sets it.</summary>
        public Func<string, string> TokenForAccount { get; set; }

        /// <summary>
        /// Asks the Owner. True only for an explicit yes; a cancelled token closes the question as a no.
        /// Null result: it could not be asked. MainForm sets it.
        /// </summary>
        public Func<GitHubForkQuestion, CancellationToken, Task<bool?>> Confirm { get; set; }

        /// <summary>Asks the Owner, then forks.</summary>
        /// <param name="askedBy">The proven pane's MT name, shown to the Owner.</param>
        /// <param name="login">The GitHub account to fork into; must be a saved one.</param>
        /// <param name="owner">The original's owner.</param>
        /// <param name="name">The original's name.</param>
        /// <param name="callerGone">Cancelled when the caller stops waiting: before the yes, that ends the request.</param>
        public async Task<GitHubForkResult> ForkAsync(string askedBy, string login, string owner, string name, CancellationToken callerGone = default)
        {
            var repo = StrictRef(owner, name);
            if (repo == null || StrictRef(login, "x") == null)
                return new GitHubForkResult(GitHubForkStatus.BadRequest, "That is not a GitHub account and repository name.");
            if (Same(login, repo.Owner))
                return new GitHubForkResult(GitHubForkStatus.BadRequest, "That account already owns the repository, so there is nothing to fork.");

            // Held from the first read to the end, so a second request never opens a second window.
            if (!await _oneAtATime.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
                return new GitHubForkResult(GitHubForkStatus.Busy, "MultiTerminal is already handling a fork. Try again when it is finished.");
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(callerGone);
                _pending = stop;
                try
                {
                    return await ForkOneAsync(askedBy, login, repo, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return new GitHubForkResult(GitHubForkStatus.NotApproved, "The request was cancelled before a yes. Nothing was made.");
                }
                finally
                {
                    _pending = null;
                }
            }
            finally
            {
                _oneAtATime.Release();
            }
        }

        /// <summary>MT is stopping: a question still open becomes a no, and a fork being copied is no longer waited for.</summary>
        public void CancelPending()
        {
            try
            {
                _pending?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It finished in this moment.
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _pending?.Dispose();
            _http.Dispose();
            _oneAtATime.Dispose();
        }

        private async Task<GitHubForkResult> ForkOneAsync(string askedBy, string login, GitHubRepoRef repo, CancellationToken callerGone)
        {
            var account = (Accounts?.Invoke() ?? Array.Empty<SourceControlAccount>())
                .FirstOrDefault(a => a != null && a.HasToken && Same(a.Provider, "github") && Same(a.Username?.Trim(), login));
            string token = account == null ? null : TokenForAccount?.Invoke(account.Id)?.Trim();
            if (string.IsNullOrEmpty(token))
                return new GitHubForkResult(GitHubForkStatus.NoAccount, $"MultiTerminal has no saved GitHub login for {login}.");
            if (token.Any(c => c <= ' ' || c > '~'))
                return new GitHubForkResult(GitHubForkStatus.NoAccount, $"The saved GitHub login for {login} is not usable. Save it again in Source Control Accounts.");

            var me = await SendAsync(HttpMethod.Get, "/user", token, null, callerGone).ConfigureAwait(false);
            string tokenLogin = me.Status == 200 ? Text(me.Body, "login") : null;
            if (tokenLogin == null) return Failed(me.Status == 200 ? 0 : me.Status, login, "check the saved login");

            var original = await SendAsync(HttpMethod.Get, RepoPath(repo), token, null, callerGone).ConfigureAwait(false);
            if (original.Status != 200) return Failed(original.Status, login, "read the repository");
            string fullName = Text(original.Body, "full_name");
            // The window names the repository GitHub answered for, and it must be the one asked for.
            if (!Same(fullName, repo.FullName)) return Failed(301, login, "read the repository");
            bool isPublic = !IsTrue(original.Body, "private");

            bool? yes = Confirm == null
                ? null
                : await Confirm(new GitHubForkQuestion(askedBy, fullName, login, isPublic), callerGone).ConfigureAwait(false);
            if (yes == null)
                return new GitHubForkResult(GitHubForkStatus.Busy, "MultiTerminal could not show its question. Nothing was made.");
            if (yes != true || callerGone.IsCancellationRequested)
                return new GitHubForkResult(GitHubForkStatus.NotApproved, "Not approved. Nothing was made.");

            // Past the yes: the fork is made even if the caller goes away; only the wait for it ends.
            string body = Same(tokenLogin, login) ? "{}" : JsonSerializer.Serialize(new { organization = login });
            var made = await SendAsync(HttpMethod.Post, RepoPath(repo) + "/forks", token, body, CancellationToken.None).ConfigureAwait(false);
            if (made.Status == 0)
                return new GitHubForkResult(GitHubForkStatus.GitHubFailed, "GitHub's answer did not arrive. The fork may or may not have been made: check the account on GitHub before trying again.");
            if (made.Status < 200 || made.Status > 299) return Failed(made.Status, login, "make the fork");

            var fork = ForkRef(made.Body, login);
            if (fork == null)
                return new GitHubForkResult(GitHubForkStatus.GitHubFailed, $"GitHub did not put the fork in {login}. Check on GitHub where it went.");

            for (int i = 0; i < _pollAttempts; i++)
            {
                if (callerGone.IsCancellationRequested) break;
                await Task.Delay(_pollDelay, CancellationToken.None).ConfigureAwait(false);
                var seen = await SendAsync(HttpMethod.Get, RepoPath(fork), token, null, CancellationToken.None).ConfigureAwait(false);
                if (seen.Status != 200) continue;
                var found = ForkRef(seen.Body, login);
                if (found == null || !Same(found.FullName, fork.FullName) || !IsForkOf(seen.Body, fullName))
                    return new GitHubForkResult(GitHubForkStatus.GitHubFailed, $"{fork.FullName} is not a fork of {fullName}. Do not use it.");
                return new GitHubForkResult(GitHubForkStatus.Done, $"{found.FullName} is ready.", found.FullName, found.WebUrl("repo"));
            }

            return new GitHubForkResult(GitHubForkStatus.StillCopying, "GitHub is still copying the fork. Look again in a minute.", fork.FullName, fork.WebUrl("repo"));
        }

        /// <summary>One authorized call to api.github.com. Status 0: no usable answer.</summary>
        private async Task<(int Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string token, string json, CancellationToken cancel)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(method, Api + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.UserAgent.ParseAdd("MultiTerminal");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status < 200 || status > 299) return (status, default);

                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int n;
                while ((n = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + n > MaxResponseBytes) return (0, default);
                    buffer.Write(chunk, 0, n);
                }

                using var doc = JsonDocument.Parse(buffer.ToArray());
                return (status, doc.RootElement.Clone());
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return (0, default);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is JsonException)
            {
                return (0, default);
            }
        }

        private static GitHubForkResult Failed(int status, string login, string what)
        {
            string why = status switch
            {
                301 or 302 or 307 or 308 => "the repository was renamed or moved. Use its new address",
                401 => $"GitHub does not accept the saved login for {login}. Save a new one in Source Control Accounts",
                403 or 429 => $"GitHub refused. The saved login for {login} may not be allowed to make forks, or GitHub wants a pause",
                404 => $"it was not found, or the saved login for {login} may not do this",
                422 => $"GitHub refused. {login} may not be an account this login can fork into, or forking may be turned off",
                0 => "GitHub could not be reached, or its answer made no sense",
                _ => $"GitHub answered {status}",
            };
            return new GitHubForkResult(GitHubForkStatus.GitHubFailed, $"Could not {what}: {why}.");
        }

        // The pieces themselves are checked (no URL forms, no trimming, no ".git"): they go into an API path.
        private static GitHubRepoRef StrictRef(string owner, string name)
        {
            if (owner == null || name == null) return null;
            var r = GitHubRepoRef.TryParse(owner + "/" + name);
            return r != null && r.Owner == owner && r.Name == name ? r : null;
        }

        private static GitHubRepoRef ForkRef(JsonElement repo, string login)
        {
            var parts = Text(repo, "full_name")?.Split('/');
            var r = parts?.Length == 2 ? StrictRef(parts[0], parts[1]) : null;
            return r != null && Same(r.Owner, login) ? r : null;
        }

        private static bool IsForkOf(JsonElement repo, string original) =>
            IsTrue(repo, "fork")
            && (Same(NestedName(repo, "parent"), original) || Same(NestedName(repo, "source"), original));

        private static string NestedName(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) ? Text(v, "full_name") : null;

        private static string Text(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool IsTrue(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.True;

        private static string RepoPath(GitHubRepoRef repo) => "/repos/" + Uri.EscapeDataString(repo.Owner) + "/" + Uri.EscapeDataString(repo.Name);

        private static bool Same(string a, string b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
