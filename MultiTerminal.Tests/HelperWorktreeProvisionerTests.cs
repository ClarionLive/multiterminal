using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// <see cref="HelperWorktreeProvisioner"/> (task dbb3165a) against real throwaway git repos. Every
    /// fixture gives master a SECOND commit after the one used as baseRef, so "started at baseRef" and
    /// "started at trunk" produce different HEADs and a provisioner that ignored baseRef would be caught.
    /// </summary>
    public sealed class HelperWorktreeProvisionerTests : IDisposable
    {
        private readonly string _repo;
        private readonly string _firstCommit;
        private readonly string _masterTip;

        public HelperWorktreeProvisionerTests()
        {
            _repo = Path.Combine(Path.GetTempPath(), $"mt_hwp_repo_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_repo);
            Git(_repo, "init", "-b", "master");
            Git(_repo, "config", "user.email", "test@mt.local");
            Git(_repo, "config", "user.name", "MT Test");
            Git(_repo, "config", "commit.gpgsign", "false");
            Commit("one");
            _firstCommit = Git(_repo, "rev-parse", "HEAD").Trim();
            Commit("two");
            _masterTip = Git(_repo, "rev-parse", "HEAD").Trim();
            Assert.NotEqual(_firstCommit, _masterTip);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_repo))
                {
                    foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(_repo, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private string WorktreeDir(string name) => Path.Combine(_repo, ".claude", "worktrees", name);

        [Fact]
        public async Task Creates_branch_at_baseRef_and_worktree_under_claude_worktrees()
        {
            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/w5-s", null, _firstCommit);

            Assert.True(r.Success, r.Error);
            Assert.Equal(Norm(WorktreeDir("w5-s")), Norm(r.WorktreePath));
            Assert.True(r.CreatedWorktree);
            Assert.True(r.CreatedBranch);
            Assert.Equal(_firstCommit, r.HeadCommit);
            Assert.Equal(_firstCommit, Git(r.WorktreePath, "rev-parse", "HEAD").Trim());
            Assert.Equal("task/w5-s", Git(r.WorktreePath, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        }

        [Fact]
        public async Task Without_baseRef_a_new_branch_starts_at_the_main_checkouts_branch()
        {
            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/nobase", "nobase", null);

            Assert.True(r.Success, r.Error);
            Assert.Equal(_masterTip, r.HeadCommit);
        }

        [Fact]
        public async Task An_existing_worktree_on_the_requested_branch_is_reused()
        {
            var first = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/again", null, _firstCommit);
            Assert.True(first.Success, first.Error);

            var second = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/again", null, _firstCommit);

            Assert.True(second.Success, second.Error);
            Assert.False(second.CreatedWorktree);
            Assert.False(second.CreatedBranch);
            Assert.Equal(Norm(first.WorktreePath), Norm(second.WorktreePath));
        }

        [Fact]
        public async Task Reusing_a_worktree_whose_branch_lacks_baseRef_is_refused()
        {
            var first = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/stale", null, _firstCommit);
            Assert.True(first.Success, first.Error);

            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/stale", null, _masterTip);

            Assert.False(r.Success);
            Assert.Contains("does not contain baseRef", r.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_existing_worktree_on_a_different_branch_is_refused_and_left_alone()
        {
            Git(_repo, "worktree", "add", "-b", "other", WorktreeDir("w5-s"), _firstCommit);

            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/w5-s", "w5-s", null);

            Assert.False(r.Success);
            Assert.Contains("other", r.Error, StringComparison.Ordinal);
            Assert.Equal("other", Git(WorktreeDir("w5-s"), "rev-parse", "--abbrev-ref", "HEAD").Trim());
            Assert.NotEqual(0, GitExit(_repo, "show-ref", "--verify", "--quiet", "refs/heads/task/w5-s"));
        }

        [Fact]
        public async Task An_existing_branch_from_a_different_base_is_refused_and_nothing_is_created()
        {
            // Branch "task/old" sits on the FIRST commit; baseRef is master's tip, which it does not contain.
            Git(_repo, "branch", "task/old", _firstCommit);

            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/old", null, _masterTip);

            Assert.False(r.Success);
            Assert.Contains("different base", r.Error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(WorktreeDir("old")));
        }

        [Fact]
        public async Task An_existing_branch_that_contains_baseRef_is_checked_out_not_recreated()
        {
            Git(_repo, "branch", "task/have", _masterTip);

            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/have", null, _firstCommit);

            Assert.True(r.Success, r.Error);
            Assert.True(r.CreatedWorktree);
            Assert.False(r.CreatedBranch);
            Assert.Equal(_masterTip, r.HeadCommit);
        }

        [Theory]
        [InlineData("task/x", "../escape", null)]
        [InlineData("task/x", "a/b", null)]
        [InlineData("task/x", "..", null)]
        [InlineData("-x", null, null)]
        [InlineData("task/x", null, "--output=pwned")]
        [InlineData("bad..name", null, null)]
        public async Task Bad_names_are_refused_before_anything_is_created(string branch, string worktree, string baseRef)
        {
            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, branch, worktree, baseRef);

            Assert.False(r.Success);
            Assert.False(Directory.Exists(Path.Combine(_repo, ".claude")), "nothing may be created for a refused request");
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(_repo), "escape")));
        }

        [Fact]
        public async Task A_baseRef_that_names_no_commit_is_refused()
        {
            var r = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/x", null, "no-such-ref");

            Assert.False(r.Success);
            Assert.Contains("no-such-ref", r.Error, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Spawning_from_inside_a_linked_worktree_does_not_nest()
        {
            var pm = await HelperWorktreeProvisioner.ProvisionAsync(_repo, "task/pm", null, null);
            Assert.True(pm.Success, pm.Error);

            var r = await HelperWorktreeProvisioner.ProvisionAsync(pm.WorktreePath, "task/helper", null, _firstCommit);

            Assert.True(r.Success, r.Error);
            Assert.Equal(Norm(WorktreeDir("helper")), Norm(r.WorktreePath));
        }

        private void Commit(string content)
        {
            File.WriteAllText(Path.Combine(_repo, "file.txt"), content);
            Git(_repo, "add", "file.txt");
            Git(_repo, "commit", "-m", content);
        }

        private static string Norm(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);

        private static string Git(string dir, params string[] args)
        {
            int exit = RunGit(dir, out string stdout, args);
            Assert.True(exit == 0, $"git {string.Join(' ', args)} failed (exit {exit}) in {dir}");
            return stdout;
        }

        private static int GitExit(string dir, params string[] args) => RunGit(dir, out _, args);

        private static int RunGit(string dir, out string stdout, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = dir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            stdout = proc.StandardOutput.ReadToEnd();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            return proc.ExitCode;
        }
    }
}
