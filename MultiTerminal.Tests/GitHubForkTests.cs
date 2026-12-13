#pragma warning disable CA2000 // The stub GitHub holds nothing to release.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.API.Gateway;
using MultiTerminal.Dialogs;
using MultiTerminal.Models;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// MT forking a repository with a saved account (task 5268da3a), against a stub GitHub. Not covered:
    /// MainForm showing the window, and GitHub itself (live test).
    /// </summary>
    public class GitHubForkTests
    {
        private const string Token = "ghp_SECRETSECRET";
        private const string Original = "{\"full_name\":\"octocat/Spoon-Knife\",\"private\":false}";
        private const string MadeFork = "{\"full_name\":\"me/Spoon-Knife\",\"fork\":true,\"parent\":{\"full_name\":\"octocat/Spoon-Knife\"}}";

        [Fact]
        public async Task A_yes_makes_one_fork_and_reports_it()
        {
            var gh = new Stub();
            var asked = new List<GitHubForkQuestion>();
            using var service = Service(gh, q =>
            {
                asked.Add(q);
                Assert.DoesNotContain(gh.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
                return true;
            });
            var r = await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            Assert.Equal(GitHubForkStatus.Done, r.Status);
            Assert.Equal("me/Spoon-Knife", r.FullName);
            Assert.Equal("https://github.com/me/Spoon-Knife", r.Url);
            Assert.Equal(new GitHubForkQuestion("Alice", "octocat/Spoon-Knife", "me", true), Assert.Single(asked));
            Assert.Equal("POST https://api.github.com/repos/octocat/Spoon-Knife/forks {}", Assert.Single(gh.Calls, c => c.StartsWith("POST", StringComparison.Ordinal)));
            Assert.All(gh.Calls, c => Assert.Contains("https://api.github.com/", c, StringComparison.Ordinal));
            Assert.All(gh.Tokens, t => Assert.Equal(Token, t));
            Assert.DoesNotContain(Token, r.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false, GitHubForkStatus.NotApproved)]
        [InlineData(null, GitHubForkStatus.Busy)]
        public async Task Without_a_yes_nothing_is_made(bool? answer, GitHubForkStatus expected)
        {
            var gh = new Stub();
            using var service = Service(gh, _ => answer);
            Assert.Equal(expected, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
            Assert.DoesNotContain(gh.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));

            service.Confirm = null;
            Assert.Equal(GitHubForkStatus.Busy, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
            Assert.DoesNotContain(gh.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_yes_after_the_caller_has_gone_makes_nothing()
        {
            var gh = new Stub();
            using var gone = new CancellationTokenSource();
            using var service = Service(gh, _ =>
            {
                gone.Cancel();
                return true;
            });
            Assert.Equal(GitHubForkStatus.NotApproved, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife", gone.Token)).Status);
            Assert.DoesNotContain(gh.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_login_the_token_does_not_belong_to_is_asked_for_as_an_organization()
        {
            var gh = new Stub { User = "{\"login\":\"someone-else\"}" };
            using var service = Service(gh, _ => true);
            Assert.Equal(GitHubForkStatus.Done, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
            Assert.Contains("POST https://api.github.com/repos/octocat/Spoon-Knife/forks {\"organization\":\"me\"}", gh.Calls);
        }

        [Theory]
        [InlineData("me", "octocat", "..")]
        [InlineData("me", "octocat", "a/b")]
        [InlineData("me", "octocat", "a?x=1")]
        [InlineData("me", "octocat", "a.git")]
        [InlineData("me", "octocat", "a\n")]
        [InlineData("me", "https://github.com/octocat", "a")]
        [InlineData("me/..", "octocat", "a")]
        [InlineData("mе", "octocat", "a")]
        [InlineData("", "octocat", "a")]
        [InlineData(null, "octocat", "a")]
        [InlineData("me", null, "a")]
        [InlineData("me", "octocat", null)]
        [InlineData("ME", "me", "a")]
        public async Task Bad_names_never_reach_GitHub_or_the_owner(string login, string owner, string repo)
        {
            var gh = new Stub();
            using var service = Service(gh, _ => throw new InvalidOperationException("asked"));
            Assert.Equal(GitHubForkStatus.BadRequest, (await service.ForkAsync("Alice", login, owner, repo)).Status);
            Assert.Empty(gh.Calls);
        }

        [Fact]
        public async Task Only_a_saved_github_account_with_a_login_is_used()
        {
            var gh = new Stub();
            using var service = Service(gh, _ => true);
            service.Accounts = () => new[]
            {
                new SourceControlAccount { Id = "1", Provider = "bitbucket", Username = "me", HasToken = true },
                new SourceControlAccount { Id = "2", Provider = "github", Username = "me", HasToken = false },
                new SourceControlAccount { Id = "3", Provider = "github", Username = "other", HasToken = true },
                new SourceControlAccount { Id = "4", Provider = "github", HasToken = true },
            };
            service.TokenForAccount = _ => Token; // every account has a login, so only the account rules can refuse
            Assert.Equal(GitHubForkStatus.NoAccount, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
            service.Accounts = () => new[] { new SourceControlAccount { Id = "5", Provider = "github", Username = "me", HasToken = true } };
            service.TokenForAccount = _ => "bad\r\ntoken";
            Assert.Equal(GitHubForkStatus.NoAccount, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
            Assert.Empty(gh.Calls);
        }

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        [InlineData(404)]
        [InlineData(422)]
        [InlineData(301)]
        [InlineData(500)]
        public async Task A_refused_fork_says_why_in_MTs_own_words(int status)
        {
            var gh = new Stub { PostStatus = status };
            using var service = Service(gh, _ => true);
            var r = await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            Assert.Equal(GitHubForkStatus.GitHubFailed, r.Status);
            Assert.DoesNotContain("GITHUB TEXT", r.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, r.Message, StringComparison.Ordinal);
            Assert.Null(r.FullName);
        }

        [Fact]
        public async Task A_renamed_original_is_not_asked_about()
        {
            var gh = new Stub { OriginalBody = "{\"full_name\":\"evil/Spoon-Knife\"}" };
            using var service = Service(gh, _ => throw new InvalidOperationException("asked"));
            Assert.Equal(GitHubForkStatus.GitHubFailed, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
        }

        [Theory]
        [InlineData("{\"full_name\":\"else/Spoon-Knife\",\"fork\":true,\"parent\":{\"full_name\":\"octocat/Spoon-Knife\"}}")]
        [InlineData("{\"full_name\":\"me/Spoon-Knife\",\"fork\":false,\"parent\":{\"full_name\":\"octocat/Spoon-Knife\"}}")]
        [InlineData("{\"full_name\":\"me/Spoon-Knife\",\"fork\":true,\"parent\":{\"full_name\":\"evil/Spoon-Knife\"}}")]
        [InlineData("{\"full_name\":\"me/Spoon-Knife\",\"fork\":true}")]
        [InlineData("[]")]
        public async Task A_repository_that_is_not_the_fork_is_not_reported_as_done(string body)
        {
            using var service = Service(new Stub { ForkBody = body }, _ => true);
            var r = await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            Assert.Equal(GitHubForkStatus.GitHubFailed, r.Status);
            Assert.Null(r.Url);
        }

        [Fact]
        public async Task A_fork_GitHub_put_in_another_account_is_not_followed()
        {
            var gh = new Stub { PostBody = "{\"full_name\":\"else/Spoon-Knife\"}", ForkBody = "{\"full_name\":\"else/Spoon-Knife\",\"fork\":true,\"parent\":{\"full_name\":\"octocat/Spoon-Knife\"}}" };
            using var service = Service(gh, _ => true);
            var r = await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            Assert.Equal(GitHubForkStatus.GitHubFailed, r.Status);
            Assert.Null(r.FullName);
            Assert.DoesNotContain(gh.Calls, c => c.Contains("/repos/else/", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_fork_that_is_slow_to_appear_is_waited_for_and_then_reported_as_copying()
        {
            using (var service = Service(new Stub { ForkMissingFor = 2 }, _ => true))
                Assert.Equal(GitHubForkStatus.Done, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);

            using (var service = Service(new Stub { ForkMissingFor = 99 }, _ => true))
            {
                var r = await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
                Assert.Equal(GitHubForkStatus.StillCopying, r.Status);
                Assert.Equal("me/Spoon-Knife", r.FullName);
            }
        }

        [Fact]
        public async Task A_second_request_does_not_open_a_second_question()
        {
            var answer = new TaskCompletionSource<bool?>();
            int asked = 0;
            using var service = Service(new Stub(), null);
            service.Confirm = (_, _) =>
            {
                asked++;
                return answer.Task;
            };
            var first = service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            // Bounded: with the one-at-a-time guard gone, the second request would wait on the same
            // unanswered question forever, and an awaited hang gives no verdict at all.
            var second = service.ForkAsync("Bob", "me", "octocat", "Spoon-Knife");
            Assert.Same(second, await Task.WhenAny(second, Task.Delay(5000)));
            Assert.Equal(GitHubForkStatus.Busy, (await second).Status);
            Assert.Equal(1, asked);
            answer.SetResult(false);
            Assert.Equal(GitHubForkStatus.NotApproved, (await first).Status);
            Assert.Equal(GitHubForkStatus.NotApproved, (await service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife")).Status);
        }

        [Fact]
        public async Task Stopping_MT_turns_an_open_question_into_a_no()
        {
            var gh = new Stub();
            using var service = Service(gh, null);
            service.Confirm = (_, cancel) =>
            {
                var answer = new TaskCompletionSource<bool?>();
                cancel.Register(() => answer.TrySetResult(false));
                return answer.Task;
            };
            var waiting = service.ForkAsync("Alice", "me", "octocat", "Spoon-Knife");
            Assert.False(waiting.IsCompleted);
            service.CancelPending();
            Assert.Same(waiting, await Task.WhenAny(waiting, Task.Delay(5000)));
            Assert.Equal(GitHubForkStatus.NotApproved, (await waiting).Status);
            service.CancelPending();
        }

        [Fact]
        public void The_phone_gateway_does_not_mount_the_fork_controller() =>
            Assert.DoesNotContain(typeof(GitHubForkController), MultiRemoteGatewayHost.MountedControllers);

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("wrong")]
        public async Task Without_a_panes_nonce_nothing_is_asked(string nonce)
        {
            var gh = new Stub();
            using var service = Service(gh, _ => throw new InvalidOperationException("asked"));
            var controller = new GitHubForkController(service, null);
            var result = await controller.Fork(new GitHubForkRequest { Login = "me", Owner = "octocat", Repo = "Spoon-Knife" }, nonce);
            Assert.Equal(401, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Empty(gh.Calls);
        }

        [Fact]
        public void The_window_says_no_unless_the_button_is_pressed()
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var window = new ForkConfirmDialog(new GitHubForkQuestion("Alice", "octocat/Spoon-Knife", "me", true));
                    Assert.False(window.Approved);
                    var dont = Assert.IsType<System.Windows.Forms.Button>(window.AcceptButton);
                    Assert.Equal("Don't", dont.Text);
                    Assert.Same(dont, window.CancelButton);
                    Assert.Same(dont, window.ActiveControl);
                    var make = All(window).OfType<System.Windows.Forms.Button>().Single(b => b.Text == "Make the fork");
                    Assert.False(make.Enabled);
                    string text = string.Join("|", All(window).OfType<System.Windows.Forms.Label>().Select(l => l.Text));
                    Assert.Contains("Fork octocat/Spoon-Knife into me?", text, StringComparison.Ordinal);
                    Assert.Contains("public", text, StringComparison.Ordinal);
                    Assert.Contains("Alice", text, StringComparison.Ordinal);
                }
#pragma warning disable CA1031 // Rethrown on the test thread.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
        }

        private static IEnumerable<System.Windows.Forms.Control> All(System.Windows.Forms.Control c) =>
            c.Controls.Cast<System.Windows.Forms.Control>().SelectMany(x => new[] { x }.Concat(All(x)));

        private static GitHubForkService Service(Stub gh, Func<GitHubForkQuestion, bool?> answer) =>
            new GitHubForkService(gh, 4, TimeSpan.FromMilliseconds(1))
            {
                Accounts = () => new[] { new SourceControlAccount { Id = "a1", Provider = "github", Username = "me", HasToken = true } },
                TokenForAccount = id => id == "a1" ? Token : null,
                Confirm = (q, _) => Task.FromResult(answer(q)),
            };

        private sealed class Stub : HttpMessageHandler
        {
            public List<string> Calls { get; } = new List<string>();

            public List<string> Tokens { get; } = new List<string>();

            public string User { get; set; } = "{\"login\":\"me\"}";

            public string OriginalBody { get; set; } = Original;

            public string ForkBody { get; set; } = MadeFork;

            public int PostStatus { get; set; } = 202;

            public string PostBody { get; set; } = MadeFork;

            public int ForkMissingFor { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content == null ? "" : " " + await request.Content.ReadAsStringAsync(cancellationToken);
                string path = request.RequestUri.AbsolutePath;
                Calls.Add(request.Method + " " + request.RequestUri + body);
                Tokens.Add(request.Headers.Authorization?.Parameter);
                if (request.Method == HttpMethod.Post) return Answer(PostStatus, PostStatus == 202 ? PostBody : "GITHUB TEXT");
                if (path == "/user") return Answer(200, User);
                if (path == "/repos/octocat/Spoon-Knife") return Answer(200, OriginalBody);
                return ForkMissingFor-- > 0 ? Answer(404, "") : Answer(200, ForkBody);
            }

            private static HttpResponseMessage Answer(int status, string body) =>
                new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        }
    }
}
