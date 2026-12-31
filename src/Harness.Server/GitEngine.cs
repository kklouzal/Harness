using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class GitOperationException(string message) : Exception(message);

/// <summary>The worktree as a tree object, captured through the private snapshot index.</summary>
internal sealed record GitWorktreeTree(string TreeSha, IReadOnlyList<string> OmittedFiles, bool ListingTruncated);

internal sealed record GitDiffStats(int FilesChanged, int Insertions, int Deletions)
{
    internal static readonly GitDiffStats Empty = new(0, 0, 0);
}

internal sealed record GitSyncOutcome(string Status, IReadOnlyList<string> Conflicts, string? Message);

internal sealed record GitInvariantViolation(string Code, string Message);

/// <summary>
/// Every local git operation of coding projects (PHASE2-DESIGN D1, D2, D3), executed by the
/// owner's execution container through <see cref="GitRunnerClient"/>: project setup and maintenance under the project
/// descriptor, conversation operations under the worktree's build descriptor (Harness-authored
/// argv with hooks disabled; plan mode restricts the agent, not Harness). Paths given to git are
/// relative to the descriptor's working directory, so the engine never names execution-container paths.
/// Change detection goes through the persistent private index <c>harness-index</c> in the
/// worktree's git directory, reset to HEAD (keeping stat data of unchanged entries) before every capture, so the
/// branch, the working tree and the agent's own index never move during a snapshot.
/// </summary>
internal sealed partial class GitEngine(GitRunnerClient git, TimeProvider timeProvider, IProjectTreeGate? projectTrees = null)
{
    internal const long LargeFileBytes = 5 * 1024 * 1024;
    internal const string SnapshotIndex = "harness-index";
    internal const string ZeroSha = "0000000000000000000000000000000000000000";
    internal const string HarnessName = "Harness";
    internal const string HarnessEmail = "harness@harness.local";
    internal const int MaximumOmittedReported = 50;
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan MaintenanceTimeout = TimeSpan.FromSeconds(900);

    /// <summary>D1.4/D3 runtime directories, excluded through <c>repo.git/info/exclude</c>.</summary>
    internal static readonly string[] ExcludedRuntimePatterns =
    [
        "/.harness/exec-output/", "/.harness/exec-jobs/", "/.harness/mcp-output/", "/.harness/device-output/",
        "/.harness/inbox/", "/.harness/outbox/",
        "/.home/", "/.tmp/", "/.tools/", "/.playwright*/"
    ];

    /// <summary>
    /// Caches and dependency trees that tools regenerate and no project means to version, excluded by default so
    /// turn commits and checkpoints do not carry them where a project has no ignore rule (docs/coding.md). Only
    /// unambiguous names: <c>build/</c>, <c>dist/</c>, <c>bin/</c> and the like are often source. Being exclude
    /// rules, they never untrack a file the project tracks, and a project's <c>.gitignore</c> outranks them, so
    /// a <c>!</c> pattern there includes any of them again.
    /// </summary>
    internal static readonly string[] DefaultExcludedPatterns =
    [
        "__pycache__/", "*.py[co]", ".pytest_cache/", ".mypy_cache/", ".ruff_cache/", ".venv/",
        "node_modules/", ".DS_Store", "Thumbs.db"
    ];

    /// <summary>The whole of <c>repo.git/info/exclude</c>, which Harness owns: no sandbox can write <c>repo.git/info</c>.</summary>
    internal static readonly string RepositoryExclude =
        "# Harness runtime directories (not project content)\n" + string.Join('\n', ExcludedRuntimePatterns) + "\n"
        + "# Harness default excludes: regenerated caches and dependencies (a project's .gitignore can include them again)\n"
        + string.Join('\n', DefaultExcludedPatterns) + "\n";

    private static readonly IReadOnlyDictionary<string, string> Index =
        new Dictionary<string, string>(StringComparer.Ordinal) { [GitRunRequest.IndexFileVariable] = SnapshotIndex };

    internal static string WorktreeArgument(Guid conversationId) =>
        $"{ExecutionRootLayout.WorktreesDirectory}/{conversationId:D}";

    internal static string SnapshotRef(Guid conversationId, Guid runId, int number) =>
        $"refs/harness/snapshots/{conversationId:D}/{runId:D}/{number.ToString(CultureInfo.InvariantCulture)}";

    internal static string CheckpointRef(Guid conversationId, Guid checkpointId) =>
        $"refs/harness/checkpoints/{conversationId:D}/{checkpointId:D}";

    /// <summary>The one ref that keeps the commits of the checkpoints a branched conversation took over (<see cref="KeepCommitsAsync"/>).</summary>
    internal static string BranchedCheckpointsRef(Guid conversationId) => $"refs/harness/checkpoints/{conversationId:D}/history";

    internal static string SafetyRef(Guid conversationId, Guid rewindId) =>
        $"refs/harness/safety/{conversationId:D}/{rewindId:D}";

    internal static string ArchiveRef(Guid conversationId) => $"refs/harness/archive/{conversationId:D}";

    internal static bool IsSha(string? text) => text is { Length: 40 } && text.All(char.IsAsciiHexDigitLower);

    // Project setup ------------------------------------------------------------------------------

    /// <summary>
    /// Creates the bare repository with its default branch and the repository configuration that
    /// keeps maintenance under Harness control. The caller writes <c>info/exclude</c>.
    /// </summary>
    internal async Task InitializeRepositoryAsync(ExecRootDescriptor project, string defaultBranch, CancellationToken token)
    {
        await RequireAsync(project, ["init", "--bare", "--quiet", $"--initial-branch={defaultBranch}"], token: token,
            timeout: SetupTimeout);
        foreach (var (key, value) in new[]
                 {
                     ("gc.worktreePruneExpire", "never"), ("gc.auto", "0"), ("maintenance.auto", "false"),
                     ("core.logAllRefUpdates", "true"), ("receive.denyCurrentBranch", "refuse")
                 })
            await RequireAsync(project, ["config", key, value], token: token);
    }

    /// <summary>
    /// The git behaviour probed on a remote share (<c>core.symlinks</c>, <c>core.filemode</c>,
    /// <c>core.ignorecase</c>), set in the bare repository's config, which every worktree shares.
    /// </summary>
    internal async Task ApplyStorageConfigAsync(ExecRootDescriptor project, IReadOnlyDictionary<string, string> config,
        CancellationToken token)
    {
        foreach (var (key, value) in config.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (key is not ("core.symlinks" or "core.filemode" or "core.ignorecase") || value is not ("true" or "false"))
                throw new ArgumentException($"Storage git config {key}={value} is not one Harness applies.");
            await RequireAsync(project, ["config", key, value], token: token);
        }
    }

