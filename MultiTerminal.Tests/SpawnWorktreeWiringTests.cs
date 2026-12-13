using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// SpawnController's worktree step (task dbb3165a), against a real throwaway repo: the worktree is made
    /// before the pane, a refusal spawns nothing, and the path the pane is launched into is the one the
    /// response reports. What MainForm does with the path (shell cd + MULTITERMINAL_TASK_WORKTREE) needs a
    /// live pane and is not covered here.
    /// </summary>
    public sealed class SpawnWorktreeWiringTests : IDisposable
    {
        private readonly string _repo;
        private readonly string _firstCommit;

        public SpawnWorktreeWiringTests()
        {
            _repo = Path.Combine(Path.GetTempPath(), $"mt_spawnwt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_repo);
            Git("init", "-b", "master");
            Git("config", "user.email", "test@mt.local");
            Git("config", "user.name", "MT Test");
            Git("config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(_repo, "a.txt"), "one");
            Git("add", "a.txt");
            Git("commit", "-m", "one");
            _firstCommit = Git("rev-parse", "HEAD").Trim();
            File.WriteAllText(Path.Combine(_repo, "a.txt"), "two");
            Git("commit", "-am", "two");
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_repo, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [Fact]
        public async Task The_pane_is_launched_into_the_worktree_the_response_reports()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Branch = "task/w5-s",
                BaseRef = _firstCommit,
            });

            var ok = Assert.IsType<OkObjectResult>(result);
            object wt = ok.Value.GetType().GetProperty("worktree").GetValue(ok.Value);
            string reportedPath = (string)Read(wt, "path");
            string expected = Path.Combine(_repo, ".claude", "worktrees", "w5-s");

            Assert.Equal(Path.GetFullPath(expected), Path.GetFullPath(reportedPath));
            Assert.Equal(reportedPath, seen.WorktreePath);
            Assert.Equal(_repo, seen.WorkingDir);
            Assert.Equal("task/w5-s", Read(wt, "branch"));
            Assert.Equal(_firstCommit, Read(wt, "headCommit"));
            Assert.Equal(true, Read(wt, "createdWorktree"));

            // Recorded for get_active_worktree, under the pane the callback created.
            Assert.Equal(reportedPath, seen.Service.HelperWorktrees.Get("doc-1")?.WorktreePath);
        }

        [Fact]
        public async Task A_worktreePath_outside_claude_worktrees_is_refused_not_moved()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Branch = "task/w5-s",
                WorktreePath = Path.Combine(Path.GetTempPath(), "elsewhere", "w5-s"),
            });

            var problem = Assert.IsType<ObjectResult>(result);
            Assert.Equal(400, problem.StatusCode);
            Assert.Contains("is not allowed", ((ProblemDetails)problem.Value).Detail, StringComparison.Ordinal);
            Assert.False(seen.Reached);
            Assert.False(Directory.Exists(Path.Combine(_repo, ".claude")));
        }

        [Fact]
        public async Task A_worktreePath_exactly_under_claude_worktrees_is_accepted()
        {
            var (controller, seen) = Harness();
            string exact = Path.Combine(_repo, ".claude", "worktrees", "named-by-path");

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Branch = "task/w5-s",
                WorktreePath = exact,
            });

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal(Path.GetFullPath(exact), Path.GetFullPath(seen.WorktreePath));
        }

        [Fact]
        public async Task A_refused_worktree_spawns_nothing()
        {
            Git("worktree", "add", "-b", "other", Path.Combine(_repo, ".claude", "worktrees", "w5-s"));
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Branch = "task/w5-s",
            });

            var problem = Assert.IsType<ObjectResult>(result);
            Assert.Equal(400, problem.StatusCode);
            Assert.Contains("already exists on branch 'other'", ((ProblemDetails)problem.Value).Detail, StringComparison.Ordinal);
            Assert.False(seen.Reached, "a worktree refusal must be answered before any pane is created");
        }

        [Fact]
        public async Task A_reserved_helper_name_is_refused_before_a_worktree_is_made()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Unassigned",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Branch = "task/w5-s",
            });

            var problem = Assert.IsType<ObjectResult>(result);
            Assert.Equal(400, problem.StatusCode);
            Assert.False(seen.Reached);
            Assert.False(Directory.Exists(Path.Combine(_repo, ".claude")), "a spawn that cannot succeed must not create a worktree");
        }

        [Fact]
        public async Task A_worktree_or_baseRef_without_a_branch_is_refused()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest
            {
                AgentName = "Helper",
                SpawnerName = "Alice",
                WorkingDir = _repo,
                Worktree = "w5-s",
            });

            var problem = Assert.IsType<ObjectResult>(result);
            Assert.Equal(400, problem.StatusCode);
            Assert.False(seen.Reached);
            Assert.False(Directory.Exists(Path.Combine(_repo, ".claude")));
        }

        [Fact]
        public async Task A_spawn_without_worktree_fields_passes_no_worktree()
        {
            var (controller, seen) = Harness();

            var result = await controller.SpawnTerminal(new SpawnTerminalRequest { AgentName = "Helper", SpawnerName = "Alice", WorkingDir = _repo });

            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.True(seen.Reached);
            Assert.Null(seen.WorktreePath);
            Assert.Null(ok.Value.GetType().GetProperty("worktree").GetValue(ok.Value));
        }

        private static object Read(object anonymous, string name) => anonymous.GetType().GetProperty(name)?.GetValue(anonymous);

        private sealed class Seen
        {
            public bool Reached { get; set; }

            public string WorkingDir { get; set; }

            public string WorktreePath { get; set; }

            public SpawnService Service { get; set; }
        }

        private static (SpawnController Controller, Seen Seen) Harness()
        {
            var seen = new Seen();
            var service = new SpawnService
            {
                OnSpawnRequested = (agentName, _, workingDir, _, _, _, _, helperWorktreePath) =>
                {
                    seen.Reached = true;
                    seen.WorkingDir = workingDir;
                    seen.WorktreePath = helperWorktreePath;
                    return Task.FromResult((true, "doc-1", (string)null, agentName));
                },
            };
            seen.Service = service;
            return (new SpawnController(service, projectDatabase: null, broker: null), seen);
        }

        private string Git(params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = _repo,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            string stdout = proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed");
            return stdout;
        }
    }
}
