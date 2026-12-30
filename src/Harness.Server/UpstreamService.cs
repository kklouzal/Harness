using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

/// <summary>The settings a save requests. <see cref="Token"/> is set only with credential action <c>replace</c>.</summary>
internal sealed record UpstreamSettingsUpdate(
    long? ExpectedRevision,
    string Url,
    string? DefaultBranch,
    string? BranchPrefix,
    bool AutoUpdatePullRequests,
    int? FetchIntervalSeconds,
    string CredentialAction = "keep",
    string? Token = null)
{
    internal const int DefaultFetchIntervalSeconds = 900;

    // Exception/log interpolation must not reveal a posted credential.
    public override string ToString() => "UpstreamSettingsUpdate [credential redacted]";
}

internal sealed record UpstreamView(
    Guid ProjectId,
    bool Configured,
    string? Url,
    string? RepositoryOwner,
    string? RepositoryName,
    string? DefaultBranch,
    string? BranchPrefix,
    string DefaultBranchPrefix,
    bool AutoUpdatePullRequests,
    int? FetchIntervalSeconds,
    bool CredentialConfigured,
    bool CredentialUsable,
    DateTime? CredentialUpdatedAt,
    DateTime? CredentialExpiresAt,
    bool CredentialStorageAvailable,
    long? Revision,
    object? LastFetch);

internal enum UpstreamSyncStatus { UpToDate, FastForwarded, Diverged }

internal sealed record UpstreamSyncResult(UpstreamSyncStatus Status, string UpstreamCommit, string? LocalCommit, string Message);

internal sealed record UpstreamCloneResult(string DefaultBranch, string HeadCommit);

internal sealed record PullRequestView(
    Guid ConversationId,
    Guid ProjectId,
    string RemoteBranch,
    int? Number,
    string? Url,
    string? State,
    string? HeadCommit,
    string? MergeCommit,
    DateTime? MergedAt,
    DateTime? ClosedAt,
    string? PushedCommit,
    DateTime? PushedAt,
    DateTime? ForcedAt,
    string? PendingCommit,
    object? PushError,
    object? PollError,
    bool MergeSettled,
    PullRequestChecks? Checks);

/// <summary>
/// CI results of the pull request's head commit: <c>State</c> is <c>pending</c>, <c>success</c>,
/// <c>failure</c>, <c>neutral</c> (all completed without success or failure), <c>none</c> (nothing
/// reported) or <c>unavailable</c> (the token may read neither source); <c>Partial</c> when one of
/// the two sources (commit statuses, check runs) was refused.
/// </summary>
internal sealed record PullRequestChecks(string State, int Total, int Failed, bool Partial);

/// <summary>What one open request did, for the reply the user sees.</summary>
internal sealed record PullRequestOpenResult(PullRequestView PullRequest, bool Created, UpstreamPushOutcome Push);