    /// <summary>The root commit of a new project: an empty tree, or one with the given <c>.gitignore</c>.</summary>
    internal async Task<string> CreateInitialCommitAsync(ExecRootDescriptor project, string defaultBranch, string message,
        CancellationToken token, byte[]? gitIgnore = null)
    {
        var entries = gitIgnore is null ? []
            : Encoding.UTF8.GetBytes($"100644 blob {await TextAsync(project, ["hash-object", "-w", "--stdin"], null, gitIgnore, token)}\t.gitignore\n");
        var tree = await TextAsync(project, ["mktree"], null, entries, token);
        var commit = await CommitTreeAsync(project, tree, [], message, HarnessIdentity(), token);
        await CreateRefAsync(project, $"refs/heads/{defaultBranch}", commit, token);
        return commit;
    }

    /// <summary>An unborn branch in a temporary worktree, for an import commit.</summary>
    internal Task AddOrphanWorktreeAsync(ExecRootDescriptor project, Guid worktreeId, string branch, CancellationToken token) =>
        RequireAsync(project, ["worktree", "add", "--quiet", "--orphan", "-b", branch, WorktreeArgument(worktreeId)],
            token: token, timeout: SetupTimeout);

    /// <summary>Commits the imported worktree as the root commit of the default branch.</summary>
    internal async Task<(string Commit, GitWorktreeTree Tree)> CommitImportAsync(ExecRootDescriptor worktree,
        string serverWorktree, string defaultBranch, string message, CancellationToken token)
    {
        var tree = await CaptureTreeAsync(worktree, serverWorktree, token, readHead: false);
        var commit = await CommitTreeAsync(worktree, tree.TreeSha, [], message, HarnessIdentity(), token);
        await CreateRefAsync(worktree, $"refs/heads/{defaultBranch}", commit, token);
        return (commit, tree);
    }

    internal async Task AddWorktreeAsync(ExecRootDescriptor project, Guid conversationId, string branch, string startCommit,
        CancellationToken token)
    {
        var path = WorktreeArgument(conversationId);
        await RequireAsync(project, ["worktree", "add", "--quiet", "-b", branch, path, startCommit], token: token,
            timeout: SetupTimeout);
        await RequireAsync(project, ["worktree", "lock", "--reason", "Harness coding conversation", path], token: token);
    }

    /// <summary>Removes a worktree directory and its administration; idempotent for an absent worktree.</summary>
    internal async Task RemoveWorktreeAsync(ExecRootDescriptor project, Guid worktreeId, CancellationToken token)
    {
        var path = WorktreeArgument(worktreeId);
        var listed = await TextAsync(project, ["worktree", "list", "--porcelain", "-z"], token: token);
        if (!listed.Split('\0').Any(line => line.StartsWith("worktree ", StringComparison.Ordinal)
                && line.EndsWith("/" + path, StringComparison.Ordinal)))
        {
            await RequireAsync(project, ["worktree", "prune"], token: token);
            return;
        }
        await RunAsync(project, ["worktree", "unlock", path], token: token);
        await RequireAsync(project, ["worktree", "remove", "--force", "--force", path], token: token, timeout: MaintenanceTimeout);
    }

    // Capture, snapshots and commits ---------------------------------------------------------------

    /// <summary>
    /// The worktree's content as a tree: the private index is reset to HEAD keeping stat data
    /// (<c>read-tree --reset</c>, which also skips the up-to-date check), then <c>add -A</c> records every change. Untracked files above
    /// <see cref="LargeFileBytes"/> are left out and reported.
    /// </summary>
    internal async Task<GitWorktreeTree> CaptureTreeAsync(ExecRootDescriptor root, string serverWorktree,
        CancellationToken token, bool readHead = true)
    {
        var (omitted, truncated) = await LargeFilesAsync(root, serverWorktree, token, readHead);
        if (omitted.Count == 0)
            await RequireAsync(root, ["add", "-A"], Index, token: token, timeout: MaintenanceTimeout);
        else
        {
            var pathspec = new StringBuilder(".\0");
            foreach (var path in omitted) pathspec.Append(":(exclude,literal)").Append(path).Append('\0');
            await RequireAsync(root, ["add", "-A", "--pathspec-from-file=-", "--pathspec-file-nul"], Index,
                Encoding.UTF8.GetBytes(pathspec.ToString()), token, MaintenanceTimeout);
        }
        var tree = await TextAsync(root, ["write-tree"], Index, token: token);
        return new(tree, omitted, truncated);
    }

    /// <summary>The untracked files above <see cref="LargeFileBytes"/>, which no snapshot holds. Resets the private index to HEAD.</summary>
    internal async Task<(IReadOnlyList<string> Paths, bool ListingTruncated)> LargeFilesAsync(ExecRootDescriptor root, string serverWorktree,
        CancellationToken token, bool readHead = true)
    {
        if (readHead) await RequireAsync(root, ["read-tree", "--reset", "HEAD"], Index, token: token);
        var untracked = await RunAsync(root, ["ls-files", "-z", "--others", "--exclude-standard"], Index, token: token);
        Require("list untracked files", untracked);
        return ([.. Encoding.UTF8.GetString(untracked.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => WorkspaceFileSystem.TryGetRegularFileSize(serverWorktree, path) is > LargeFileBytes)], untracked.StdoutTruncated);
    }

    /// <summary>The folders of a tree that are repositories of their own (a submodule, a clone inside the project): git records the
    /// commit they are at, not their files.</summary>
    internal async Task<IReadOnlyList<string>> RepositoriesInAsync(ExecRootDescriptor root, string tree, CancellationToken token)
    {
        const string commit = "commit ";
        var folders = await RunAsync(root, ["ls-tree", "-r", "-d", "-z", "--format=%(objecttype) %(path)", tree], token: token);
        Require("list folders", folders);
        return [.. Encoding.UTF8.GetString(folders.Stdout).Split('\0').Where(folder => folder.StartsWith(commit, StringComparison.Ordinal))
            .Select(folder => folder[commit.Length..])];
    }

    internal async Task<string> CommitTreeAsync(ExecRootDescriptor root, string tree, IReadOnlyList<string> parents,
        string message, IReadOnlyDictionary<string, string> identity, CancellationToken token)
    {
        var arguments = new List<string> { "commit-tree", tree };
        foreach (var parent in parents) arguments.AddRange(["-p", parent]);
        arguments.AddRange(["-F", "-"]);
        return await TextAsync(root, arguments, identity, Encoding.UTF8.GetBytes(message.TrimEnd() + "\n"), token);
    }

    internal Task CreateRefAsync(ExecRootDescriptor root, string reference, string commit, CancellationToken token) =>
        RequireAsync(root, ["update-ref", reference, commit, ZeroSha], token: token);

