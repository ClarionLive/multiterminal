#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MultiTerminal.Services
{
    /// <summary>What <see cref="HelperWorktreeProvisioner.ProvisionAsync"/> did, or why it refused.</summary>
    public sealed record HelperWorktreeResult(
        bool Success,
        string? Error,
        string? WorktreePath,
        string? Branch,
        string? HeadCommit,
        bool CreatedWorktree,
        bool CreatedBranch,
        string? Warning = null)
    {
        internal static HelperWorktreeResult Refused(string error) => new(false, error, null, null, null, false, false);
    }

    /// <summary>
    /// Makes the git worktree a spawned helper starts in (task dbb3165a), so a PM no longer runs
    /// <c>git worktree add -b task/&lt;x&gt; .claude/worktrees/&lt;x&gt; &lt;sha&gt;</c> by hand and pastes the
    /// path into the brief, where one typo sends a helper to the wrong tree.
    ///
    /// <para><b>Reuse is exact.</b> An existing worktree is reused ONLY when it is on the requested branch,
    /// and, when a baseRef is given, that branch contains it. Anything else is refused and nothing is
    /// changed: reusing a tree on a different branch would put the helper to work on commits the PM did
    /// not choose, and the helper would have no way to notice.</para>
    ///
    /// <para><b>Never removes anything.</b> The PM merges the branch after the helper closes, so removal
    /// stays with the PM.</para>
    ///
    /// <para>Worktrees go under <c>&lt;main checkout&gt;/.claude/worktrees/&lt;name&gt;</c>, the only place
    /// Claude Code's EnterWorktree accepts, and the main checkout is resolved from the spawn's working
    /// directory the way <see cref="WorktreeManager"/> resolves it, so a PM spawning from inside its own
    /// worktree does not nest a new one inside it.</para>
    /// </summary>
    // CA3003: the request's values reach the file system only as (a) workingDir, which is checked to exist
    // and then handed to git as a cwd, never written to, and (b) the worktree NAME, which WorktreeNamePattern
    // limits to one segment with no separators before it is combined with the main root git resolved. Same
    // trust model as WorktreeManager, which suppresses this rule for the same reason.
#pragma warning disable CA3003
    public static class HelperWorktreeProvisioner
    {
        /// <summary>
        /// One path segment: letters, digits, dot, underscore, dash; at most 64 characters, and it neither
        /// starts nor ends with a dot. No separators, so the name cannot leave <c>.claude/worktrees</c>. The
        /// dot rule is for Windows, which drops trailing dots from a path segment: "a." would be checked as
        /// "a" but handed to git as "a.", and "..." would resolve to the worktrees folder itself.
        /// </summary>
        private static readonly Regex WorktreeNamePattern = new(@"^[A-Za-z0-9_-](?:[A-Za-z0-9._-]{0,62}[A-Za-z0-9_-])?$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Windows device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9), alone or with an extension, in any case.
        /// Windows rewrites a path segment with one of these names to the device, the same class of silent
        /// path change as a trailing dot (pipeline Run 2, debugger).
        /// </summary>
        private static readonly Regex ReservedDeviceName = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Creates or reuses the helper's worktree. <paramref name="branch"/> is required;
        /// <paramref name="worktreeName"/> defaults to the branch's last path segment; <paramref name="baseRef"/>
        /// defaults to the main checkout's current branch, and is only used as a start point when the
        /// branch does not exist yet (otherwise it is a check: the branch must contain it).
        /// </summary>
        /// <param name="expectedPath">
        /// Optional full path the caller expects the worktree at. When given, the request is refused unless it
        /// is exactly where <paramref name="worktreeName"/> goes, so a path outside <c>.claude/worktrees</c> is
        /// refused rather than quietly replaced with one inside it.
        /// </param>
        public static async Task<HelperWorktreeResult> ProvisionAsync(string? workingDir, string? branch, string? worktreeName, string? baseRef, string? expectedPath = null)
        {
            branch = branch?.Trim();
            worktreeName = worktreeName?.Trim();
            baseRef = baseRef?.Trim();

            if (string.IsNullOrEmpty(branch))
                return HelperWorktreeResult.Refused("branch is required when worktree or baseRef is given.");

            // A leading dash would be read by git as an option in every command below. git's own checks refuse
            // these too; this guard does not depend on every later command getting that right.
            if (branch.StartsWith('-'))
                return HelperWorktreeResult.Refused($"branch '{branch}' must not start with '-'.");
            if (!string.IsNullOrEmpty(baseRef) && baseRef.StartsWith('-'))
                return HelperWorktreeResult.Refused($"baseRef '{baseRef}' must not start with '-'.");

            if (string.IsNullOrEmpty(worktreeName))
                worktreeName = branch.Substring(branch.LastIndexOf('/') + 1);
            if (!WorktreeNamePattern.IsMatch(worktreeName) || ReservedDeviceName.IsMatch(worktreeName))
            {
                return HelperWorktreeResult.Refused(
                    $"worktree '{worktreeName}' must be a single name (letters, digits, '.', '_', '-'; at most 64; not starting or ending with '.'), not a path. It is created under .claude/worktrees/.");
            }

            // The rule LaunchCommandBuilder.IsUsableProjectPath applies to the spawn's cwd, applied BEFORE git
            // runs: a relative path would otherwise resolve against MultiTerminal's own directory, and a UNC
            // path would reach a share. Stated here rather than called, so the CA3003 reasoning above covers it.
            if (string.IsNullOrWhiteSpace(workingDir)
                || !Path.IsPathFullyQualified(workingDir)
                || workingDir.StartsWith(@"\\", StringComparison.Ordinal)
                || workingDir.StartsWith("//", StringComparison.Ordinal)
                || !Directory.Exists(workingDir))
                return HelperWorktreeResult.Refused($"workingDir must be an absolute, local (non-UNC), existing directory: '{workingDir}'");

            var (formatExit, _, _) = await GitExec.RunAsync(workingDir, "check-ref-format", "--branch", branch).ConfigureAwait(false);
            if (formatExit != 0)
                return HelperWorktreeResult.Refused($"'{branch}' is not a valid branch name.");

            string mainRoot;
            try
            {
                mainRoot = await WorktreeManager.ResolveMainCheckoutRootAsync(workingDir).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return HelperWorktreeResult.Refused($"workingDir '{workingDir}' is not inside a git repository: {ex.Message}");
            }

            string worktreePath = Path.Combine(mainRoot, ".claude", "worktrees", worktreeName);
            if (!string.IsNullOrWhiteSpace(expectedPath)
                && (!Path.IsPathFullyQualified(expectedPath.Trim()) || !SamePath(expectedPath.Trim(), worktreePath)))
            {
                return HelperWorktreeResult.Refused($"worktreePath '{expectedPath}' is not allowed: a helper's worktree is always {worktreePath}. Pass that path, or just the name '{worktreeName}'.");
            }

            string? baseCommit = null;
            if (!string.IsNullOrEmpty(baseRef))
            {
                baseCommit = await ResolveCommitAsync(mainRoot, baseRef).ConfigureAwait(false);
                if (baseCommit == null)
                    return HelperWorktreeResult.Refused($"baseRef '{baseRef}' does not name a commit in this repository.");
            }

            var registered = await ListWorktreesAsync(mainRoot).ConfigureAwait(false);
            if (registered == null)
                return HelperWorktreeResult.Refused("git worktree list failed, so MultiTerminal could not check whether the worktree already exists. Nothing was created.");

            string? registeredBranch = null;
            bool isRegistered = false;
            foreach (var (path, branchRef) in registered)
            {
                if (SamePath(path, worktreePath))
                {
                    isRegistered = true;
                    registeredBranch = branchRef;
                    break;
                }
            }

            // If .claude or .claude/worktrees is itself a junction or symlink, the worktree lands (or already
            // sits) wherever it points while every path check here still reads "inside" (pipeline Run 2,
            // debugger). The path text is compared, not where links lead, so refuse links. Checked BEFORE the
            // reuse branch too, so an existing worktree under a linked parent is not reused (Run 3, Codex).
            foreach (string parent in new[] { Path.Combine(mainRoot, ".claude"), Path.Combine(mainRoot, ".claude", "worktrees") })
            {
                if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    return HelperWorktreeResult.Refused($"{parent} is a junction or symbolic link, so a worktree under it could lie outside the repository. Nothing was created or reused.");
            }

            if (isRegistered)
                return await ReuseAsync(mainRoot, worktreePath, branch, registeredBranch, baseRef, baseCommit).ConfigureAwait(false);

            // Anything already at the path is refused, even an empty folder: an empty junction or symlink there
            // would have git populate a directory outside .claude/worktrees while the path still looks inside.
            if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
                return HelperWorktreeResult.Refused($"{worktreePath} already exists and is not a git worktree. Nothing was created.");

            bool branchExists = await ResolveCommitAsync(mainRoot, $"refs/heads/{branch}").ConfigureAwait(false) != null;
            if (branchExists)
            {
                if (baseCommit != null && !await IsAncestorAsync(mainRoot, baseCommit, $"refs/heads/{branch}").ConfigureAwait(false))
                {
                    return HelperWorktreeResult.Refused(
                        $"Branch '{branch}' already exists and does not contain baseRef '{baseRef}', so it was made from a different base. Nothing was created. Pick another branch name, or omit baseRef to use the branch as it is.");
                }

                var add = await GitExec.RunAsync(mainRoot, GitExec.SlowOpTimeoutMs, "worktree", "add", worktreePath, branch).ConfigureAwait(false);
                if (add.ExitCode != 0)
                    return HelperWorktreeResult.Refused($"git worktree add failed: {OneLine(add.Stderr)}");
            }
            else
            {
                string startPoint = baseCommit ?? string.Empty;
                if (string.IsNullOrEmpty(startPoint))
                {
                    try
                    {
                        startPoint = await WorktreeManager.ResolveTrunkAsync(mainRoot).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return HelperWorktreeResult.Refused($"No baseRef was given and the main checkout is not on a usable trunk: {ex.Message} Pass baseRef.");
                    }
                }

                var add = await GitExec.RunAsync(mainRoot, GitExec.SlowOpTimeoutMs, "worktree", "add", "-b", branch, worktreePath, startPoint).ConfigureAwait(false);
                if (add.ExitCode != 0)
                {
                    // `worktree add -b` can create the branch and then fail on the path. Say so rather than
                    // delete it: the branch may instead belong to a spawn that raced this one for the same
                    // name, and deleting it would destroy that spawn's work. A retry takes the existing-branch
                    // path above.
                    string leftover = await ResolveCommitAsync(mainRoot, $"refs/heads/{branch}").ConfigureAwait(false) != null
                        ? $" Branch '{branch}' now exists; spawning again with it checks it out."
                        : string.Empty;
                    return HelperWorktreeResult.Refused($"git worktree add failed: {OneLine(add.Stderr)}{leftover}");
                }
            }

            string? warning = null;
            try
            {
                WorktreeManager.SeedVendoredArtifacts(mainRoot, worktreePath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Seeding only copies gitignored build tools (tools/rg.exe). A helper without them can still
                // work, so the spawn goes ahead, but the caller is told rather than left to find out from a
                // failed build.
                warning = $"Copying the gitignored tools/ folder into the worktree failed ({ex.Message}); a build that needs tools/rg.exe will fail there.";
            }

            string? head = await ResolveCommitAsync(worktreePath, "HEAD").ConfigureAwait(false);
            return new HelperWorktreeResult(true, null, worktreePath, branch, head, CreatedWorktree: true, CreatedBranch: !branchExists, warning);
        }

        private static async Task<HelperWorktreeResult> ReuseAsync(
            string mainRoot, string worktreePath, string branch, string? registeredBranch, string? baseRef, string? baseCommit)
        {
            if (!string.Equals(registeredBranch, $"refs/heads/{branch}", StringComparison.Ordinal))
            {
                string onWhat = registeredBranch == null ? "a detached HEAD" : $"branch '{registeredBranch.Replace("refs/heads/", string.Empty, StringComparison.Ordinal)}'";
                return HelperWorktreeResult.Refused(
                    $"{worktreePath} already exists on {onWhat}, not '{branch}'. It is reused only when it is on the requested branch. Nothing was changed.");
            }

            if (!Directory.Exists(worktreePath))
            {
                return HelperWorktreeResult.Refused(
                    $"{worktreePath} is registered as a worktree but its directory is missing. Run 'git worktree prune' in {mainRoot}, then spawn again.");
            }

            if (baseCommit != null && !await IsAncestorAsync(mainRoot, baseCommit, $"refs/heads/{branch}").ConfigureAwait(false))
            {
                return HelperWorktreeResult.Refused(
                    $"{worktreePath} is on '{branch}', but that branch does not contain baseRef '{baseRef}'. Nothing was changed.");
            }

            string? head = await ResolveCommitAsync(worktreePath, "HEAD").ConfigureAwait(false);
            return new HelperWorktreeResult(true, null, worktreePath, branch, head, CreatedWorktree: false, CreatedBranch: false);
        }

        private static async Task<string?> ResolveCommitAsync(string repo, string rev)
        {
            var (exit, stdout, _) = await GitExec.RunAsync(repo, "rev-parse", "--verify", "--quiet", "--end-of-options", rev + "^{commit}").ConfigureAwait(false);
            string sha = stdout.Trim();
            return exit == 0 && sha.Length > 0 ? sha : null;
        }

        private static async Task<bool> IsAncestorAsync(string repo, string ancestor, string descendant)
        {
            var (exit, _, _) = await GitExec.RunAsync(repo, "merge-base", "--is-ancestor", ancestor, descendant).ConfigureAwait(false);
            return exit == 0;
        }

        /// <summary>Every registered worktree and the full ref it has checked out (null when detached); null if git failed.</summary>
        /// <remarks>
        /// Not <c>WorktreeListService.ParsePorcelain</c>: that one shortens the ref and marks a detached HEAD
        /// with the text "(detached)", which a branch could also be named. Reuse compares the FULL ref, so it
        /// keeps its own parser.
        /// </remarks>
        private static async Task<List<(string Path, string? BranchRef)>?> ListWorktreesAsync(string mainRoot)
        {
            var result = await GitExec.RunAsync(mainRoot, "worktree", "list", "--porcelain").ConfigureAwait(false);
            if (result.ExitCode != 0)
                return null;

            var list = new List<(string, string?)>();
            string? path = null;
            string? branchRef = null;
            foreach (string raw in result.Stdout.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    if (path != null)
                        list.Add((path, branchRef));
                    path = line.Substring("worktree ".Length);
                    branchRef = null;
                }
                else if (line.StartsWith("branch ", StringComparison.Ordinal))
                {
                    branchRef = line.Substring("branch ".Length);
                }
            }

            if (path != null)
                list.Add((path, branchRef));
            return list;
        }

        // Windows paths: git prints forward slashes, and the file system ignores case.
        private static bool SamePath(string a, string b)
            => string.Equals(WorktreeManager.NormalizePath(a), WorktreeManager.NormalizePath(b), StringComparison.OrdinalIgnoreCase);

        // git worktree add prints progress ("Preparing worktree ...") to stderr before the fatal line, so
        // keep all of it, on one line, rather than guessing which line is the reason.
        private static string OneLine(string text)
            => Regex.Replace(text.Trim(), @"\s*\r?\n\s*", " | ");
    }
#pragma warning restore CA3003
}