/// <summary>
/// The pull-request route into main (GAP-REPORT §4.3/§4.5): Harness never merges and never commits
/// to the default branch. Opening a pull request pushes the conversation's branch as
/// <c>&lt;prefix&gt;&lt;slug&gt;</c> and opens (or adopts) a GitHub pull request against the
/// default branch; while it is open, turn commits are pushed automatically when the project allows
/// it; polling records merged and closed states (merged is read from the pull request, so squash
/// and rebase merges count); a merge fast-forwards local main and archives the branch through the
/// projects module. Network work for one project is serialized in-process (one server replica).
/// </summary>
internal sealed class UpstreamService(
    UpstreamStore store,
    IUpstreamProjectDirectory directory,
    UpstreamGitRunner git,
    GitHubClient github,
    UpstreamCredentialProtector protector,
    UpstreamWakeSignal wake,
    TimeProvider clock)
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);
    internal const int MaximumTurnSummaries = 30;
    internal const int MaximumSummaryLength = 200;
    internal const string SummaryStart = "<!-- harness:summary:start -->";
    internal const string SummaryEnd = "<!-- harness:summary:end -->";
    private const int MaximumLinkLength = 500;

    /// <summary>A checks source the token may not read is asked again after this long (or for a new head commit).</summary>
    internal static readonly TimeSpan ChecksRefusalRetry = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions ChecksJson = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();

    // Permanent push failures wait for the next turn commit instead of retrying.
    private static readonly HashSet<string> PermanentPushFailures = new(StringComparer.Ordinal)
    {
        "remote_branch_diverged", "remote_branch_changed", "credentials_rejected", "permission_missing",
        "repository_not_found", "repository_moved", "push_rejected", "credential_missing", "credential_unreadable",
        "credential_key_changed", "repository_alternates", "repository_unavailable", "invalid_settings"
    };

    // ---- Settings ----

    /// <summary>The project's upstream view, or null when the owner has no such project.</summary>
    internal async Task<UpstreamView?> GetAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        var project = await directory.FindProjectAsync(ownerUserId, projectId, cancellationToken);
        if (project is null) return null;
        return View(project, await store.GetAsync(ownerUserId, projectId, cancellationToken));
    }

    internal async Task<UpstreamView> ConfigureAsync(Guid ownerUserId, Guid projectId, UpstreamSettingsUpdate update,
        CancellationToken cancellationToken)
    {
        var project = await RequireProjectAsync(ownerUserId, projectId, cancellationToken);
        if (!GitHubRepository.TryParse(update.Url, out var repository, out var urlError))
            throw new UpstreamException("invalid_settings", urlError!);
        if (update.DefaultBranch is not null && !UpstreamRefNames.IsBranch(update.DefaultBranch))
            throw new UpstreamException("invalid_settings", "The default branch must be a valid branch name.");
        var prefix = update.BranchPrefix ?? UpstreamRefNames.DefaultPrefix(projectId, project.Name);
        if (!UpstreamRefNames.IsPrefix(prefix))
            throw new UpstreamException("invalid_settings",
                "The branch prefix must be branch-name components ending with '/', for example 'harness/my-project/'.");
        if (update.FetchIntervalSeconds is < 60 or > 86400)
            throw new UpstreamException("invalid_settings", "The fetch interval must be from 60 to 86400 seconds, or null for manual sync only.");
        if (update.CredentialAction is not ("keep" or "replace" or "remove")
            || update.CredentialAction == "replace" && !UpstreamCredentialProtector.ValidToken(update.Token)
            || update.CredentialAction != "replace" && update.Token is not null)
            throw new UpstreamException("invalid_settings",
                "Choose a token action (keep, replace or remove). A replacement token must be printable ASCII without whitespace, up to 255 characters.");
        // A new token that could not be stored is refused before it is sent to GitHub.
        if (update.CredentialAction == "replace") protector.RequireAvailable();
        var current = await store.GetAsync(ownerUserId, projectId, cancellationToken);
        if (current?.Revision != update.ExpectedRevision)
            throw new UpstreamException("settings_conflict", "The upstream settings changed. Reload before saving; nothing was changed.");
        var repositoryChanged = current is null || !string.Equals(current.Repository.FullName, repository!.FullName,
            StringComparison.OrdinalIgnoreCase);
        string? token = update.CredentialAction switch
        {
            "replace" => update.Token,
            "remove" => null,
            _ => current?.CredentialCiphertext is { } stored ? protector.Unprotect(projectId, stored) : null
        };
        // Verify what will be used: a new token, a kept token against a new repository, or the
        // repository itself when no token is saved (public repositories can be fetched anonymously).
        GitHubRepositoryInfo info;
        try { info = await github.GetRepositoryAsync(repository!, token, cancellationToken); }
        catch (UpstreamException failure) when (failure.Code == "repository_not_found" && update.CredentialAction == "remove"
            && current?.CredentialCiphertext is not null)
        {
            // Anonymous requests do not see a private repository: say that, not "check the token's access".
            throw new UpstreamException("repository_not_found",
                $"Without a token GitHub does not show {repository!.FullName} (it is private, or it no longer exists), so this upstream cannot stay without one. Keep or replace the token, or use Remove upstream. Nothing was changed.");
        }
        if (token is not null)
        {
            if (info.CanPush == false)
                throw new UpstreamException("permission_missing",
                    $"The token's account cannot push to {info.Owner}/{info.Name}. Use a token of an account with write access.");
            await github.ProbePullRequestAccessAsync(repository!, token, cancellationToken);
        }
        if (info.Archived)
            throw new UpstreamException("repository_archived", $"{info.Owner}/{info.Name} is archived on GitHub; it cannot receive branches or pull requests.");
        var canonical = new GitHubRepository(info.Owner, info.Name);
        var defaultBranch = update.DefaultBranch ?? info.DefaultBranch;
        if (UpstreamRefNames.PrefixCovers(prefix, defaultBranch))
            throw new UpstreamException("invalid_settings",
                $"The branch prefix '{prefix}' would include the default branch '{defaultBranch}'. Harness only pushes its own branches; choose another prefix.");
        var credentialChanged = update.CredentialAction != "keep";
        var ciphertext = update.CredentialAction switch
        {
            "replace" => protector.Protect(projectId, token!),
            "remove" => null,
            _ => current?.CredentialCiphertext
        };
        if (current is not null && repositoryChanged && await store.HasOpenPullRequestsAsync(ownerUserId, projectId, cancellationToken))
            throw RepositoryChangeBlocked();
        // A new repository or default branch is fetched first, and the save waits for that check
        // under the project's network gate (no sync of the old settings moves main in between).
        using var entered = current is null || repositoryChanged
                            || !string.Equals(current.DefaultBranch, defaultBranch, StringComparison.Ordinal)
            ? await EnterAsync(projectId, cancellationToken)
            : null;
        if (entered is not null)
            await VerifyHistoryAsync(project, canonical, token, defaultBranch, defaultBranch == info.DefaultBranch, cancellationToken);
        var (status, saved) = await store.SaveAsync(ownerUserId, projectId, update.ExpectedRevision,
            new(canonical, defaultBranch, prefix, update.AutoUpdatePullRequests, update.FetchIntervalSeconds, ciphertext,
                credentialChanged, token is null ? null : info.TokenExpiresAt), cancellationToken);
        if (status == UpstreamSaveStatus.RepositoryChangeBlocked) throw RepositoryChangeBlocked();
        if (status != UpstreamSaveStatus.Saved)
            throw new UpstreamException("settings_conflict", "The upstream settings changed. Reload before saving; nothing was changed.");
        if (repositoryChanged || saved!.FetchIntervalSeconds is not null) wake.Signal();
        return View(project, saved);
    }

    private static UpstreamException RepositoryChangeBlocked() => new("repository_change_blocked",
        "This project has open pull requests on its current repository. Finish or close them, or remove the upstream, before changing the repository.");

    /// <summary>
    /// Harness never writes the upstream default branch, and local main only ever fast-forwards to
    /// it, so local main must already be the upstream default branch or one of its ancestors. A
    /// dry-run fetch (no ref moved) lets git make that ancestry decision. An empty repository has no
    /// default branch to mirror; a project created empty in Harness has only its own root commit,
    /// which a repository contains only when that history was pushed to it outside Harness.
    /// </summary>
    private async Task VerifyHistoryAsync(UpstreamProjectRecord project, GitHubRepository repository, string? token,
        string defaultBranch, bool repositoryDefault, CancellationToken cancellationToken)
    {
        IReadOnlyList<UpstreamFetchedRef> refs;
        try
        {
            refs = await git.FetchDefaultBranchAsync(await git.OpenRepositoryAsync(project.OwnerUserId, project.ProjectId, cancellationToken), repository,
                token, defaultBranch, project.LocalDefaultBranch, UpstreamGitRunner.FetchTimeout, cancellationToken, dryRun: true);
        }
        catch (UpstreamException failure) when (failure.Code == "remote_ref_missing" && !repositoryDefault)
        {
            throw new UpstreamException("remote_ref_missing",
                $"{repository.FullName} has no branch {defaultBranch}. Choose an existing branch as the default branch; nothing was saved.");
        }
        catch (UpstreamException failure) when (failure.Code == "remote_ref_missing")
        {
            throw new UpstreamException("repository_empty",
                $"{repository.FullName} has no commits on {defaultBranch}. Harness never writes the upstream default branch, so an " +
                "empty repository cannot become this project's upstream: push the project's history to that branch outside Harness first, " +
                "or create a new project by cloning a repository that has commits.");
        }
        var main = refs.Single(item => item.LocalRef == "refs/heads/" + project.LocalDefaultBranch);
        if (main.Rejected)
            throw new UpstreamException("upstream_history_mismatch",
                $"Local {project.LocalDefaultBranch} ({Short(main.OldCommit)}) is not contained in {repository.FullName} {defaultBranch} " +
                $"({Short(main.NewCommit)}). Harness never writes the upstream default branch, so this project cannot be connected to it: " +
                "create the project by cloning the repository from GitHub instead, or make the repository's default branch contain this " +
                "project's main outside Harness first. A project created empty in Harness has only its own root commit, which no other " +
                "repository contains. Nothing was saved.");
    }

    internal async Task<bool?> RemoveAsync(Guid ownerUserId, Guid projectId, long? expectedRevision, CancellationToken cancellationToken)
    {
        _ = await RequireProjectAsync(ownerUserId, projectId, cancellationToken);
        // Waits for an in-flight push, poll or fetch of this project to finish first.
        using var entered = await EnterAsync(projectId, cancellationToken);
        return await store.DeleteAsync(ownerUserId, projectId, expectedRevision, cancellationToken);
    }

    // ---- Sync and clone ----

    /// <summary>
    /// Fetches the upstream default branch and fast-forwards local main. A local main that is not
    /// an ancestor of upstream cannot happen by design (nothing commits to it), so it is reported as
    /// an invariant violation and left untouched.
    /// </summary>
    internal async Task<UpstreamSyncResult> SyncFromUpstreamAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        var project = await RequireProjectAsync(ownerUserId, projectId, cancellationToken);
        using var entered = await EnterAsync(projectId, cancellationToken);
        return await SyncCoreAsync(project, await RequireUpstreamAsync(ownerUserId, projectId, cancellationToken), null,
            cancellationToken);
    }

    /// <summary>
    /// Clone-from-GitHub for project creation: the projects module has created the project row and
    /// initialized its empty bare repository through the execution container (<c>init --bare</c>). This verifies
    /// the repository (and token), fetches the default branch into local main, and saves the
    /// upstream (the project starts with it configured). The caller then points <c>HEAD</c> at
    /// <c>refs/heads/&lt;DefaultBranch&gt;</c> and records that branch and commit as the project's main.
    /// An empty GitHub repository is refused: there is no default branch to mirror yet.
    /// </summary>
    internal async Task<UpstreamCloneResult> CloneProjectAsync(Guid ownerUserId, Guid projectId, string url, string? token,
        CancellationToken cancellationToken)
    {
        var project = await RequireProjectAsync(ownerUserId, projectId, cancellationToken);
        if (!GitHubRepository.TryParse(url, out var repository, out var urlError))
            throw new UpstreamException("invalid_settings", urlError!);
        if (token is not null && !UpstreamCredentialProtector.ValidToken(token))
            throw new UpstreamException("invalid_settings", "The token must be printable ASCII without whitespace, up to 255 characters.");
        if (token is not null) protector.RequireAvailable();
        if (await store.GetAsync(ownerUserId, projectId, cancellationToken) is not null)
            throw new UpstreamException("settings_conflict", "This project already has an upstream.");
        var info = await github.GetRepositoryAsync(repository!, token, cancellationToken);
        if (token is not null) await github.ProbePullRequestAccessAsync(repository!, token, cancellationToken);
        // The project's default branch takes the repository's: refused here, before the fetch (which may take minutes).
        if (!CodingSchema.IsValidDefaultBranch(info.DefaultBranch))
            throw new UpstreamException("invalid_settings",
                $"The repository's default branch '{TextBounds.BoundDiagnostic(info.DefaultBranch, 100)}' cannot be a project's default branch: Harness needs {CodingSchema.DefaultBranchRule}. Nothing was cloned.");
        var canonical = new GitHubRepository(info.Owner, info.Name);
        var prefix = UpstreamRefNames.DefaultPrefix(projectId, project.Name);
        if (UpstreamRefNames.PrefixCovers(prefix, info.DefaultBranch))
            throw new UpstreamException("invalid_settings", $"The default branch '{info.DefaultBranch}' collides with the branch prefix '{prefix}'.");
        var ciphertext = token is null ? null : protector.Protect(projectId, token);
        using var entered = await EnterAsync(projectId, cancellationToken);
        var repositoryPath = await git.OpenRepositoryAsync(ownerUserId, projectId, cancellationToken);
        IReadOnlyList<UpstreamFetchedRef> refs;
        try
        {
            refs = await git.FetchDefaultBranchAsync(repositoryPath, canonical, token, info.DefaultBranch, info.DefaultBranch,
                UpstreamGitRunner.CloneTimeout, cancellationToken);
        }
        catch (UpstreamException failure) when (failure.Code == "remote_ref_missing")
        {
            throw new UpstreamException("repository_empty",
                $"{canonical.FullName} has no commits on {info.DefaultBranch}. Push an initial commit on GitHub, then create the project.");
        }
        var main = refs.Single(item => item.LocalRef == "refs/heads/" + info.DefaultBranch);
        if (main.Rejected)
            throw new UpstreamException("repository_not_empty", "The project's repository already has a default branch; clone needs an empty repository.");
        var (status, _) = await store.SaveAsync(ownerUserId, projectId, null,
            new(canonical, info.DefaultBranch, prefix, true, UpstreamSettingsUpdate.DefaultFetchIntervalSeconds, ciphertext,
                ciphertext is not null, token is null ? null : info.TokenExpiresAt), cancellationToken);
        if (status != UpstreamSaveStatus.Saved)
            throw new UpstreamException("settings_conflict", "This project already has an upstream.");
        await store.RecordFetchAsync(ownerUserId, projectId, "fast_forwarded", null, main.NewCommit, main.NewCommit, null, cancellationToken);
        return new(info.DefaultBranch, main.NewCommit);
    }

    private async Task<UpstreamSyncResult> SyncCoreAsync(UpstreamProjectRecord project, UpstreamSettings upstream,
        Guid? leaseId, CancellationToken cancellationToken)
    {
        try
        {
            var token = OptionalToken(upstream);
            var refs = await git.FetchDefaultBranchAsync(await git.OpenRepositoryAsync(project.OwnerUserId, project.ProjectId, cancellationToken), upstream.Repository, token,
                upstream.DefaultBranch, project.LocalDefaultBranch, UpstreamGitRunner.FetchTimeout, cancellationToken);
            var mirror = refs.Single(item => item.LocalRef.StartsWith(UpstreamGitRunner.UpstreamRefPrefix, StringComparison.Ordinal));
            var main = refs.Single(item => item.LocalRef == "refs/heads/" + project.LocalDefaultBranch);
            if (main.Rejected)
            {
                var message = $"Invariant violation: local {project.LocalDefaultBranch} ({Short(main.OldCommit)}) has commits that are not on " +
                    $"{upstream.Repository.FullName} {upstream.DefaultBranch} ({Short(mirror.NewCommit)}). Harness never commits to the default " +
                    "branch, so something outside Harness changed it; it was left untouched. Inspect the project repository.";
                await store.RecordFetchAsync(project.OwnerUserId, project.ProjectId, "diverged", message, mirror.NewCommit, main.OldCommit, leaseId, cancellationToken);
                return new(UpstreamSyncStatus.Diverged, mirror.NewCommit, main.OldCommit, message);
            }
            var forwarded = main.Flag != '=';
            if (forwarded) await directory.DefaultBranchUpdatedAsync(project.OwnerUserId, project.ProjectId, main.NewCommit, cancellationToken);
            await store.RecordFetchAsync(project.OwnerUserId, project.ProjectId, forwarded ? "fast_forwarded" : "up_to_date", null, mirror.NewCommit,
                main.NewCommit, leaseId, cancellationToken);
            return new(forwarded ? UpstreamSyncStatus.FastForwarded : UpstreamSyncStatus.UpToDate, mirror.NewCommit, main.NewCommit,
                forwarded
                    ? $"Fast-forwarded {project.LocalDefaultBranch} to {Short(main.NewCommit)} from {upstream.Repository.FullName}."
                    : $"{project.LocalDefaultBranch} is up to date with {upstream.Repository.FullName}.");
        }
        catch (UpstreamException failure)
        {
            // A failed fetch (scheduled or interactive) is retried after the failure backoff or at
            // the rate-limit reset, not after the normal interval.
            await store.RecordFetchAsync(project.OwnerUserId, project.ProjectId, "failed", $"{failure.Code}: {failure.Message}", null, null, leaseId,
                CancellationToken.None, failure.RetryAt ?? clock.GetUtcNow().Add(FailureBackoff));
            throw;
        }
    }

    // ---- Pull requests ----

    /// <summary>Number, state and link of each pull request of a project's conversations (the rows of the Projects section).</summary>
    internal Task<IReadOnlyDictionary<Guid, (int Number, string State, string Url)>> ListPullRequestSummariesAsync(Guid ownerUserId,
        Guid projectId, CancellationToken cancellationToken) =>
        store.ListPullRequestSummariesAsync(ownerUserId, projectId, cancellationToken);

    internal async Task<PullRequestView?> GetPullRequestAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        await store.GetPullRequestAsync(ownerUserId, conversationId, cancellationToken) is { } record ? View(record) : null;

    /// <summary>
    /// Pushes the conversation's branch and opens its pull request, or adopts the open pull request
    /// that already exists for that head (idempotent: repeating it only pushes new turn commits).
    /// </summary>
    /// <param name="conversationUrl">Optional absolute link back to the conversation for the pull request body.</param>
    internal async Task<PullRequestOpenResult> OpenPullRequestAsync(Guid ownerUserId, Guid conversationId, string? conversationUrl,
        CancellationToken cancellationToken)
    {
        if (conversationUrl is not null && !ValidLink(conversationUrl))
            throw new UpstreamException("invalid_request", "conversationUrl must be an absolute http(s) URL without credentials, up to 500 characters.");
        // This read may start the owner's Pod: not while the project's network lane is held.
        var branch = await ReadBranchAsync();
        var project = await RequireProjectAsync(ownerUserId, branch.ProjectId, cancellationToken);
        using var entered = await EnterAsync(branch.ProjectId, cancellationToken);
        var upstream = await RequireUpstreamAsync(ownerUserId, branch.ProjectId, cancellationToken);
        var token = RequireToken(upstream);
        var remoteBranch = upstream.BranchPrefix + branch.BranchSlug;
        if (!UpstreamRefNames.IsBranch(remoteBranch) || UpstreamRefNames.PrefixCovers(upstream.BranchPrefix, upstream.DefaultBranch))
            throw new UpstreamException("invalid_settings", "The project's branch prefix cannot hold this conversation's branch.");
        var record = await store.EnsurePullRequestAsync(ownerUserId, branch.ProjectId, conversationId, remoteBranch, cancellationToken);
        if (record.State == "merged") throw Merged(record.Number);
        GitHubPullRequest? pull = null;
        if (record is { State: "open", Number: { } number })
        {
            // Read first: a pull request merged since the last poll must not receive new pushes
            // or be replaced by a second one.
            var read = await github.GetPullRequestAsync(upstream.Repository, token, number, null, cancellationToken);
            if (read.PullRequest is { Merged: true } merged)
            {
                await store.RecordPullRequestAsync(ownerUserId, conversationId, merged, null, null, clock.GetUtcNow(), cancellationToken);
                wake.Signal();
                throw Merged(merged.Number);
            }
            if (read.PullRequest is { State: "open" } current && current.HeadRef == record.RemoteBranch) pull = current;
        }
        // Read again under the lane: a turn may have moved the branch while this waited for it. Whatever was queued when
        // the record was read is older than this tip, so it is dropped once the tip is pushed (the worker would otherwise
        // push a queued rewrite back over it).
        branch = await ReadBranchAsync();
        var push = await PushAsync(project, upstream, token, record, branch.TipCommit, rewritten: false, cancellationToken);
        if (record.PendingCommit is { } superseded)
            await store.ClearPendingPushAsync(ownerUserId, conversationId, superseded, CancellationToken.None);
        var link = conversationUrl ?? record.LinkUrl;
        var created = false;
        if (pull is null)
        {
            pull = (await github.ListPullRequestsForHeadAsync(upstream.Repository, token, record.RemoteBranch, "open", cancellationToken))
                .FirstOrDefault();
            if (pull is null)
            {
                try
                {
                    pull = await github.CreatePullRequestAsync(upstream.Repository, token, record.RemoteBranch, upstream.DefaultBranch,
                        Title(branch), Body(branch, link, null), cancellationToken);
                    created = true;
                }
                catch (UpstreamException failure) when (failure.Code == "pull_request_exists")
                {
                    // Created concurrently (or listed late by GitHub): adopt it.
                    pull = (await github.ListPullRequestsForHeadAsync(upstream.Repository, token, record.RemoteBranch, "open",
                        cancellationToken)).FirstOrDefault();
                    if (pull is null) throw;
                }
            }
        }
        if (!created) pull = await RefreshBodyAsync(upstream, token, pull, branch, link, cancellationToken);
        await store.RecordPullRequestAsync(ownerUserId, conversationId, pull, null, conversationUrl, NextPoll(pull), cancellationToken);
        var saved = await store.GetPullRequestAsync(ownerUserId, conversationId, cancellationToken)
            ?? throw new InvalidOperationException("The pull request record disappeared while it was being written.");
        return new(View(saved), created, push.Outcome);

        async Task<UpstreamBranchRecord> ReadBranchAsync()
        {
            UpstreamBranchRecord? found;
            // The tip is read from the repository: an offline share is reported as the upstream routes report it.
            try { found = await directory.FindConversationBranchAsync(ownerUserId, conversationId, cancellationToken); }
            catch (ProjectStorageOfflineException offline) { throw new UpstreamException("storage_offline", offline.Message, cause: offline); }
            if (found is null)
                throw new UpstreamException("not_coding_conversation", "This conversation is not a coding conversation, so it has no branch to propose.");
            ValidateBranch(found);
            return found;
        }
    }

    /// <summary>
    /// The projects module calls this after each turn commit (and after a rewind or sync that moved
    /// the branch, with <paramref name="rewritten"/>). It only queues: the worker pushes durably and
    /// off the run's settlement path, and only while the branch has an open pull request and the
    /// project's auto-update setting is on. The lease for a rewrite is the commit Harness last
    /// pushed (not the caller's previous tip), which is exactly what GitHub must still hold.
    /// </summary>
    internal async Task<UpstreamQueueStatus> UpdateAfterTurnCommitAsync(Guid ownerUserId, Guid projectId, Guid conversationId,
        string newTip, bool rewritten, CancellationToken cancellationToken)
    {
        if (!UpstreamRefNames.IsCommit(newTip)) throw new ArgumentException("The new tip must be a full commit ID.", nameof(newTip));
        var status = await store.QueuePushAsync(ownerUserId, projectId, conversationId, newTip, rewritten, cancellationToken);
        if (status == UpstreamQueueStatus.Queued) wake.Signal();
        return status;
    }

    /// <summary>
    /// Pushes <paramref name="tip"/> to the conversation's remote branch. A plain (fast-forward)
    /// push unless the branch was rewritten; a rewrite, or a non-fast-forward rejection while GitHub
    /// still holds exactly the commit Harness last pushed, is pushed with
    /// <c>--force-with-lease</c> on that commit and recorded as forced. Anything else on GitHub
    /// (another push, GitHub's "Update branch") is never overwritten.
    /// </summary>
    private async Task<UpstreamPushResult> PushAsync(UpstreamProjectRecord project, UpstreamSettings upstream, string token,
        UpstreamPullRequestRecord record, string tip, bool rewritten, CancellationToken cancellationToken)
    {
        // A record keeps the branch name it was first pushed under, also after a prefix change.
        // Harness never writes the default branch, so settings that later made that name the
        // default branch refuse the push (never a plain or force-with-lease push to it).
        if (string.Equals(record.RemoteBranch, upstream.DefaultBranch, StringComparison.Ordinal))
            throw new UpstreamException("invalid_settings",
                $"This conversation's branch {record.RemoteBranch} is now the upstream's default branch, which Harness never pushes. Change the default branch setting back.");
        var repository = await git.OpenRepositoryAsync(project.OwnerUserId, project.ProjectId, cancellationToken);
        var recorded = record.PushedCommit;
        var result = await git.PushAsync(repository, upstream.Repository, token, tip, record.RemoteBranch,
            rewritten && recorded is not null ? recorded : null, cancellationToken);
        if (result.Outcome == UpstreamPushOutcome.RejectedNonFastForward && recorded is not null && !rewritten)
            result = await git.PushAsync(repository, upstream.Repository, token, tip, record.RemoteBranch, recorded, cancellationToken);
        if (result.Succeeded)
        {
            // The push landed: record it whatever the caller does, or a later rewrite would lease a
            // stale commit and be refused for good (remote_branch_changed).
            await store.RecordPushAsync(record.OwnerUserId, record.ConversationId, tip, result.Outcome == UpstreamPushOutcome.Forced, CancellationToken.None);
            return result;
        }
        throw result.Outcome == UpstreamPushOutcome.RejectedStale || recorded is not null
            ? new UpstreamException("remote_branch_changed",
                $"{record.RemoteBranch} on GitHub changed since Harness last pushed it (another push, or GitHub's 'Update branch'). " +
                "Harness does not overwrite changes it did not make; bring them into the conversation or delete the branch on GitHub, then retry.")
            : new UpstreamException("remote_branch_diverged",
                $"{record.RemoteBranch} already exists on GitHub with commits this conversation does not have, and Harness never pushed it. " +
                "Delete or rename that branch on GitHub, or change the project's branch prefix, then retry.");
    }

    private async Task<GitHubPullRequest> RefreshBodyAsync(UpstreamSettings upstream, string token, GitHubPullRequest pull,
        UpstreamBranchRecord branch, string? link, CancellationToken cancellationToken)
    {
        // Only the Harness-owned region is replaced; text a reviewer wrote around it stays.
        if (pull.Body is not { } body) return pull;
        var updated = Body(branch, link, body);
        return updated == body ? pull : await github.UpdatePullRequestBodyAsync(upstream.Repository, token, pull.Number, updated, cancellationToken);
    }

    // ---- Worker ----

    /// <summary>One worker pass: due pushes, polls and merge settlements, then due fetches. Returns the rows handled.</summary>
    internal async Task<int> RunDueWorkAsync(int limit, CancellationToken cancellationToken)
    {
        var handled = 0;
        var failures = new List<Exception>();
        var pulls = await store.ClaimPullRequestsAsync(limit, cancellationToken);
        try
        {
            foreach (var lease in pulls)
            {
                try { await ProcessPullRequestAsync(lease, cancellationToken); }
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                { failures.Add(failure); }
                handled++;
            }
        }
        finally
        {
            // Every claimed lease is released, also those a shutdown left unprocessed.
            foreach (var lease in pulls) await store.ReleasePullRequestAsync(lease, CancellationToken.None);
        }
        var fetches = await store.ClaimFetchesAsync(limit, cancellationToken);
        var next = 0;
        try
        {
            for (; next < fetches.Count; next++)
                handled += await FetchAsync(fetches[next]);
        }
        finally
        {
            // A shutdown leaves the rest (and the one in progress) unprocessed: released due now, not held for the lease's lifetime.
            foreach (var lease in fetches.Skip(next)) await store.ReleaseFetchAsync(lease, clock.GetUtcNow(), CancellationToken.None);
        }
        if (failures.Count > 0) throw new AggregateException("Upstream work failed for some rows; they are retried later.", failures);
        return handled;

        async Task<int> FetchAsync(UpstreamLease lease)
        {
            try
            {
                var project = await directory.FindProjectAsync(lease.OwnerUserId, lease.ProjectId, cancellationToken);
                using var entered = await EnterAsync(lease.ProjectId, cancellationToken);
                // Under the gate, as everywhere: a save that held it may have changed the repository, and a fetch from the
                // previous one would move local main to a history the new one does not have.
                if (project is not null
                    && await store.GetAsync(lease.OwnerUserId, lease.ProjectId, cancellationToken) is { } upstream)
                    await SyncCoreAsync(project, upstream, lease.LeaseId, cancellationToken);
                else await store.ReleaseFetchAsync(lease, clock.GetUtcNow().Add(FailureBackoff), CancellationToken.None);
            }
            catch (UpstreamException failure)
            {
                // SyncCoreAsync recorded a fetch failure with its retry time (which released the
                // lease, so this is then a no-op); a failure before the fetch releases it here.
                await store.ReleaseFetchAsync(lease, failure.RetryAt ?? clock.GetUtcNow().Add(FailureBackoff), CancellationToken.None);
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(failure);
                await store.ReleaseFetchAsync(lease, clock.GetUtcNow().Add(FailureBackoff), CancellationToken.None);
            }
            return 1;
        }
    }

    private async Task ProcessPullRequestAsync(UpstreamLease lease, CancellationToken cancellationToken)
    {
        using var entered = await EnterAsync(lease.ProjectId, cancellationToken);
        // Re-read under the gate: an interactive open may have changed the row since the claim.
        var record = await store.GetPullRequestAsync(lease.OwnerUserId, lease.Key, cancellationToken);
        if (record is null) return;
        var now = clock.GetUtcNow();
        var project = await directory.FindProjectAsync(lease.OwnerUserId, lease.ProjectId, cancellationToken);
        var upstream = await store.GetAsync(lease.OwnerUserId, lease.ProjectId, cancellationToken);
        if (project is null || upstream is null) return;
        if (record is { State: "merged", MergeSettledAt: null })
        {
            await SettleMergeAsync(project, upstream, record, cancellationToken);
            return;
        }
        var pushDue = record is { State: "open", PendingCommit: not null } && record.NextPushAt <= now.UtcDateTime;
        string token;
        try { token = RequireToken(upstream); }
        catch (UpstreamException failure)
        {
            // A due push fails too, or its past-due time would claim this row first on every pass.
            if (pushDue) await RecordPushFailureAsync(record, failure, now, cancellationToken);
            await RecordWorkFailureAsync(record, failure, now, cancellationToken);
            return;
        }
        if (pushDue && record.PendingCommit is { } pending)
        {
            GitHubPullRequest? pull = null;
            var pushed = false;
            try
            {
                if (record.Number is { } number)
                {
                    // Read first, as the interactive open does: a pull request merged or closed since
                    // the last poll receives no further push (that could recreate a deleted head branch).
                    pull = (await github.GetPullRequestAsync(upstream.Repository, token, number, null, cancellationToken)).PullRequest;
                    if (pull is not null && pull is not { State: "open", Merged: false })
                    {
                        await store.RecordPullRequestAsync(record.OwnerUserId, record.ConversationId, pull, null, null, NextPoll(pull), cancellationToken);
                        if (pull.Merged && await store.GetPullRequestAsync(lease.OwnerUserId, lease.Key, cancellationToken) is { } mergedRecord)
                            await SettleMergeAsync(project, upstream, mergedRecord, cancellationToken);
                        return;
                    }
                }
                // An interactive push may already have landed a descendant of the queued commit (or
                // the commit itself): pushing it now would move the remote branch back (a rejected
                // fast-forward is retried with a lease on what Harness last pushed). A rewrite moves it back on
                // purpose: a rewind's tip is an ancestor of what was pushed.
                if (record is { PushedCommit: { } landed, PendingRewritten: false } && landed != pending
                    && await git.IsAncestorAsync(await git.OpenRepositoryAsync(project.OwnerUserId, project.ProjectId, cancellationToken), pending, landed,
                        cancellationToken))
                    await store.ClearPendingPushAsync(record.OwnerUserId, record.ConversationId, pending, cancellationToken);
                else
                {
                    await PushAsync(project, upstream, token, record, pending, record.PendingRewritten, cancellationToken);
                    pushed = true;
                }
            }
            catch (UpstreamException failure)
            {
                await RecordPushFailureAsync(record, failure, now, cancellationToken);
            }
            // The push landed: a failed summary refresh is a poll error, not a push error.
            if (pushed && pull is not null)
                try
                {
                    // The tip is the commit just pushed: the body needs no repository read, so the worker never starts the Pod.
                    if (await directory.FindConversationBranchAsync(lease.OwnerUserId, record.ConversationId, cancellationToken, pending) is { } branch)
                        pull = await RefreshBodyAsync(upstream, token, pull, branch, record.LinkUrl, cancellationToken);
                    await store.RecordPullRequestAsync(record.OwnerUserId, record.ConversationId, pull, null, null, NextPoll(pull), cancellationToken);
                }
                catch (UpstreamException failure)
                {
                    await RecordWorkFailureAsync(record, failure, clock.GetUtcNow(), cancellationToken);
                }
            record = await store.GetPullRequestAsync(lease.OwnerUserId, lease.Key, cancellationToken) ?? record;
        }
        if (record is { State: "open", Number: { } prNumber } && record.NextPollAt <= clock.GetUtcNow().UtcDateTime)
        {
            try
            {
                var read = await github.GetPullRequestAsync(upstream.Repository, token, prNumber, record.ETag, cancellationToken);
                if (read.NotModified)
                    await store.RecordPollAsync(record.OwnerUserId, record.ConversationId, null, null, clock.GetUtcNow().Add(PollInterval), cancellationToken);
                else
                {
                    var pull = read.PullRequest!;
                    await store.RecordPullRequestAsync(record.OwnerUserId, record.ConversationId, pull, read.ETag, null, NextPoll(pull), cancellationToken);
                    if (pull.Merged && await store.GetPullRequestAsync(lease.OwnerUserId, lease.Key, cancellationToken) is { } mergedRecord)
                        await SettleMergeAsync(project, upstream, mergedRecord, cancellationToken);
                }
                // CI results change without the pull request changing: read them on every poll (conditionally).
                if (await store.GetPullRequestAsync(lease.OwnerUserId, lease.Key, cancellationToken) is { State: "open" } polled)
                    await RefreshChecksAsync(upstream, token, polled, cancellationToken);
            }
            catch (UpstreamException failure)
            {
                await RecordWorkFailureAsync(record, failure, clock.GetUtcNow(), cancellationToken);
            }
        }
    }

    // ---- Checks ----

    // Stored in project_pull_requests.checks: per source, its conditional-read tag and summary, or
    // the refusal that keeps it from being asked again before ChecksRefusalRetry.
    private sealed record StoredChecks(string Commit, StoredChecksPart Statuses, StoredChecksPart CheckRuns);

    private sealed record StoredChecksPart(string? ETag, GitHubChecksPart? Summary, string? Refusal, DateTimeOffset? RefusedAt);

    /// <summary>
    /// Reads the head commit's commit statuses and check runs (conditionally: an unchanged source
    /// answers 304 and costs no rate allowance) and stores the summary when it changed. A source the
    /// token may not read is recorded as refused, not as a poll failure; other failures propagate.
    /// </summary>
    private async Task RefreshChecksAsync(UpstreamSettings upstream, string token, UpstreamPullRequestRecord record,
        CancellationToken cancellationToken)
    {
        if (record.HeadCommit is not { } head) return;
        var stored = ParseChecks(record.ChecksJson);
        var previous = stored?.Commit == head ? stored : null;
        var statuses = await ReadChecksPartAsync(previous?.Statuses,
            etag => github.GetCommitStatusesAsync(upstream.Repository, token, head, etag, cancellationToken));
        var runs = await ReadChecksPartAsync(previous?.CheckRuns,
            etag => github.GetCheckRunsAsync(upstream.Repository, token, head, etag, cancellationToken));
        var next = new StoredChecks(head, statuses, runs);
        if (next != stored) await store.RecordChecksAsync(record.OwnerUserId, record.ConversationId, JsonSerializer.Serialize(next, ChecksJson), cancellationToken);
    }

    private async Task<StoredChecksPart> ReadChecksPartAsync(StoredChecksPart? previous, Func<string?, Task<GitHubChecksRead>> read)
    {
        var now = clock.GetUtcNow();
        if (previous is { Refusal: not null, RefusedAt: { } refusedAt } && now - refusedAt < ChecksRefusalRetry) return previous;
        try
        {
            var result = await read(previous?.Summary is null ? null : previous.ETag);
            return result.NotModified ? previous! : new(result.ETag, result.Part, null, null);
        }
        catch (UpstreamException failure) when (failure.Code is "permission_missing" or "repository_not_found")
        {
            return new(null, null, failure.Code, now);
        }
    }

    private static StoredChecks? ParseChecks(string? json)
    {
        if (json is null) return null;
        // Derived state: an unreadable summary is unknown, and the next poll replaces it.
        try { return JsonSerializer.Deserialize<StoredChecks>(json, ChecksJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>The summary of the current head commit's checks, or null before they were read for it.</summary>
    internal static PullRequestChecks? Checks(string? checksJson, string? headCommit)
    {
        if (ParseChecks(checksJson) is not { } stored || stored.Commit != headCommit) return null;
        StoredChecksPart[] sources = [stored.Statuses, stored.CheckRuns];
        var partial = sources.Any(source => source.Refusal is not null);
        var read = sources.Where(source => source.Summary is not null).Select(source => source.Summary!).ToArray();
        if (read.Length == 0) return partial ? new("unavailable", 0, 0, true) : null;
        var total = read.Sum(part => part.Total);
        var failed = read.Sum(part => part.Failed);
        // Runs beyond the page read are not known to have finished.
        var pending = read.Sum(part => part.Pending + part.Total - part.Seen);
        var state = total == 0 ? "none" : failed > 0 ? "failure" : pending > 0 ? "pending"
            : read.Sum(part => part.Succeeded) > 0 ? "success" : "neutral";
        return new(state, total, failed, partial);
    }

    /// <summary>Merged on GitHub: fetch main (fast-forward), then let the projects module mark and archive the branch.</summary>
    private async Task SettleMergeAsync(UpstreamProjectRecord project, UpstreamSettings upstream, UpstreamPullRequestRecord record,
        CancellationToken cancellationToken)
    {
        try
        {
            var sync = await SyncCoreAsync(project, upstream, null, cancellationToken);
            if (sync.Status == UpstreamSyncStatus.Diverged)
                throw new UpstreamException("default_branch_diverged", sync.Message);
            await directory.MarkBranchMergedAsync(project.OwnerUserId, project.ProjectId, record.ConversationId, record.MergeCommit,
                cancellationToken);
            await store.RecordMergeSettledAsync(record.OwnerUserId, record.ConversationId, cancellationToken);
        }
        catch (UpstreamException failure)
        {
            await RecordWorkFailureAsync(record, failure, clock.GetUtcNow(), cancellationToken);
        }
    }

    // Open: poll again later; merged: settle now; closed: stop polling.
    private DateTimeOffset? NextPoll(GitHubPullRequest pull) =>
        pull.Merged ? clock.GetUtcNow() : pull.State == "open" ? clock.GetUtcNow().Add(PollInterval) : null;

    private static UpstreamException Merged(int? number) => new("pull_request_merged",
        $"Pull request #{number} was already merged on GitHub, so this branch is being archived. Continue in a new coding conversation.");

    private Task RecordPushFailureAsync(UpstreamPullRequestRecord record, UpstreamException failure, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        store.RecordPushFailureAsync(record.OwnerUserId, record.ConversationId, record.PendingCommit, failure.Code, failure.Message,
            PermanentPushFailures.Contains(failure.Code) ? null : failure.RetryAt ?? now.Add(FailureBackoff), cancellationToken);

    private Task RecordWorkFailureAsync(UpstreamPullRequestRecord record, UpstreamException failure, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        store.RecordPollAsync(record.OwnerUserId, record.ConversationId, failure.Code, failure.Message, failure.RetryAt ?? now.Add(FailureBackoff),
            cancellationToken);

    // ---- Helpers ----

    private async Task<UpstreamProjectRecord> RequireProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        var project = await directory.FindProjectAsync(ownerUserId, projectId, cancellationToken)
            ?? throw new UpstreamException("project_not_found", "The project was not found.");
        if (!UpstreamRefNames.IsBranch(project.LocalDefaultBranch))
            throw new UpstreamException("invalid_project", "The project's default branch name is not valid for upstream sync.");
        return project;
    }

    private async Task<UpstreamSettings> RequireUpstreamAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        await store.GetAsync(ownerUserId, projectId, cancellationToken)
        ?? throw new UpstreamException("no_upstream",
            "This project has no GitHub upstream. Add one in the project's settings to open pull requests.");

    private string RequireToken(UpstreamSettings upstream) =>
        OptionalToken(upstream) ?? throw new UpstreamException("credential_missing",
            "Pull requests need a GitHub token. Add a fine-grained token for this repository (Contents and Pull requests: Read and write) in the project's upstream settings.");

    private string? OptionalToken(UpstreamSettings upstream) =>
        upstream.CredentialCiphertext is { } ciphertext ? protector.Unprotect(upstream.ProjectId, ciphertext) : null;

    private static void ValidateBranch(UpstreamBranchRecord branch)
    {
        if (!UpstreamRefNames.IsSlug(branch.BranchSlug) || !UpstreamRefNames.IsCommit(branch.TipCommit))
            throw new UpstreamException("invalid_branch", "The conversation's branch record is invalid; no push was made.");
    }

    private async Task<IDisposable> EnterAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var gate = gates.GetOrAdd(projectId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) gate.Release();
        }
    }

    internal static string Title(UpstreamBranchRecord branch)
    {
        var title = Neutralize(string.IsNullOrWhiteSpace(branch.Title) ? $"Harness: {branch.BranchSlug}" : branch.Title.Trim());
        return TextBounds.Ellipsize(title, GitHubClient.MaximumTitleLength);
    }

    /// <summary>
    /// The pull-request body: a Harness-owned region between markers with the conversation link and
    /// turn summaries. With an existing body, only that region is replaced (or the body is returned
    /// unchanged when the reviewer removed the markers). Mentions, issue references and comment markers
    /// are neutralized so conversation text cannot notify GitHub users, reference or close issues, or
    /// close the region.
    /// </summary>
    internal static string Body(UpstreamBranchRecord branch, string? link, string? existing)
    {
        var builder = new StringBuilder();
        builder.Append(SummaryStart).Append('\n');
        var title = Neutralize(branch.Title?.Trim() is { Length: > 0 } text ? text : branch.BranchSlug);
        builder.Append("Opened from the Harness conversation **").Append(title).Append("**");
        if (link is not null) builder.Append(" ([open in Harness](").Append(link).Append("))");
        builder.Append(".\n");
        var summaries = branch.TurnSummaries.Where(summary => !string.IsNullOrWhiteSpace(summary)).ToArray();
        if (summaries.Length > 0)
        {
            builder.Append("\n**Turns**\n");
            if (summaries.Length > MaximumTurnSummaries)
                builder.Append("- … ").Append(summaries.Length - MaximumTurnSummaries).Append(" earlier turns\n");
            foreach (var summary in summaries.TakeLast(MaximumTurnSummaries))
            {
                var line = Neutralize(summary.ReplaceLineEndings(" ").Trim());
                builder.Append("- ").Append(TextBounds.Ellipsize(line, MaximumSummaryLength)).Append('\n');
            }
        }
        builder.Append(SummaryEnd);
        var region = builder.ToString();
        if (existing is null) return region;
        var start = existing.IndexOf(SummaryStart, StringComparison.Ordinal);
        var end = start < 0 ? -1 : existing.IndexOf(SummaryEnd, start, StringComparison.Ordinal);
        if (start < 0 || end < 0) return existing;
        var replaced = existing[..start] + region + existing[(end + SummaryEnd.Length)..];
        return replaced.Length <= GitHubClient.MaximumBodyLength ? replaced : existing;
    }

    private static string Neutralize(string text) =>
        new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Replace("@", "@​", StringComparison.Ordinal)
            // Issue references (#12, owner/repo#12) would cross-reference other issues and, after a
            // closing keyword ("fixes #12"), close them when the pull request merges.
            .Replace("#", "#​", StringComparison.Ordinal)
            .Replace("<!--", "<!​--", StringComparison.Ordinal)
            .Replace("-->", "--​>", StringComparison.Ordinal);

    private static bool ValidLink(string link) =>
        link.Length <= MaximumLinkLength && Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && !link.Any(char.IsControl)
        && !link.Any(c => c is ' ' or '(' or ')' or '<' or '>' or '"' or '`');

    private static string Short(string? commit) => commit is { Length: >= 12 } ? commit[..12] : commit ?? "none";

    private UpstreamView View(UpstreamProjectRecord project, UpstreamSettings? settings)
    {
        var defaultPrefix = UpstreamRefNames.DefaultPrefix(project.ProjectId, project.Name);
        if (settings is null)
            return new(project.ProjectId, false, null, null, null, null, null, defaultPrefix, true,
                UpstreamSettingsUpdate.DefaultFetchIntervalSeconds, false, false, null, null, protector.Available, null, null);
        return new(project.ProjectId, true, settings.Repository.WebUrl, settings.Repository.Owner, settings.Repository.Name,
            settings.DefaultBranch, settings.BranchPrefix, defaultPrefix, settings.AutoUpdatePullRequests, settings.FetchIntervalSeconds,
            settings.CredentialCiphertext is not null,
            settings.CredentialCiphertext is { } ciphertext && protector.IsCurrentKey(ciphertext),
            settings.CredentialUpdatedAt, settings.CredentialExpiresAt, protector.Available, settings.Revision,
            settings.LastFetchAt is null ? null : new
            {
                at = settings.LastFetchAt,
                status = settings.LastFetchStatus,
                error = settings.LastFetchError,
                upstreamCommit = settings.UpstreamCommit,
                localCommit = settings.LocalCommit,
                nextAt = settings.NextFetchAt
            });
    }

    private static PullRequestView View(UpstreamPullRequestRecord record) => new(
        record.ConversationId, record.ProjectId, record.RemoteBranch, record.Number, record.HtmlUrl, record.State,
        record.HeadCommit, record.MergeCommit, record.MergedAt, record.ClosedAt, record.PushedCommit, record.PushedAt,
        record.ForcedAt, record.PendingCommit,
        record.PushErrorCode is null ? null : new { code = record.PushErrorCode, message = record.PushError },
        record.PollErrorCode is null ? null : new { code = record.PollErrorCode, message = record.PollError },
        record.MergeSettledAt is not null,
        Checks(record.ChecksJson, record.HeadCommit));
}

internal sealed class UpstreamWakeSignal : CoalescingWakeSignal;

/// <summary>
/// Polls open pull requests (every <see cref="UpstreamService.PollInterval"/>, conditional reads),
/// pushes queued auto-updates, settles merges and runs each project's scheduled fetch. Claims rows
/// with leases, so a crash or restart resumes the work instead of repeating it concurrently.
/// </summary>
internal sealed class UpstreamWorker(
    UpstreamService service,
    UpstreamWakeSignal wake,
    DatabaseInitializationReadiness readiness,
    ILogger<UpstreamWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(1);
    private const int BatchSize = 16;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = IdleInterval;
            try
            {
                // A full batch means more may be due: continue without waiting.
                if (await service.RunDueWorkAsync(BatchSize, stoppingToken) >= BatchSize) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                delay = FailureRetryInterval;
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Upstream pull-request and fetch pass failed; it will be retried");
            }
            try { await wake.WaitAsync(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