    /// <summary>Points <paramref name="reference"/> at <paramref name="commit"/>, whatever it held (a Harness-owned ref).</summary>
    internal Task SetRefAsync(ExecRootDescriptor root, string reference, string commit, CancellationToken token) =>
        RequireAsync(root, ["update-ref", reference, commit], token: token);

    /// <summary>
    /// Compare-and-swap of a branch or ref from <paramref name="expected"/> to <paramref name="commit"/>. The reflog entry
    /// says Harness made the move (<see cref="HarnessMoveMessage"/>), which the source-branch guard rule reads
    /// (<see cref="MovedByHarnessAsync"/>).
    /// </summary>
    internal Task MoveRefAsync(ExecRootDescriptor root, string reference, string commit, string expected, CancellationToken token) =>
        RequireAsync(root, ["update-ref", "-m", HarnessMoveMessage, reference, commit, expected], token: token);

    internal const string HarnessMoveMessage = "harness: moved by Harness";

    /// <summary>
    /// Whether the newest reflog entry of <paramref name="reference"/> is Harness's move to <paramref name="commit"/>: a turn
    /// commit, a milestone, a restore or redo, a merge. An agent can write the same message with raw git, which only hides
    /// its own move from the guard (the rule is best effort, not a boundary).
    /// </summary>
    internal async Task<bool> MovedByHarnessAsync(ExecRootDescriptor root, string reference, string commit, CancellationToken token)
    {
        var result = await RunAsync(root, ["log", "-g", "-1", "--format=%H%x00%gs", reference, "--"], token: token);
        if (result.Status != "succeeded") return false;
        var entry = Encoding.UTF8.GetString(result.Stdout).TrimEnd('\n').Split('\0');
        return entry is [var sha, var message] && sha == commit && message == HarnessMoveMessage;
    }

    /// <summary>Deletes refs in one transaction (<c>update-ref --stdin</c>); absent refs are fine.</summary>
    internal async Task DeleteRefsAsync(ExecRootDescriptor root, IReadOnlyList<string> references, CancellationToken token)
    {
        for (var start = 0; start < references.Count; start += 2000)
        {
            var input = new StringBuilder();
            foreach (var reference in references.Skip(start).Take(2000)) input.Append("delete ").Append(reference).Append('\n');
            await RequireAsync(root, ["update-ref", "--stdin"], stdin: Encoding.UTF8.GetBytes(input.ToString()), token: token);
        }
    }

    /// <summary>Resets the agent's own index to HEAD after Harness moved the branch (mixed reset, no file changes).</summary>
    internal Task ResetIndexAsync(ExecRootDescriptor root, CancellationToken token) =>
        RequireAsync(root, ["reset", "--quiet"], token: token, timeout: MaintenanceTimeout);

    internal async Task<string> HeadAsync(ExecRootDescriptor root, CancellationToken token) =>
        await TextAsync(root, ["rev-parse", "--verify", "HEAD^{commit}"], token: token);

    internal async Task<string?> ResolveAsync(ExecRootDescriptor root, string revision, CancellationToken token)
    {
        var result = await RunAsync(root, ["rev-parse", "--verify", "--quiet", revision], token: token);
        // Only git's own answer means there is no such revision: a run that timed out or could not start says nothing about it.
        return result.Status switch
        {
            "succeeded" => Text(result),
            "failed" => null,
            _ => throw Failure("resolve " + revision, result)
        };
    }

    internal async Task<string> TreeOfAsync(ExecRootDescriptor root, string commit, CancellationToken token) =>
        await TextAsync(root, ["rev-parse", "--verify", commit + "^{tree}"], token: token);

    /// <summary>The best common ancestor of two commits (<c>git merge-base</c>), or null when they share none.</summary>
    internal async Task<string?> MergeBaseAsync(ExecRootDescriptor root, string first, string second, CancellationToken token)
    {
        var result = await RunAsync(root, ["merge-base", first, second], token: token);
        if (result.Status == "failed" && result.ExitCode == 1) return null;
        Require("find the merge base", result);
        return Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    /// <summary>The newest commit reachable from <paramref name="tip"/> whose message contains <paramref name="line"/> literally, or null.</summary>
    internal async Task<string?> FindCommitByMessageAsync(ExecRootDescriptor root, string tip, string line, CancellationToken token)
    {
        var commit = await TextAsync(root, ["log", "-1", "--format=%H", "--fixed-strings", "--grep=" + line, tip], token: token);
        return commit.Length == 0 ? null : commit;
    }

    /// <summary>The newest commit of <c>from..to</c> made up to <paramref name="time"/> that holds exactly <paramref name="tree"/>, or null.</summary>
    internal async Task<string?> FindCommitOfTreeAsync(ExecRootDescriptor root, string from, string to, string tree, DateTime time, CancellationToken token)
    {
        var commits = await TextAsync(root, ["log", "--max-count=4000", "--format=%H %T",
            string.Create(CultureInfo.InvariantCulture, $"--until={time:yyyy-MM-dd'T'HH:mm:ss'Z'}"), $"{from}..{to}"], token: token);
        return commits.Split('\n').FirstOrDefault(line => line.EndsWith(" " + tree, StringComparison.Ordinal))?.Split(' ')[0];
    }

    /// <summary>
    /// Points <paramref name="reference"/> at a commit from which all of <paramref name="commits"/> can be reached, so one ref
    /// keeps any number of them. Returns those the repository no longer has.
    /// </summary>
    internal async Task<IReadOnlyList<string>> KeepCommitsAsync(ExecRootDescriptor root, string reference, IReadOnlyCollection<string> commits,
        string message, CancellationToken token)
    {
        const int batch = 2000; // Lines of a commit and its parents, within the runner's output bound.
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var some in commits.Distinct(StringComparer.Ordinal).Chunk(batch))
        {
            var listed = await TextAsync(root, ["rev-list", "--no-walk=unsorted", "--parents", "--ignore-missing", "--stdin"], null,
                Encoding.ASCII.GetBytes(string.Join('\n', some) + "\n"), token);
            foreach (var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var ids = line.Split(' ');
                found.Add(ids[0]);
                parents.UnionWith(ids.Skip(1));
            }
        }
        // A checkpoint's commit is usually the parent of the next one: only the ends are named, 200 at a time (the runner's arguments).
        string? tip = null;
        foreach (var ends in found.Where(commit => !parents.Contains(commit)).Chunk(200))
            tip = await CommitTreeAsync(root, await TreeOfAsync(root, ends[0], token), tip is null ? ends : [tip, .. ends], message,
                HarnessIdentity(), token);
        if (tip is not null) await SetRefAsync(root, reference, tip, token);
        return [.. commits.Except(found, StringComparer.Ordinal)];
    }

