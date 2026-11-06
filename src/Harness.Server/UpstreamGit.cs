using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>A project's bare repository on the server's workspace mount, checked before every network run.</summary>
internal sealed record UpstreamRepository(Guid OwnerUserId, Guid ProjectId, string ProjectDirectory, string GitDirectory);

internal sealed record UpstreamFetchedRef(char Flag, string? OldCommit, string NewCommit, string LocalRef)
{
    internal bool Rejected => Flag == '!';
}

internal enum UpstreamPushOutcome { Created, FastForwarded, Forced, UpToDate, RejectedNonFastForward, RejectedStale, Rejected }

internal sealed record UpstreamPushResult(UpstreamPushOutcome Outcome, string Summary)
{
    internal bool Succeeded => Outcome is UpstreamPushOutcome.Created or UpstreamPushOutcome.FastForwarded
        or UpstreamPushOutcome.Forced or UpstreamPushOutcome.UpToDate;
}

/// <summary>
/// The only server-side git (PHASE2-DESIGN D1.1): credentialed fetch and push against
/// the configured GitHub repository, plus the credential-free ancestry check before a queued push
/// (<see cref="IsAncestorAsync"/>), on a project's bare repository with an explicit
/// <c>GIT_DIR</c>, never a worktree. Every other local git operation stays in the execution container.
/// <list type="bullet">
/// <item>The repository is opened component by component without following links, and a run is
/// refused while <c>objects/info/alternates</c> or <c>objects/info/http-alternates</c> exists.
/// The process also runs under Landlock (the managed sandbox) with only that repository writable
/// and nothing else of the workspace volume readable, so an alternates file planted after the
/// check by an agent of the project still cannot make git read another project's objects.</item>
/// <item>No system, global or user configuration, attributes or hooks; fsmonitor, auto-gc and
/// maintenance off; no prompts; redirects refused; the only transport is the configured host's
/// (HTTPS in production).</item>
/// <item>The token never appears in argv, the repository config or a file: it travels as a
/// URL-scoped <c>http.&lt;host&gt;.extraHeader</c> through <c>GIT_CONFIG_COUNT/KEY/VALUE</c> in
/// the git process's environment, which is built from scratch (no inherited variables).</item>
/// <item>Refspecs are explicit: fetch maps the upstream default branch to
/// <c>refs/remotes/upstream/&lt;default&gt;</c> (forced; it is a mirror) and fast-forwards the
/// local default branch only; push sends one commit to one branch under the project's prefix.</item>
/// <item>Output, time and cancellation are bounded by <see cref="GitRunner.RunPreparedAsync"/>.</item>
/// </list>
/// </summary>
internal sealed partial class UpstreamGitRunner(WorkspaceSettings workspaces, UpstreamEndpoints endpoints,
    IProjectTreeGate? projectTrees = null)
{
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan PushTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan AncestryTimeout = TimeSpan.FromMinutes(1);
    internal const string UpstreamRefPrefix = "refs/remotes/upstream/";
    private const int MaximumErrorExcerpt = 400;

    internal UpstreamEndpoints Endpoints { get; } = endpoints;

    /// <summary>
    /// <see cref="OpenRepository"/> behind the project storage gate: a remote project whose share
    /// is offline is refused (<c>storage_offline</c>) before anything reads its repository.
    /// </summary>
    internal async Task<UpstreamRepository> OpenRepositoryAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        if (projectTrees is not null)
            try { await projectTrees.RequireTreeAvailableAsync(ownerUserId, projectId, cancellationToken); }
            catch (ProjectStorageOfflineException offline)
            {
                throw new UpstreamException("storage_offline", offline.Message, cause: offline);
            }
        return OpenRepository(ownerUserId, projectId);
    }

    /// <summary>Opens the project's bare repository without following links and checks the alternates refusal.</summary>
    internal UpstreamRepository OpenRepository(Guid ownerUserId, Guid projectId)
    {
        if (projectId == Guid.Empty) throw new ArgumentException("A project ID is required.", nameof(projectId));
        var projectDirectory = Path.Combine(workspaces.OwnerRoot(ownerUserId), ExecutionRootLayout.ProjectsDirectory, projectId.ToString("D"));
        var gitDirectory = Path.Combine(projectDirectory, ExecutionRootLayout.RepositoryDirectory);
        try
        {
            using var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                ExecutionRootLayout.ProjectSegments(projectId));
            using var repository = project.OpenExistingDirectory(ExecutionRootLayout.RepositoryDirectory);
            using var objects = repository.OpenExistingDirectory("objects");
            using (repository.OpenExistingDirectory("refs")) { }
            using var info = objects.TryOpenExistingDirectory("info");
        }
        catch (Exception failure) when (failure is IOException or InvalidOperationException)
        {
            throw new UpstreamException("repository_unavailable",
                "The project's repository is missing or is not a plain directory layout; no network git was run.", cause: failure);
        }
        var information = Path.Combine(gitDirectory, "objects", "info");
        foreach (var name in new[] { "alternates", "http-alternates" })
        {
            var path = Path.Combine(information, name);
            if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null)
                throw new UpstreamException("repository_alternates",
                    $"The project's repository has objects/info/{name}, which Harness never creates. Remove it (it lets git read objects from another repository); no network git was run.");
        }
        return new(ownerUserId, projectId, projectDirectory, gitDirectory);
    }

    /// <summary>
    /// Fetches <paramref name="upstreamBranch"/> into <c>refs/remotes/upstream/&lt;branch&gt;</c> and
    /// fast-forwards <c>refs/heads/&lt;localBranch&gt;</c> (git refuses a non-fast-forward; the result reports it).
    /// With <paramref name="dryRun"/> git reports the same ref updates (including a refused
    /// non-fast-forward) without changing any ref.
    /// </summary>
    internal async Task<IReadOnlyList<UpstreamFetchedRef>> FetchDefaultBranchAsync(UpstreamRepository repository,
        GitHubRepository remote, string? token, string upstreamBranch, string localBranch, TimeSpan timeout,
        CancellationToken cancellationToken, bool dryRun = false)
    {
        if (!UpstreamRefNames.IsBranch(upstreamBranch) || !UpstreamRefNames.IsBranch(localBranch))
            throw new ArgumentException("Fetch branch names are invalid.");
        var arguments = new List<string> { "fetch" };
        if (dryRun) arguments.Add("--dry-run");
        arguments.AddRange([
            "--porcelain", "--verbose", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules",
            // --show-forced-updates is the ancestry check itself: without it git
            // assumes every non-forced update is a fast-forward and moves local main.
            "--no-auto-maintenance", "--show-forced-updates", Endpoints.GitUrl(remote),
            $"+refs/heads/{upstreamBranch}:{UpstreamRefPrefix}{upstreamBranch}",
            $"refs/heads/{upstreamBranch}:refs/heads/{localBranch}"
        ]);
        var result = await RunAsync(repository, token, timeout, arguments, cancellationToken);
        var refs = new List<UpstreamFetchedRef>();
        foreach (var line in Lines(result.Stdout))
        {
            var match = FetchLine().Match(line);
            if (!match.Success) throw Protocol("fetch");
            var old = match.Groups[2].Value;
            refs.Add(new(match.Groups[1].Value[0], old.All(c => c == '0') ? null : old, match.Groups[3].Value, match.Groups[4].Value));
        }
        // Exit 1 with a rejected line is the reported non-fast-forward; anything else failed.
        if (result.Status != "succeeded" && !(result.Status == "failed" && result.ExitCode == 1 && refs.Any(item => item.Rejected)))
            throw Failure(result, "fetch");
        if (refs.Count != 2 || refs.Any(item => item.LocalRef != $"{UpstreamRefPrefix}{upstreamBranch}"
                && item.LocalRef != $"refs/heads/{localBranch}"))
            throw Protocol("fetch");
        return refs;
    }

    /// <summary>
    /// Pushes <paramref name="commit"/> to <c>refs/heads/&lt;remoteBranch&gt;</c>. A non-null
    /// <paramref name="leaseExpected"/> pushes with <c>--force-with-lease=&lt;ref&gt;:&lt;expected&gt;</c>
    /// (empty: the branch must not exist); null is a plain fast-forward-only push.
    /// </summary>
    internal async Task<UpstreamPushResult> PushAsync(UpstreamRepository repository, GitHubRepository remote, string token,
        string commit, string remoteBranch, string? leaseExpected, CancellationToken cancellationToken)
    {
        if (!UpstreamRefNames.IsCommit(commit) || !UpstreamRefNames.IsBranch(remoteBranch)
            || leaseExpected is { Length: > 0 } && !UpstreamRefNames.IsCommit(leaseExpected))
            throw new ArgumentException("Push arguments are invalid.");
        var target = "refs/heads/" + remoteBranch;
        var arguments = new List<string> { "push", "--porcelain", "--no-verify", "--no-recurse-submodules" };
        if (leaseExpected is not null) arguments.Add($"--force-with-lease={target}:{leaseExpected}");
        arguments.AddRange([Endpoints.GitUrl(remote), $"{commit}:{target}"]);
        var result = await RunAsync(repository, token, PushTimeout, arguments, cancellationToken);
        UpstreamPushResult? parsed = null;
        foreach (var line in Lines(result.Stdout))
        {
            if (line.StartsWith("To ", StringComparison.Ordinal) || line == "Done") continue;
            var match = PushLine().Match(line);
            if (!match.Success || match.Groups[2].Value != commit || match.Groups[3].Value != target || parsed is not null)
                throw Protocol("push");
            var summary = Bounded(match.Groups[4].Value);
            parsed = new(match.Groups[1].Value[0] switch
            {
                '*' => UpstreamPushOutcome.Created,
                ' ' => UpstreamPushOutcome.FastForwarded,
                '+' => UpstreamPushOutcome.Forced,
                '=' => UpstreamPushOutcome.UpToDate,
                '!' when summary.Contains("non-fast-forward", StringComparison.Ordinal)
                    || summary.Contains("fetch first", StringComparison.Ordinal) => UpstreamPushOutcome.RejectedNonFastForward,
                '!' when summary.Contains("stale info", StringComparison.Ordinal) => UpstreamPushOutcome.RejectedStale,
                '!' => UpstreamPushOutcome.Rejected,
                _ => throw Protocol("push")
            }, summary);
        }
        if (parsed is null) throw Failure(result, "push");
        if (parsed.Succeeded != (result.Status == "succeeded")) throw Failure(result, "push");
        if (!parsed.Succeeded && parsed.Outcome == UpstreamPushOutcome.Rejected)
            throw new UpstreamException("push_rejected",
                $"GitHub rejected the push of {remoteBranch}: {parsed.Summary}. {Excerpt(result.Stderr)}".TrimEnd());
        return parsed;
    }

    /// <summary>
    /// Whether git confirms that <paramref name="ancestor"/> is <paramref name="descendant"/> or one
    /// of its ancestors in the project repository (local, no credential). False when it is not, and
    /// also when the repository no longer has either commit: callers then keep their previous
    /// behaviour.
    /// </summary>
    internal async Task<bool> IsAncestorAsync(UpstreamRepository repository, string ancestor, string descendant,
        CancellationToken cancellationToken)
    {
        if (!UpstreamRefNames.IsCommit(ancestor) || !UpstreamRefNames.IsCommit(descendant))
            throw new ArgumentException("Ancestry arguments must be full commit IDs.");
        var result = await RunAsync(repository, null, AncestryTimeout, ["merge-base", "--is-ancestor", ancestor, descendant],
            cancellationToken);
        return result.Status == "succeeded";
    }

    private async Task<GitRunResult> RunAsync(UpstreamRepository repository, string? token, TimeSpan timeout,
        IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        // Re-check immediately before every run (Landlock closes the remaining race).
        _ = OpenRepository(repository.OwnerUserId, repository.ProjectId);
        using var owner = new FileProcessOwner();
        // The owner keeps this Process for settlement after return (GitRunner contract).
        var process = new Process { EnableRaisingEvents = true };
        _ = owner.Prepare(process, trusted: false);
        process.StartInfo = StartInfo(repository, arguments, token);
        var result = await GitRunner.RunPreparedAsync(process, owner, null, (int)Math.Ceiling(timeout.TotalSeconds),
            useTrustedLauncher: false, cancellationToken);
        if (!result.ProcessSettlementConfirmed)
            throw new UpstreamException("git_unsettled",
                "The network git process did not settle; its effect on the repository is unknown. Nothing was retried.");
        if (result.Status == "cancelled") throw new OperationCanceledException(cancellationToken);
        return result;
    }

    /// <summary>
    /// The confined git start: the managed Landlock sandbox with the project directory as its root
    /// and only <c>repo.git</c> writable (nothing else of the workspace volume is reachable), the
    /// hardened argv and the from-scratch environment.
    /// </summary>
    internal ProcessStartInfo StartInfo(UpstreamRepository repository, IReadOnlyList<string> arguments, string? token)
    {
        var startInfo = ExecSandbox.BuildGitStartInfo(repository.ProjectDirectory, BuildArguments(arguments),
            new([new(repository.GitDirectory, ExecSandboxAccess.ReadWrite)], []), useTrustedLauncher: false);
        ApplyEnvironment(startInfo, repository, token);
        return startInfo;
    }

    /// <summary>Hardened global options before the subcommand.</summary>
    private List<string> BuildArguments(IReadOnlyList<string> arguments)
    {
        var built = new List<string>(GitRunner.HardenedConfiguration)
        {
            "-c", $"protocol.{Endpoints.GitProtocol}.allow=always",
            "-c", "credential.helper=", "-c", "http.followRedirects=false", "-c", "http.sslVerify=true",
            "-c", "submodule.recurse=false", "-c", "fetch.recurseSubmodules=false", "-c", "push.recurseSubmodules=no",
            "-c", "fetch.writeCommitGraph=false", "-c", "transfer.credentialsInUrl=die"
        };
        built.AddRange(arguments);
        return built;
    }

    /// <summary>
    /// The complete git environment: the git runner's isolated base (as in the execution container) (nothing inherited), the
    /// repository and the credential only as a URL-scoped header. No TZ: fetch and push print no
    /// dates, and the server image need not carry the execution time zone's zoneinfo.
    /// </summary>
    private void ApplyEnvironment(ProcessStartInfo startInfo, UpstreamRepository repository, string? token)
    {
        var environment = startInfo.Environment;
        GitRunner.ApplyIsolatedEnvironment(environment);
        environment["GIT_DIR"] = repository.GitDirectory;
        if (token is null) return;
        if (!UpstreamCredentialProtector.ValidToken(token)) throw new ArgumentException("The token is invalid.", nameof(token));
        environment["GIT_CONFIG_COUNT"] = "1";
        environment["GIT_CONFIG_KEY_0"] = Endpoints.ExtraHeaderKey;
        environment["GIT_CONFIG_VALUE_0"] = "Authorization: Basic "
            + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + token));
    }

    private static IEnumerable<string> Lines(byte[] output) =>
        Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static UpstreamException Protocol(string operation) =>
        new("git_protocol", $"git {operation} returned output Harness could not interpret; the result is unknown. Check the project's upstream state before retrying.");

    /// <summary>Maps a failed git run to an actionable error. Git never prints the header credential.</summary>
    private static UpstreamException Failure(GitRunResult result, string operation)
    {
        if (result.Status == "timed_out")
            return new("git_timed_out", $"git {operation} with GitHub did not finish in time and was stopped. Retry later.");
        var stderr = Encoding.UTF8.GetString(result.Stderr);
        // After a fatal error git exits without waiting for its remote helper; the runner then
        // stops the lingering helper and reports execution_failed. That is still git's failure.
        if (result.ExitCode == 125 || stderr.Contains("Harness exec sandbox", StringComparison.Ordinal)
            || result.Status == "execution_failed" && !stderr.Contains("fatal:", StringComparison.Ordinal))
            return new("sandbox_unavailable",
                $"Harness could not run confined network git: {Bounded(result.Error ?? stderr)}");
        bool Has(string text) => stderr.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("Authentication failed") || Has("error: 401") || Has("Invalid username or") || Has("could not read Username")
            || Has("could not read Password"))
            return new("credentials_rejected",
                "GitHub rejected the credentials (or the repository needs a token). Replace the token in the project's upstream settings.");
        if (Has("error: 403") || Has("Permission to") || Has("Write access to repository not granted"))
            return new("permission_missing",
                "The token is not allowed to do this. Use a fine-grained token for this repository with Contents: Read and write and Pull requests: Read and write.");
        if (Has("Repository not found") || Has("error: 404") || Has("fatal: repository '") && Has("' not found"))
            return new("repository_not_found", "GitHub did not find the repository, or the token cannot see it. Check the upstream URL and the token's repository access.");
        // With http.followRedirects=false a redirect is curl's "returned error: 30x"; never a
        // substring match on all of stderr, which quotes the URL (a repository named "redirector").
        if (RedirectStatus().IsMatch(stderr))
            return new("repository_moved", "GitHub redirected the repository (it was probably renamed or moved). Update the upstream URL.");
        if (Has("couldn't find remote ref"))
            return new("remote_ref_missing", "The branch does not exist on GitHub (an empty repository has no default branch yet).");
        if (Has("refusing to fetch into branch"))
            return new("default_branch_checked_out",
                "A worktree has the default branch checked out, so it cannot be fast-forwarded. Harness never checks out the default branch; switch that worktree back to its own branch.");
        // curl's TLS and connection failures arrive as "unable to access '<url>': ..." before the
        // transfer and as "RPC failed; curl ..." during it.
        if (Has("Could not resolve host") || Has("Failed to connect") || Has("Connection timed out") || Has("RPC failed")
            || Has("unable to access"))
            return new("network_unavailable", $"GitHub could not be reached: {Excerpt(result.Stderr)}");
        return new("git_failed", $"git {operation} failed (exit {result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}): {Excerpt(result.Stderr)}");
    }

    private static string Excerpt(byte[] stderr) => Bounded(string.Join(' ', Encoding.UTF8.GetString(stderr)
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => !line.StartsWith("hint:", StringComparison.Ordinal))));

    private static string Bounded(string text) => UpstreamException.Excerpt(text, MaximumErrorExcerpt);

    [GeneratedRegex("The requested URL returned error: 30[12378]\\b")]
    private static partial Regex RedirectStatus();

    [GeneratedRegex("^([ +\\-t*!=]) ([0-9a-f]{40}) ([0-9a-f]{40}) (refs/[^ ]+)$")]
    private static partial Regex FetchLine();

    [GeneratedRegex("^([ +\\-*!=])\t([^\t:]+):([^\t]+)\t(.*)$")]
    private static partial Regex PushLine();
}