    internal async Task<bool> IsAncestorAsync(ExecRootDescriptor root, string ancestor, string descendant, CancellationToken token)
    {
        var result = await RunAsync(root, ["merge-base", "--is-ancestor", ancestor, descendant], token: token);
        return result.Status switch
        {
            "succeeded" => true,
            "failed" when result.ExitCode == 1 => false,
            _ => throw Failure("check ancestry", result)
        };
    }

    internal async Task<GitDiffStats> DiffStatsAsync(ExecRootDescriptor root, string from, string to, CancellationToken token)
    {
        if (from == to) return GitDiffStats.Empty;
        var text = await TextAsync(root, ["diff-tree", "-r", "--shortstat", from, to], token: token);
        return ParseShortStat(text);
    }

    internal static GitDiffStats ParseShortStat(string text)
    {
        var files = ShortStatFiles().Match(text);
        var insertions = ShortStatInsertions().Match(text);
        var deletions = ShortStatDeletions().Match(text);
        static int Value(Match match) => match.Success
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return new(Value(files), Value(insertions), Value(deletions));
    }

    /// <summary>
    /// Paths that differ between two trees (renames off), bounded by the runner's output limit. A byte of a name that is
    /// not UTF-8 is kept as <see cref="WorkspaceFileSystem.EntryName"/> does, so <see cref="RestorePathsAsync"/> names the
    /// same file; as U+FFFD it would name none, and one such file would fail a whole rewind.
    /// </summary>
    internal async Task<IReadOnlyList<string>> ChangedPathsAsync(ExecRootDescriptor root, string from, string to,
        IReadOnlyList<string>? paths, CancellationToken token)
    {
        var arguments = new List<string> { "diff-tree", "-r", "-z", "--name-only", "--no-renames", from, to };
        if (paths is { Count: > 0 })
        {
            arguments.Add("--");
            arguments.AddRange(paths.Select(path => ":(literal)" + path));
        }
        var result = await RunAsync(root, arguments, token: token);
        Require("list changed files", result);
        if (result.StdoutTruncated)
            throw new GitOperationException("Too many files differ from this checkpoint to restore in one operation. Rewind to a nearer checkpoint first, or ask the agent to restore the paths it needs with git_checkpoint.");
        var changed = new List<string>();
        for (var rest = result.Stdout.AsSpan(); rest.IndexOf((byte)0) is var end and >= 0; rest = rest[(end + 1)..])
            changed.Add(WorkspaceFileSystem.EntryName(rest[..end]));
        return changed;
    }

    /// <summary>
    /// Restores exactly these worktree paths to their content in <paramref name="source"/>; a path
    /// absent there is removed. Tracking comes from the private index, which must hold the current
    /// worktree tree (after <see cref="CaptureTreeAsync"/>). The agent's index is untouched.
    /// </summary>
    internal async Task RestorePathsAsync(ExecRootDescriptor root, string source, IReadOnlyList<string> paths, CancellationToken token)
    {
        if (paths.Count == 0) return;
        using var input = new MemoryStream();
        foreach (var path in paths)
        {
            var name = WorkspaceFileSystem.NativeName(path);
            input.Write(":(literal)"u8);
            input.Write(name, 0, Array.IndexOf(name, (byte)0) + 1);
        }
        if (input.Length > GitRunRequest.MaximumStdinBytes)
            throw new GitOperationException("Too many paths to restore in one operation; restore by path instead.");
        await RequireAsync(root, ["restore", $"--source={source}", "--worktree", "--no-overlay",
            "--pathspec-from-file=-", "--pathspec-file-nul"], Index, input.ToArray(), token, MaintenanceTimeout);
    }

    // Inspection ---------------------------------------------------------------------------------

    internal async Task<string?> CurrentBranchAsync(ExecRootDescriptor root, CancellationToken token)
    {
        var result = await RunAsync(root, ["symbolic-ref", "--quiet", "HEAD"], token: token);
        return result.Status == "succeeded" ? Text(result) : result.ExitCode == 1 ? null : throw Failure("read HEAD", result);
    }

    internal async Task<(int Ahead, int Behind)> AheadBehindAsync(ExecRootDescriptor root, string baseRef, CancellationToken token)
    {
        var text = await TextAsync(root, ["rev-list", "--left-right", "--count", $"{baseRef}...HEAD"], token: token);
        var parts = text.Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) throw new GitOperationException("git rev-list returned an unexpected count.");
        return (int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[0], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The commits of the default branch and of every conversation branch (<c>refs/heads/harness/</c>),
    /// by full ref name: one ref listing, no history walk.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, string>> BranchTipsAsync(ExecRootDescriptor root, string defaultBranch,
        CancellationToken token)
    {
        var result = await RunAsync(root, ["for-each-ref", "--format=%(objectname) %(refname)", $"refs/heads/{defaultBranch}",
            "refs/heads/harness/"], token: token);
        Require("list branches", result);
        if (result.StdoutTruncated) throw new GitOperationException("Too many branches to list in one pass.");
        var tips = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Encoding.UTF8.GetString(result.Stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 42 || line[40] != ' ' || !IsSha(line[..40]))
                throw new GitOperationException("git for-each-ref returned an unexpected line.");
            tips[line[41..]] = line[..40];
        }
        return tips;
    }

    /// <summary>
    /// Commits each of <paramref name="references"/> (full ref names) has that <paramref name="baseCommit"/>
    /// lacks (ahead) and the reverse (behind), in one walk (<c>%(ahead-behind:...)</c>, git 2.41+), with
    /// the commit the counts were taken at. References that no longer exist are absent from the result.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, (string Tip, int Ahead, int Behind)>> AheadBehindAsync(ExecRootDescriptor root,
        string baseCommit, IReadOnlyList<string> references, CancellationToken token)
    {
        if (!IsSha(baseCommit)) throw new ArgumentException("The base must be a full commit ID.", nameof(baseCommit));
        var counts = new Dictionary<string, (string, int, int)>(StringComparer.Ordinal);
        // Each ref name is one exact for-each-ref pattern; chunks stay within the runner's argument bound.
        foreach (var chunk in references.Chunk(GitRunRequest.MaximumArguments - 8))
        {
            var result = await RunAsync(root,
                ["for-each-ref", $"--format=%(objectname) %(refname) %(ahead-behind:{baseCommit})", .. chunk],
                token: token, timeout: MaintenanceTimeout);
            Require("count ahead and behind", result);
            if (result.StdoutTruncated) throw new GitOperationException("git for-each-ref output exceeded its bound.");
            foreach (var line in Encoding.UTF8.GetString(result.Stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(' ');
                if (parts.Length != 4 || !IsSha(parts[0])
                    || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ahead)
                    || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var behind))
                    throw new GitOperationException("git for-each-ref returned an unexpected ahead-behind line.");
                counts[parts[1]] = (parts[0], ahead, behind);
            }
        }
        return counts;
    }

    /// <summary>The agent's view of its changes: porcelain v1 status of the real index and worktree.</summary>
    internal async Task<(IReadOnlyList<(string Status, string Path)> Entries, bool Truncated)> StatusAsync(
        ExecRootDescriptor root, int limit, CancellationToken token)
    {
        var result = await RunAsync(root, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames"], token: token);
        Require("read status", result);
        var entries = new List<(string, string)>();
        var truncated = result.StdoutTruncated;
        foreach (var record in Encoding.UTF8.GetString(result.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length < 4) continue;
            if (entries.Count == limit) { truncated = true; break; }
            entries.Add((record[..2], record[3..]));
        }
        return (entries, truncated);
    }

    internal async Task<IReadOnlyList<string>> ConflictedPathsAsync(ExecRootDescriptor root, CancellationToken token)
    {
        var result = await RunAsync(root, ["diff", "--name-only", "-z", "--diff-filter=U"], token: token);
        Require("list conflicts", result);
        return Encoding.UTF8.GetString(result.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Bounded patch text with a stat header; <paramref name="truncated"/> when cut.</summary>
    internal async Task<(string Text, bool Truncated)> DiffAsync(ExecRootDescriptor root, string from, string to,
        IReadOnlyList<string>? paths, bool statOnly, int maximumBytes, CancellationToken token)
    {
        var arguments = new List<string> { "diff-tree", "-r", "--no-color", "--find-renames", "--stat=160,120" };
        if (!statOnly) arguments.Add("-p");
        arguments.AddRange([from, to]);
        if (paths is { Count: > 0 })
        {
            arguments.Add("--");
            arguments.AddRange(paths.Select(path => ":(literal)" + path));
        }
        var result = await RunAsync(root, arguments, token: token);
        Require("diff", result);
        return Bound(result.Stdout, maximumBytes, result.StdoutTruncated);
    }

    /// <summary>
    /// The exact patch bytes of a commit against its first parent, cut at a line boundary (and never
    /// inside a UTF-8 sequence) to <paramref name="maximumBytes"/>; <c>Truncated</c> when cut.
    /// </summary>
    internal async Task<(byte[] Patch, bool Truncated)> CommitPatchAsync(ExecRootDescriptor root, string commit,
        int maximumBytes, CancellationToken token, TimeSpan timeout)
    {
        var result = await RunAsync(root, ["diff-tree", "-r", "-p", "--no-color", "--find-renames", commit + "^", commit],
            token: token, timeout: timeout);
        Require("diff", result);
        var length = CutLength(result.Stdout, maximumBytes);
        return (result.Stdout[..length], length < result.Stdout.Length || result.StdoutTruncated);
    }

    internal async Task<(string Text, bool Truncated)> ShowAsync(ExecRootDescriptor root, string commit, bool statOnly,
        int maximumBytes, CancellationToken token)
    {
        var arguments = new List<string> { "show", "--no-color", "--find-renames", "--stat=160,120",
            "--format=commit %H%nparents %P%nauthor %an <%ae> %aI%ncommitter %cn <%ce> %cI%n%n%B" };
        // --stat alone prints no patch, and --no-patch after it (git 2.42 and later) prints no stat either.
        if (!statOnly) arguments.Add("--patch");
        arguments.Add(commit);
        var result = await RunAsync(root, arguments, token: token);
        Require("show the commit", result);
        return Bound(result.Stdout, maximumBytes, result.StdoutTruncated);
    }

    // Invariant guard ------------------------------------------------------------------------------

    internal static readonly string[] OperationMarkers =
        ["rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_LOG"];

    /// <summary>
    /// GAP-REPORT §4.4: still on its own branch, no rebase/merge left in progress outside
    /// <c>git_sync</c>, and the default branch not rewritten. <paramref name="serverAdministration"/>
    /// is <c>repo.git/worktrees/&lt;conversation&gt;</c> on the server (operation markers are files git
    /// writes there).
    /// </summary>
    internal async Task<IReadOnlyList<GitInvariantViolation>> CheckInvariantsAsync(ExecRootDescriptor root,
        string serverAdministration, string branch, string defaultBranch, string? recordedMain, string? syncOperation,
        CancellationToken token)
    {
        if (root.ProjectId is { } project) await RequireProjectTreeAsync(root.OwnerUserId, project, token);
        var violations = new List<GitInvariantViolation>();
        var markers = OperationMarkers.Where(marker => Path.Exists(Path.Combine(serverAdministration, marker))
            && !(marker == "CHERRY_PICK_HEAD" && IsRebaseLeftover(serverAdministration))).ToArray();
        if (syncOperation is null && markers.Length > 0)
            violations.Add(new("operation_in_progress",
                $"A git operation is in progress outside git_sync ({string.Join(", ", markers)}). Finish or abort it with git (for example `git rebase --abort`), or use git_sync."));
        var head = await CurrentBranchAsync(root, token);
        if (syncOperation is null && head != $"refs/heads/{branch}")
            violations.Add(new(head is null ? "detached_head" : "branch_switched", head is null
                ? $"HEAD is detached; this conversation works only on its branch {branch}. Run `git switch {branch}`."
                : $"The worktree is on {head["refs/heads/".Length..]} instead of this conversation's branch {branch}. Run `git switch {branch}`; other branches are not this conversation's."));
        if (recordedMain is not null)
        {
            var main = await ResolveAsync(root, $"refs/heads/{defaultBranch}", token);
            if (main != recordedMain)
                violations.Add(new("main_rewritten",
                    $"{defaultBranch} was changed from {recordedMain[..12]} to {(main is null ? "nothing (deleted)" : main[..12])}. Harness never changes {defaultBranch}; restore it with `git update-ref refs/heads/{defaultBranch} {recordedMain}`."));
        }
        return violations;
    }

    // A rebase that stops on a conflict writes CHERRY_PICK_HEAD (and REBASE_HEAD, the same commit) and deletes the former
    // at once. Deleting a ref takes the repository's packed-refs lock, which a worktree root's sandbox keeps read-only (D2),
    // so the deletion fails and CHERRY_PICK_HEAD outlives the rebase. Where git_sync's rebase stops, Harness deletes it
    // (RemoveCherryPickHead); an agent's own rebase in exec leaves it naming REBASE_HEAD's commit. Once no rebase is in
    // progress, that is a leftover, not a cherry-pick (REBASE_HEAD stays after any rebase in plain git too).
    private static bool IsRebaseLeftover(string serverAdministration)
    {
        if (SyncInProgress(serverAdministration, merge: false)) return false;
        var cherryPick = ReadPseudoref(Path.Combine(serverAdministration, "CHERRY_PICK_HEAD"));
        return cherryPick is not null && cherryPick == ReadPseudoref(Path.Combine(serverAdministration, "REBASE_HEAD"));
    }

    // The object name a pseudoref file holds (bounded: the directory is agent-writable), or null.
    private static string? ReadPseudoref(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            var buffer = new byte[128];
            var read = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var text = Encoding.ASCII.GetString(buffer, 0, read).Trim();
            return read < buffer.Length && text.Length is 40 or 64 && text.All(char.IsAsciiHexDigitLower) ? text : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// While git_sync's rebase is stopped: deletes the CHERRY_PICK_HEAD the stop wrote, which git meant to delete at once and
    /// could not (packed-refs is read-only under a worktree root's sandbox). Left there, rebase --continue on a resolution that
    /// leaves the commit empty failed for good ("could not remove CHERRY_PICK_HEAD": it deletes it before moving on). Git keeps
    /// no state in it during a rebase (it deletes it at every stop), so the server removes the per-worktree file itself:
    /// unlinkat on the worktree's git directory, reached from the owner's root through the same no-follow chain the sandbox
    /// opens (ExecSandboxRoots: projects/&lt;project&gt;/repo.git/worktrees/&lt;conversation&gt;), so the unlink is confined by itself;
    /// the entry may be anything, and unlinking removes only the entry. The caller holds the worktree's git lane.
    /// <paramref name="completed"/>: git_sync's rebase just finished. Every commit it picked wrote CHERRY_PICK_HEAD and
    /// failed to delete it the same way, a clean rebase included, so the guard reported a cherry-pick in progress after it;
    /// nothing else can have written it (a rebase refuses to start during a cherry-pick, and the lane excludes the rest).
    /// </summary>
    private static void RemoveCherryPickHead(ExecRootDescriptor root, string serverAdministration, bool completed = false)
    {
        if (!completed && !SyncInProgress(serverAdministration, merge: false)) return;
        if (root.ProjectId is not { } project || root.ConversationId is not { } conversation)
            throw new InvalidOperationException("A rebase's CHERRY_PICK_HEAD is removed only in a coding worktree.");
        string[] segments = [.. ExecutionRootLayout.ProjectSegments(project), ExecutionRootLayout.RepositoryDirectory,
            ExecutionRootLayout.WorktreesDirectory, conversation.ToString("D")];
        // The owner's root, as the caller's path names it; the path must be exactly that layout beneath it.
        var ownerRoot = serverAdministration;
        for (var i = 0; i < segments.Length; i++) ownerRoot = Path.GetDirectoryName(ownerRoot)!;
        if (Path.Combine([ownerRoot, .. segments]) != serverAdministration)
            throw new InvalidOperationException("The worktree's git directory is not where the execution root layout puts it.");
        using var administration = WorkspaceFileSystem.OpenExistingDirectoryChain(ownerRoot, segments);
        administration.TryDeleteFile("CHERRY_PICK_HEAD");
    }

    // Sync -----------------------------------------------------------------------------------------

    internal async Task<GitSyncOutcome> StartSyncAsync(ExecRootDescriptor root, string serverAdministration, string defaultBranch,
        bool merge, string branch, IReadOnlyDictionary<string, string> identity, CancellationToken token)
    {
        var baseRef = $"refs/heads/{defaultBranch}";
        if (await IsAncestorAsync(root, baseRef, "HEAD", token))
            return new("up_to_date", [], $"{branch} already contains {defaultBranch}.");
        var result = merge
            ? await RunAsync(root, ["merge", "--no-ff", "--no-edit", "-m", $"Merge {defaultBranch} into {branch}", baseRef],
                identity, token: token, timeout: MaintenanceTimeout)
            : await RunAsync(root, ["rebase", "--no-autostash", "--no-autosquash", baseRef], identity, token: token,
                timeout: MaintenanceTimeout);
        return await SyncOutcomeAsync(root, serverAdministration, merge, result, token);
    }

    internal async Task<GitSyncOutcome> ContinueSyncAsync(ExecRootDescriptor root, string serverAdministration, bool merge,
        IReadOnlyDictionary<string, string> identity, CancellationToken token)
    {
        if (await StageResolvedAsync(root, token) is { } unresolved) return unresolved;
        if (merge)
            return await SyncOutcomeAsync(root, serverAdministration, merge,
                await RunAsync(root, ["commit", "--no-edit", "--quiet"], identity, token: token, timeout: MaintenanceTimeout), token);
        // A rebase stopped before Harness removed CHERRY_PICK_HEAD at the stop (SyncOutcomeAsync) loses it now.
        RemoveCherryPickHead(root, serverAdministration);
        // A resolution that leaves the stopped commit empty (its changes are already in the base branch): rebase --continue
        // drops that commit, which the outcome says.
        var empty = await LeavesCommitEmptyAsync(root, token);
        var stopped = ReadPseudoref(Path.Combine(serverAdministration, "REBASE_HEAD"));
        var outcome = await SyncOutcomeAsync(root, serverAdministration, merge: false,
            await RunAsync(root, ["rebase", "--continue"], identity, token: token, timeout: MaintenanceTimeout), token);
        // Dropped only when the rebase moved past that commit (finished, or stopped at another one).
        if (!empty || outcome.Status != "completed" && ReadPseudoref(Path.Combine(serverAdministration, "REBASE_HEAD")) == stopped)
            return outcome;
        const string dropped = "The commit being resolved was dropped: after the resolution it changed nothing (its changes were already in the base branch).";
        return outcome with { Message = outcome.Message is null ? dropped : dropped + " " + outcome.Message };
    }

    // The index equals HEAD and the worktree equals the index (tracked files): committing would record nothing.
    private async Task<bool> LeavesCommitEmptyAsync(ExecRootDescriptor root, CancellationToken token)
    {
        foreach (var arguments in new[] { new[] { "diff", "--cached", "--quiet" }, ["diff", "--quiet"] })
        {
            var result = await RunAsync(root, arguments, token: token);
            if (result.Status == "failed" && result.ExitCode == 1) return false;
            Require("compare the index", result);
        }
        return true;
    }

    /// <summary>
    /// Stages the conflicted files once no conflict marker remains in them; otherwise the <c>conflicts</c> outcome naming
    /// the files that still have markers (and nothing is staged).
    /// </summary>
    internal async Task<GitSyncOutcome?> StageResolvedAsync(ExecRootDescriptor root, CancellationToken token)
    {
        var conflicted = await ConflictedPathsAsync(root, token);
        if (conflicted.Count == 0) return null;
        var unresolved = new List<string>();
        foreach (var batch in PathspecBatches(conflicted))
        {
            var markers = await RunAsync(root, ["grep", "-l", "-z", "-I", "-e", "^<<<<<<< ", "-e", "^>>>>>>> ", "--", .. batch], token: token);
            if (markers.Status == "succeeded")
                unresolved.AddRange(Encoding.UTF8.GetString(markers.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries));
            else if (markers.ExitCode != 1) throw Failure("check conflict markers", markers);
        }
        if (unresolved.Count > 0)
            return new("conflicts", unresolved, "Conflict markers remain in these files; resolve them, then call git_sync continue again.");
        foreach (var batch in PathspecBatches(conflicted)) await RequireAsync(root, ["add", "--", .. batch], token: token);
        return null;
    }

    // Literal pathspecs in groups that fit one git run beside a few other arguments (GitRunRequest's bounds).
    private static IEnumerable<IReadOnlyList<string>> PathspecBatches(IEnumerable<string> paths)
    {
        const int maximumPaths = GitRunRequest.MaximumArguments - 16;
        const int maximumCharacters = GitRunRequest.MaximumArgumentCharacters - 1024;
        var batch = new List<string>();
        var characters = 0;
        foreach (var path in paths)
        {
            var pathspec = ":(literal)" + path;
            if (batch.Count > 0 && (batch.Count == maximumPaths || characters + pathspec.Length > maximumCharacters))
            {
                yield return batch;
                batch = [];
                characters = 0;
            }
            batch.Add(pathspec);
            characters += pathspec.Length;
        }
        if (batch.Count > 0) yield return batch;
    }

    // Squash merges of isolated subagent branches (CodingService.SquashAsync) -------------------------

    /// <summary>
    /// Applies <paramref name="squash"/>'s change against its first parent (the member's last merged state) to the
    /// worktree and the agent's index without committing: a three-way merge whose base is that parent, so a branch merged
    /// before brings only what changed since. Conflicts stay in the index and the files (with markers) for
    /// <c>git_sync continue</c>; the outcome is <c>completed</c> (applied cleanly) or <c>conflicts</c>.
    /// </summary>
    internal async Task<GitSyncOutcome> ApplySquashAsync(ExecRootDescriptor root, string squash,
        IReadOnlyDictionary<string, string> identity, CancellationToken token)
    {
        var result = await RunAsync(root, ["cherry-pick", "--no-commit", "-m", "1", squash], identity, token: token,
            timeout: MaintenanceTimeout);
        if (result.Status == "succeeded") return new("completed", [], null);
        var conflicts = await ConflictedPathsAsync(root, token);
        if (conflicts.Count == 0) throw Failure("apply the squash merge", result);
        return new("conflicts", conflicts,
            "Resolve the conflicts in these files (remove every conflict marker), then call git_sync continue; or git_sync abort.");
    }

    /// <summary>Undoes an applied or conflicted squash merge: index and changed files back to HEAD (<c>reset --merge</c>).</summary>
    internal Task AbortSquashAsync(ExecRootDescriptor root, CancellationToken token) =>
        RequireAsync(root, ["reset", "--quiet", "--merge"], token: token, timeout: MaintenanceTimeout);

    /// <summary>
    /// The tree that merging <paramref name="theirs"/> into <paramref name="ours"/> on <paramref name="mergeBase"/> would
    /// produce (conflicted files with their markers) and whether it merges cleanly. Its objects stay unreferenced.
    /// </summary>
    internal async Task<(string Tree, bool Clean)> MergePreviewAsync(ExecRootDescriptor root, string mergeBase, string ours, string theirs,
        CancellationToken token)
    {
        var result = await RunAsync(root, ["merge-tree", "--write-tree", "--no-messages", "--merge-base=" + mergeBase, ours, theirs],
            token: token, timeout: MaintenanceTimeout);
        var clean = result.Status == "succeeded";
        if (!clean && !(result.Status == "failed" && result.ExitCode == 1)) Require("merge-tree", result);
        var tree = Text(result).Split('\n', 2)[0];
        if (!IsSha(tree)) throw new GitOperationException("git merge-tree did not report a tree.");
        return (tree, clean);
    }

    /// <summary>Commits reachable from <paramref name="tip"/> but from none of <paramref name="excluded"/>.</summary>
    internal async Task<int> CountCommitsAsync(ExecRootDescriptor root, string tip, IReadOnlyList<string> excluded, CancellationToken token) =>
        int.Parse(await TextAsync(root, ["rev-list", "--count", tip, .. excluded.Select(commit => "^" + commit)], token: token),
            CultureInfo.InvariantCulture);

    internal async Task AbortSyncAsync(ExecRootDescriptor root, string serverAdministration, bool merge, CancellationToken token)
    {
        if (root.ProjectId is { } project) await RequireProjectTreeAsync(root.OwnerUserId, project, token);
        if (!SyncInProgress(serverAdministration, merge)) return;
        if (!merge) RemoveCherryPickHead(root, serverAdministration);
        await RequireAsync(root, merge ? ["merge", "--abort"] : ["rebase", "--abort"], token: token, timeout: MaintenanceTimeout);
    }

    internal static bool SyncInProgress(string serverAdministration, bool merge) => merge
        ? Path.Exists(Path.Combine(serverAdministration, "MERGE_HEAD"))
        : Path.Exists(Path.Combine(serverAdministration, "rebase-merge")) || Path.Exists(Path.Combine(serverAdministration, "rebase-apply"));

    private async Task<GitSyncOutcome> SyncOutcomeAsync(ExecRootDescriptor root, string serverAdministration, bool merge,
        GitRunResult result, CancellationToken token)
    {
        if (!SyncInProgress(serverAdministration, merge))
        {
            if (result.Status == "succeeded")
            {
                if (!merge) RemoveCherryPickHead(root, serverAdministration, completed: true);
                return new("completed", [], null);
            }
            throw Failure(merge ? "merge" : "rebase", result);
        }
        if (!merge) RemoveCherryPickHead(root, serverAdministration);
        var conflicts = await ConflictedPathsAsync(root, token);
        return new("conflicts", conflicts, conflicts.Count == 0
            ? TextBounds.BoundDiagnostic(Encoding.UTF8.GetString(result.Stderr).Trim(), 500)
            : "Resolve the conflicts in these files (remove every conflict marker), then call git_sync continue; or git_sync abort.");
    }

    // Maintenance ----------------------------------------------------------------------------------

    internal Task PackAsync(ExecRootDescriptor project, CancellationToken token) =>
        RequireAsync(project, ["gc", "--quiet", "--prune=2.weeks.ago"], token: token, timeout: MaintenanceTimeout);

    internal async Task<IReadOnlyList<string>> ListRefsAsync(ExecRootDescriptor root, string prefix, CancellationToken token)
    {
        var result = await RunAsync(root, ["for-each-ref", "--format=%(refname)", prefix], token: token);
        Require("list refs", result);
        if (result.StdoutTruncated) throw new GitOperationException("Too many refs to list in one pass.");
        return Encoding.UTF8.GetString(result.Stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Ignored directories (collapsed) whose last component is in <paramref name="names"/>.</summary>
    internal async Task<IReadOnlyList<string>> IgnoredDirectoriesAsync(ExecRootDescriptor root, IReadOnlySet<string> names,
        CancellationToken token)
    {
        var result = await RunAsync(root, ["ls-files", "-z", "--others", "--ignored", "--exclude-standard", "--directory"],
            Index, token: token, timeout: MaintenanceTimeout);
        Require("list ignored directories", result);
        return Encoding.UTF8.GetString(result.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.EndsWith('/') && names.Contains(path.TrimEnd('/').Split('/')[^1]))
            .Select(path => path.TrimEnd('/'))
            .ToArray();
    }

    /// <summary>Deletes only ignored content beneath these directories (<c>clean -ffdX</c>); tracked files stay.</summary>
    internal async Task CleanIgnoredAsync(ExecRootDescriptor root, IReadOnlyList<string> directories, CancellationToken token)
    {
        foreach (var batch in PathspecBatches(directories))
            await RequireAsync(root, ["clean", "-ffdX", "--quiet", "--", .. batch], token: token, timeout: MaintenanceTimeout);
    }

    // Identities -----------------------------------------------------------------------------------

    internal IReadOnlyDictionary<string, string> HarnessIdentity() => Identity(HarnessName, HarnessEmail);

    /// <summary>D1.6: author is the agent, committer is Harness.</summary>
    internal IReadOnlyDictionary<string, string> AgentIdentity(string agentName, Guid agentId) =>
        Identity(IdentityName(agentName), $"agent-{agentId:D}@harness.local");

    // The committer of every Harness-made commit is Harness.
    private IReadOnlyDictionary<string, string> Identity(string authorName, string authorEmail)
    {
        var date = Date();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_AUTHOR_NAME"] = authorName,
            ["GIT_AUTHOR_EMAIL"] = authorEmail,
            ["GIT_AUTHOR_DATE"] = date,
            ["GIT_COMMITTER_NAME"] = HarnessName,
            ["GIT_COMMITTER_EMAIL"] = HarnessEmail,
            ["GIT_COMMITTER_DATE"] = date
        };
    }

    // git rejects names made only of "crud" (this punctuation) and the runner rejects control characters.
    internal static string IdentityName(string name)
    {
        var cleaned = new string(name.Where(character => !char.IsControl(character) && character is not ('<' or '>' or '\n')).ToArray()).Trim();
        return cleaned.All(character => character is ' ' or '.' or ',' or ':' or ';' or '"' or '\'' or '\\') ? "Agent" : TextBounds.Truncate(cleaned, 100);
    }

    private string Date() => timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture);

    // Runner ---------------------------------------------------------------------------------------

    // Every Harness git operation on a project passes the storage gate first: a remote project
    // whose share is offline is refused before the execution container touches the tree.
    internal async Task<GitRunResult> RunAsync(ExecRootDescriptor root, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null, ReadOnlyMemory<byte> stdin = default,
        CancellationToken token = default, TimeSpan? timeout = null)
    {
        if (root.ProjectId is { } project) await RequireProjectTreeAsync(root.OwnerUserId, project, token);
        return await git.RunAsync(root, arguments, environment, stdin, timeout ?? OperationTimeout, token);
    }

    /// <summary>The storage gate for server-side access to a project's tree outside git (see <see cref="IProjectTreeGate"/>).</summary>
    internal Task RequireProjectTreeAsync(Guid ownerUserId, Guid projectId, CancellationToken token) =>
        projectTrees?.RequireTreeAvailableAsync(ownerUserId, projectId, token) ?? Task.CompletedTask;

    private async Task RequireAsync(ExecRootDescriptor root, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null, ReadOnlyMemory<byte> stdin = default,
        CancellationToken token = default, TimeSpan? timeout = null) =>
        Require(arguments[0], await RunAsync(root, arguments, environment, stdin, token, timeout));

    private async Task<string> TextAsync(ExecRootDescriptor root, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null, ReadOnlyMemory<byte> stdin = default,
        CancellationToken token = default)
    {
        var result = await RunAsync(root, arguments, environment, stdin, token);
        Require(arguments[0], result);
        if (result.StdoutTruncated) throw new GitOperationException($"git {arguments[0]} output exceeded its bound.");
        return Text(result);
    }

    private static string Text(GitRunResult result) => Encoding.UTF8.GetString(result.Stdout).Trim();

    private static void Require(string operation, GitRunResult result)
    {
        if (result.Status != "succeeded") throw Failure(operation, result);
    }

    private static GitOperationException Failure(string operation, GitRunResult result)
    {
        var detail = result.Error ?? Encoding.UTF8.GetString(result.Stderr).Trim();
        return new($"git {operation} {result.Status}{(result.ExitCode is { } code ? $" (exit {code})" : "")}: " +
                   TextBounds.BoundDiagnostic(detail.Length == 0 ? "no diagnostic output" : detail, 600));
    }

    private static (string Text, bool Truncated) Bound(byte[] output, int maximumBytes, bool alreadyTruncated)
    {
        var cut = CutLength(output, maximumBytes);
        return (Encoding.UTF8.GetString(output, 0, cut), alreadyTruncated || cut < output.Length);
    }

    // The longest prefix within the bound that ends at a line break (or, for one overlong line, at
    // a UTF-8 sequence boundary).
    private static int CutLength(byte[] output, int maximumBytes)
    {
        if (output.Length <= maximumBytes) return output.Length;
        var cut = maximumBytes;
        while (cut > 0 && output[cut - 1] != (byte)'\n') cut--;
        if (cut == 0) cut = maximumBytes;
        while (cut > 0 && (output[cut] & 0xc0) == 0x80) cut--;
        return cut;
    }

    [GeneratedRegex(@"(\d+) files? changed", RegexOptions.CultureInvariant)]
    private static partial Regex ShortStatFiles();

    [GeneratedRegex(@"(\d+) insertions?\(\+\)", RegexOptions.CultureInvariant)]
    private static partial Regex ShortStatInsertions();

    [GeneratedRegex(@"(\d+) deletions?\(-\)", RegexOptions.CultureInvariant)]
    private static partial Regex ShortStatDeletions();
}
