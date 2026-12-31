using Npgsql;
using NpgsqlTypes;

/// <summary>A project's upstream settings row (the token only as ciphertext).</summary>
internal sealed record UpstreamSettings(
    Guid ProjectId,
    Guid OwnerUserId,
    GitHubRepository Repository,
    string DefaultBranch,
    string BranchPrefix,
    bool AutoUpdatePullRequests,
    int? FetchIntervalSeconds,
    byte[]? CredentialCiphertext,
    DateTime? CredentialUpdatedAt,
    DateTime? CredentialExpiresAt,
    long Revision,
    DateTime? LastFetchAt,
    string? LastFetchStatus,
    string? LastFetchError,
    string? UpstreamCommit,
    string? LocalCommit,
    DateTime? NextFetchAt,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>The new settings of one save; <see cref="Credential"/> is the ciphertext to keep or write.</summary>
internal sealed record UpstreamSettingsValues(
    GitHubRepository Repository,
    string DefaultBranch,
    string BranchPrefix,
    bool AutoUpdatePullRequests,
    int? FetchIntervalSeconds,
    byte[]? Credential,
    bool CredentialChanged,
    DateTimeOffset? CredentialExpiresAt)
{
    public override string ToString() => "UpstreamSettingsValues [credential redacted]";
}

/// <summary>A conversation branch's push and pull-request state (one row per coding conversation).</summary>
internal sealed record UpstreamPullRequestRecord(
    Guid ConversationId,
    Guid ProjectId,
    Guid OwnerUserId,
    string RemoteBranch,
    string? LinkUrl,
    string? PushedCommit,
    DateTime? PushedAt,
    DateTime? ForcedAt,
    string? PendingCommit,
    bool PendingRewritten,
    DateTime? NextPushAt,
    string? PushErrorCode,
    string? PushError,
    int? Number,
    string? HtmlUrl,
    string? State,
    string? HeadCommit,
    string? MergeCommit,
    DateTime? MergedAt,
    DateTime? ClosedAt,
    string? ETag,
    DateTime? NextPollAt,
    DateTime? LastPolledAt,
    string? PollErrorCode,
    string? PollError,
    DateTime? MergeSettledAt,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? ChecksJson = null);

internal enum UpstreamSaveStatus { Saved, Conflict, RepositoryChangeBlocked }

internal enum UpstreamQueueStatus { Queued, NoUpstream, NoOpenPullRequest, AutoUpdateDisabled }

/// <summary>A worker claim: the row's identity and the lease that fences its writes.</summary>
internal sealed record UpstreamLease(Guid Key, Guid OwnerUserId, Guid ProjectId, Guid LeaseId);

/// <summary>
/// Durable upstream state. <c>project_upstreams</c> holds a project's GitHub settings and fetch
/// status; <c>project_pull_requests</c> holds each coding conversation's pushed branch, queued
/// auto-update and current pull request. Rows carry worker leases (claimed with
/// <c>FOR UPDATE SKIP LOCKED</c>, ten-minute expiry) so a restart or a slow run never makes two
/// workers act on one row.
/// </summary>
internal sealed class UpstreamStore(IConfiguration configuration)
{
    internal const int MaximumErrorLength = 1000;
    internal static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

    // project_id and conversation_id have no foreign keys to the projects module's tables here.
    // The projects module adds them, in its schema:
    //   project_upstreams_project_fk: (project_id, owner_user_id) REFERENCES projects(id, owner_user_id) ON DELETE CASCADE
    //   project_pull_requests_branch_fk: (conversation_id, owner_user_id)
    //       REFERENCES project_branches(conversation_id, owner_user_id) ON DELETE CASCADE
    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS project_upstreams (
            project_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            repository_owner text NOT NULL CHECK (repository_owner ~ '^[A-Za-z0-9-]{1,39}$'),
            repository_name text NOT NULL CHECK (repository_name ~ '^[A-Za-z0-9._-]{1,100}$'),
            default_branch text NOT NULL CHECK (default_branch ~ '^[A-Za-z0-9._/-]{1,200}$'),
            branch_prefix text NOT NULL CHECK (branch_prefix ~ '^[A-Za-z0-9._/-]{1,99}/$'),
            auto_update_pull_requests boolean NOT NULL DEFAULT true,
            fetch_interval_seconds integer CHECK (fetch_interval_seconds IS NULL OR fetch_interval_seconds BETWEEN 60 AND 86400),
            credential_ciphertext bytea CHECK (credential_ciphertext IS NULL
                OR octet_length(credential_ciphertext) BETWEEN 39 AND {{UpstreamCredentialProtector.MaximumCiphertextBytes}}),
            credential_updated_at timestamptz,
            credential_expires_at timestamptz,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            next_fetch_at timestamptz,
            last_fetch_at timestamptz,
            last_fetch_status text CHECK (last_fetch_status IS NULL
                OR last_fetch_status IN ('up_to_date', 'fast_forwarded', 'diverged', 'failed')),
            last_fetch_error text CHECK (last_fetch_error IS NULL OR char_length(last_fetch_error) <= {{MaximumErrorLength}}),
            upstream_commit text CHECK (upstream_commit IS NULL OR upstream_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            local_commit text CHECK (local_commit IS NULL OR local_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            lease_id uuid,
            lease_expires_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (project_id, owner_user_id),
            CHECK ((credential_ciphertext IS NULL) = (credential_updated_at IS NULL)),
            CHECK (credential_ciphertext IS NOT NULL OR credential_expires_at IS NULL),
            CHECK ((lease_id IS NULL) = (lease_expires_at IS NULL))
        );
        CREATE INDEX IF NOT EXISTS project_upstreams_fetch_due_idx ON project_upstreams(next_fetch_at)
            WHERE next_fetch_at IS NOT NULL;

        CREATE TABLE IF NOT EXISTS project_pull_requests (
            conversation_id uuid PRIMARY KEY,
            project_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            remote_branch text NOT NULL CHECK (remote_branch ~ '^[A-Za-z0-9._/-]{1,200}$'),
            link_url text CHECK (link_url IS NULL OR char_length(link_url) <= 500),
            pushed_commit text CHECK (pushed_commit IS NULL OR pushed_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            pushed_at timestamptz,
            forced_at timestamptz,
            pending_commit text CHECK (pending_commit IS NULL OR pending_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            pending_rewritten boolean NOT NULL DEFAULT false,
            next_push_at timestamptz,
            push_error_code text CHECK (push_error_code IS NULL OR char_length(push_error_code) <= 64),
            push_error text CHECK (push_error IS NULL OR char_length(push_error) <= {{MaximumErrorLength}}),
            number integer CHECK (number IS NULL OR number > 0),
            html_url text CHECK (html_url IS NULL OR (char_length(html_url) <= 500 AND html_url LIKE 'https://%')),
            state text CHECK (state IS NULL OR state IN ('open', 'closed', 'merged')),
            head_commit text CHECK (head_commit IS NULL OR head_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            merge_commit text CHECK (merge_commit IS NULL OR merge_commit ~ '{{UpstreamRefNames.ShaPattern}}'),
            merged_at timestamptz,
            closed_at timestamptz,
            etag text CHECK (etag IS NULL OR char_length(etag) <= 200),
            next_poll_at timestamptz,
            last_polled_at timestamptz,
            poll_error_code text CHECK (poll_error_code IS NULL OR char_length(poll_error_code) <= 64),
            poll_error text CHECK (poll_error IS NULL OR char_length(poll_error) <= {{MaximumErrorLength}}),
            merge_settled_at timestamptz,
            lease_id uuid,
            lease_expires_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (project_id, owner_user_id) REFERENCES project_upstreams(project_id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (project_id, remote_branch),
            CHECK ((number IS NULL) = (state IS NULL) AND (number IS NULL) = (html_url IS NULL)),
            CHECK ((pushed_commit IS NULL) = (pushed_at IS NULL)),
            CHECK (pending_commit IS NOT NULL OR (NOT pending_rewritten AND next_push_at IS NULL)),
            CHECK ((push_error_code IS NULL) = (push_error IS NULL)),
            CHECK ((poll_error_code IS NULL) = (poll_error IS NULL)),
            CHECK (state = 'merged' OR merge_settled_at IS NULL),
            CHECK ((lease_id IS NULL) = (lease_expires_at IS NULL))
        );
        -- The latest CI summary of the pull request's head commit (UpstreamService.PullRequestChecks).
        ALTER TABLE project_pull_requests ADD COLUMN IF NOT EXISTS checks jsonb
            CHECK (checks IS NULL OR (jsonb_typeof(checks) = 'object' AND octet_length(checks::text) <= 4096));
        CREATE INDEX IF NOT EXISTS project_pull_requests_due_idx ON project_pull_requests(next_poll_at)
            WHERE next_poll_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS project_pull_requests_push_due_idx ON project_pull_requests(next_push_at)
            WHERE next_push_at IS NOT NULL;
        """;

    private const string SettingsColumns = """
        project_id, owner_user_id, repository_owner, repository_name, default_branch, branch_prefix,
        auto_update_pull_requests, fetch_interval_seconds, credential_ciphertext, credential_updated_at,
        credential_expires_at, revision, last_fetch_at, last_fetch_status, last_fetch_error, upstream_commit,
        local_commit, next_fetch_at, created_at, updated_at
        """;

    private const string PullRequestColumns = """
        conversation_id, project_id, owner_user_id, remote_branch, link_url, pushed_commit, pushed_at, forced_at,
        pending_commit, pending_rewritten, next_push_at, push_error_code, push_error, number, html_url, state,
        head_commit, merge_commit, merged_at, closed_at, etag, next_poll_at, last_polled_at, poll_error_code,
        poll_error, merge_settled_at, created_at, updated_at, checks::text
        """;

    private readonly OwnerRotation _pullRequestRotation = new();
    private readonly OwnerRotation _fetchRotation = new();

    internal async Task<UpstreamSettings?> GetAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT {SettingsColumns} FROM project_upstreams WHERE project_id=@project AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSettings(reader) : null;
    }

    /// <summary>Whether the project has an open pull request (advisory; <see cref="SaveAsync"/> decides under lock).</summary>
    internal async Task<bool> HasOpenPullRequestsAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM project_pull_requests WHERE project_id=@project AND owner_user_id=@owner AND state='open')", connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Creates (expected revision null) or replaces the settings at the expected revision. A
    /// changed repository is refused while a pull request of the project is open.
    /// </summary>
    internal async Task<(UpstreamSaveStatus Status, UpstreamSettings? Settings)> SaveAsync(Guid ownerUserId, Guid projectId,
        long? expectedRevision, UpstreamSettingsValues values, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        UpstreamSettings? current;
        await using (var select = new NpgsqlCommand(
            $"SELECT {SettingsColumns} FROM project_upstreams WHERE project_id=@project AND owner_user_id=@owner FOR UPDATE",
            connection, transaction))
        {
            select.Parameters.AddWithValue("project", projectId);
            select.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            current = await reader.ReadAsync(cancellationToken) ? ReadSettings(reader) : null;
        }
        if (current?.Revision != expectedRevision) return (UpstreamSaveStatus.Conflict, null);
        if (current is not null && !SameRepository(current.Repository, values.Repository))
        {
            await using var open = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM project_pull_requests WHERE project_id=@project AND owner_user_id=@owner AND state='open')",
                connection, transaction);
            open.Parameters.AddWithValue("project", projectId);
            open.Parameters.AddWithValue("owner", ownerUserId);
            if ((bool)(await open.ExecuteScalarAsync(cancellationToken))!)
                return (UpstreamSaveStatus.RepositoryChangeBlocked, null);
            // Branch records belong to the previous repository.
            await using var clear = new NpgsqlCommand("DELETE FROM project_pull_requests WHERE project_id=@project AND owner_user_id=@owner",
                connection, transaction);
            clear.Parameters.AddWithValue("project", projectId);
            clear.Parameters.AddWithValue("owner", ownerUserId);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var write = new NpgsqlCommand($"""
            INSERT INTO project_upstreams (project_id, owner_user_id, repository_owner, repository_name, default_branch,
                branch_prefix, auto_update_pull_requests, fetch_interval_seconds, credential_ciphertext,
                credential_updated_at, credential_expires_at, next_fetch_at)
            VALUES (@project, @owner, @repository_owner, @repository_name, @default_branch, @branch_prefix, @auto_update,
                @fetch_interval, @credential, CASE WHEN @credential IS NULL THEN NULL ELSE clock_timestamp() END,
                @credential_expires, CASE WHEN @fetch_interval IS NULL THEN NULL ELSE clock_timestamp() END)
            ON CONFLICT (project_id) DO UPDATE SET
                repository_owner=EXCLUDED.repository_owner, repository_name=EXCLUDED.repository_name,
                default_branch=EXCLUDED.default_branch, branch_prefix=EXCLUDED.branch_prefix,
                auto_update_pull_requests=EXCLUDED.auto_update_pull_requests,
                fetch_interval_seconds=EXCLUDED.fetch_interval_seconds,
                credential_ciphertext=EXCLUDED.credential_ciphertext,
                credential_updated_at=CASE WHEN EXCLUDED.credential_ciphertext IS NULL THEN NULL
                    WHEN @credential_changed THEN clock_timestamp() ELSE project_upstreams.credential_updated_at END,
                credential_expires_at=CASE WHEN EXCLUDED.credential_ciphertext IS NULL THEN NULL
                    WHEN @credential_changed THEN EXCLUDED.credential_expires_at
                    ELSE COALESCE(EXCLUDED.credential_expires_at, project_upstreams.credential_expires_at) END,
                next_fetch_at=EXCLUDED.next_fetch_at,
                revision=project_upstreams.revision + 1, updated_at=clock_timestamp()
            WHERE project_upstreams.owner_user_id=@owner
            RETURNING {SettingsColumns}
            """, connection, transaction);
        write.Parameters.AddWithValue("project", projectId);
        write.Parameters.AddWithValue("owner", ownerUserId);
        write.Parameters.AddWithValue("repository_owner", values.Repository.Owner);
        write.Parameters.AddWithValue("repository_name", values.Repository.Name);
        write.Parameters.AddWithValue("default_branch", values.DefaultBranch);
        write.Parameters.AddWithValue("branch_prefix", values.BranchPrefix);
        write.Parameters.AddWithValue("auto_update", values.AutoUpdatePullRequests);
        write.Parameters.Add(new NpgsqlParameter("fetch_interval", NpgsqlDbType.Integer) { Value = (object?)values.FetchIntervalSeconds ?? DBNull.Value });
        write.Parameters.Add(new NpgsqlParameter("credential", NpgsqlDbType.Bytea) { Value = (object?)values.Credential ?? DBNull.Value });
        write.Parameters.AddWithValue("credential_changed", values.CredentialChanged);
        write.Parameters.Add(new NpgsqlParameter("credential_expires", NpgsqlDbType.TimestampTz)
        { Value = (object?)values.CredentialExpiresAt?.UtcDateTime ?? DBNull.Value });
        UpstreamSettings saved;
        await using (var reader = await write.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return (UpstreamSaveStatus.Conflict, null);
            saved = ReadSettings(reader);
        }
        await transaction.CommitAsync(cancellationToken);
        return (UpstreamSaveStatus.Saved, saved);
    }

    /// <summary>Removes the upstream and its branch records. Null expected revision removes any revision.</summary>
    internal async Task<bool?> DeleteAsync(Guid ownerUserId, Guid projectId, long? expectedRevision, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH target AS (SELECT revision FROM project_upstreams WHERE project_id=@project AND owner_user_id=@owner),
                 removed AS (DELETE FROM project_upstreams WHERE project_id=@project AND owner_user_id=@owner
                    AND (@revision::bigint IS NULL OR revision=@revision) RETURNING 1)
            SELECT EXISTS(SELECT 1 FROM target), EXISTS(SELECT 1 FROM removed)
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("revision", NpgsqlDbType.Bigint) { Value = (object?)expectedRevision ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        // null: no upstream; false: revision conflict; true: removed.
        return reader.GetBoolean(0) ? reader.GetBoolean(1) : null;
    }

    /// <param name="retryAt">For a failed fetch: when the scheduled fetch is retried instead of after the interval.</param>
    internal async Task RecordFetchAsync(Guid ownerUserId, Guid projectId, string status, string? error, string? upstreamCommit,
        string? localCommit, Guid? leaseId, CancellationToken cancellationToken, DateTimeOffset? retryAt = null)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_upstreams SET last_fetch_at=clock_timestamp(), last_fetch_status=@status,
                last_fetch_error=@error, upstream_commit=COALESCE(@upstream, upstream_commit),
                local_commit=COALESCE(@local, local_commit),
                next_fetch_at=CASE WHEN fetch_interval_seconds IS NULL THEN NULL
                    WHEN @retry::timestamptz IS NOT NULL THEN @retry
                    ELSE clock_timestamp() + make_interval(secs => fetch_interval_seconds) END,
                lease_id=CASE WHEN @lease::uuid IS NULL THEN lease_id ELSE NULL END,
                lease_expires_at=CASE WHEN @lease::uuid IS NULL THEN lease_expires_at ELSE NULL END
            WHERE project_id=@project AND owner_user_id=@owner AND (@lease::uuid IS NULL OR lease_id=@lease)
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add(Text("error", Bounded(error)));
        command.Parameters.Add(Text("upstream", upstreamCommit));
        command.Parameters.Add(Text("local", localCommit));
        command.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.Uuid) { Value = (object?)leaseId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("retry", NpgsqlDbType.TimestampTz)
        {
            Value = (object?)retryAt?.UtcDateTime ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<UpstreamPullRequestRecord?> GetPullRequestAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT {PullRequestColumns} FROM project_pull_requests WHERE conversation_id=@conversation AND owner_user_id=@owner",
            connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPullRequest(reader) : null;
    }

    /// <summary>The project's conversations that have a GitHub pull request: number, state and link, by conversation.</summary>
    internal async Task<IReadOnlyDictionary<Guid, (int Number, string State, string Url)>> ListPullRequestSummariesAsync(
        Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT conversation_id, number, state, html_url FROM project_pull_requests
            WHERE project_id=@project AND owner_user_id=@owner AND number IS NOT NULL
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var summaries = new Dictionary<Guid, (int, string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            summaries[reader.GetGuid(0)] = (reader.GetInt32(1), reader.GetString(2), reader.GetString(3));
        return summaries;
    }

    /// <summary>The conversation's branch record, created on first use. A different pushed branch name is kept.</summary>
    internal async Task<UpstreamPullRequestRecord> EnsurePullRequestAsync(Guid ownerUserId, Guid projectId,
        Guid conversationId, string remoteBranch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            INSERT INTO project_pull_requests (conversation_id, project_id, owner_user_id, remote_branch)
            VALUES (@conversation, @project, @owner, @branch)
            ON CONFLICT (conversation_id) DO UPDATE SET updated_at=project_pull_requests.updated_at
            WHERE project_pull_requests.owner_user_id=@owner AND project_pull_requests.project_id=@project
            RETURNING {PullRequestColumns}
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("branch", remoteBranch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new UpstreamException("branch_record_conflict",
                "This conversation's branch record belongs to another project. Remove the project's upstream and add it again.");
        return ReadPullRequest(reader);
    }

    /// <summary>A push landed (or was already there): the remote branch now holds <paramref name="commit"/>.</summary>
    internal async Task RecordPushAsync(Guid ownerUserId, Guid conversationId, string commit, bool forced, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET pushed_commit=@commit, pushed_at=clock_timestamp(),
                forced_at=CASE WHEN @forced THEN clock_timestamp() ELSE forced_at END,
                pending_commit=CASE WHEN pending_commit=@commit THEN NULL ELSE pending_commit END,
                pending_rewritten=CASE WHEN pending_commit=@commit THEN false ELSE pending_rewritten END,
                next_push_at=CASE WHEN pending_commit=@commit THEN NULL ELSE next_push_at END,
                push_error_code=NULL, push_error=NULL, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("commit", commit);
        command.Parameters.AddWithValue("forced", forced);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The queued update <paramref name="pending"/> is already on GitHub (the remote branch holds a
    /// descendant of it): it is dropped, unless a newer commit was queued meanwhile.
    /// </summary>
    internal async Task ClearPendingPushAsync(Guid ownerUserId, Guid conversationId, string pending, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET pending_commit=NULL, pending_rewritten=false, next_push_at=NULL,
                push_error_code=NULL, push_error=NULL, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND pending_commit=@pending
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("pending", pending);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The push of <paramref name="commit"/> failed. A retry time keeps the queued update; null waits for the next turn
    /// commit. A commit queued while the push ran is that next one: it stays due.
    /// </summary>
    internal async Task RecordPushFailureAsync(Guid ownerUserId, Guid conversationId, string? commit, string code, string message,
        DateTimeOffset? retryAt, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET push_error_code=@code, push_error=@message,
                next_push_at=CASE WHEN pending_commit=@commit THEN @retry ELSE next_push_at END, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add(Text("commit", commit));
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("message", Bounded(message)!);
        command.Parameters.Add(new NpgsqlParameter("retry", NpgsqlDbType.TimestampTz) { Value = (object?)retryAt?.UtcDateTime ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records the pull request GitHub reported; open ones are polled again at <paramref name="nextPollAt"/>.</summary>
    internal async Task RecordPullRequestAsync(Guid ownerUserId, Guid conversationId, GitHubPullRequest pullRequest, string? etag,
        string? linkUrl, DateTimeOffset? nextPollAt, CancellationToken cancellationToken)
    {
        var state = pullRequest.Merged ? "merged" : pullRequest.State;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET number=@number, html_url=@url, state=@state, head_commit=@head,
                merge_commit=@merge_commit, merged_at=@merged_at, closed_at=@closed_at,
                etag=@etag, link_url=COALESCE(@link, link_url),
                next_poll_at=@next_poll, last_polled_at=clock_timestamp(), poll_error_code=NULL, poll_error=NULL,
                pending_commit=CASE WHEN @state='open' THEN pending_commit ELSE NULL END,
                pending_rewritten=CASE WHEN @state='open' THEN pending_rewritten ELSE false END,
                next_push_at=CASE WHEN @state='open' THEN next_push_at ELSE NULL END,
                merge_settled_at=CASE WHEN @state='merged' THEN merge_settled_at ELSE NULL END,
                updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("number", pullRequest.Number);
        command.Parameters.AddWithValue("url", pullRequest.HtmlUrl);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("head", pullRequest.HeadCommit);
        command.Parameters.Add(Text("merge_commit", pullRequest.Merged ? pullRequest.MergeCommit : null));
        command.Parameters.Add(Time("merged_at", pullRequest.MergedAt));
        command.Parameters.Add(Time("closed_at", pullRequest.ClosedAt));
        command.Parameters.Add(Text("etag", etag));
        command.Parameters.Add(Text("link", linkUrl));
        command.Parameters.Add(Time("next_poll", nextPollAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>An unchanged (304) or failed poll; only the schedule and the poll error change.</summary>
    internal async Task RecordPollAsync(Guid ownerUserId, Guid conversationId, string? errorCode, string? error, DateTimeOffset? nextPollAt,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET next_poll_at=@next_poll, last_polled_at=clock_timestamp(),
                poll_error_code=@code, poll_error=@error, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add(Text("code", errorCode));
        command.Parameters.Add(Text("error", Bounded(error)));
        command.Parameters.Add(Time("next_poll", nextPollAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Stores the head commit's CI summary (serialized by the upstream service).</summary>
    internal async Task RecordChecksAsync(Guid ownerUserId, Guid conversationId, string checksJson, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET checks=@checks::jsonb, updated_at=clock_timestamp() WHERE conversation_id=@conversation AND owner_user_id=@owner
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("checks", checksJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task RecordMergeSettledAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests SET merge_settled_at=clock_timestamp(), next_poll_at=NULL,
                poll_error_code=NULL, poll_error=NULL, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND state='merged'
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Queues an auto-update push of the conversation's new tip (owner-scoped). Only an open pull
    /// request of a project whose upstream has auto-update on is updated; a rewrite is sticky until pushed.
    /// </summary>
    internal async Task<UpstreamQueueStatus> QueuePushAsync(Guid ownerUserId, Guid projectId, Guid conversationId,
        string commit, bool rewritten, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH upstream AS (
                SELECT auto_update_pull_requests FROM project_upstreams WHERE project_id=@project AND owner_user_id=@owner
            ), queued AS (
                UPDATE project_pull_requests SET pending_commit=@commit,
                    pending_rewritten=(pending_commit IS NOT NULL AND pending_rewritten) OR @rewritten,
                    next_push_at=clock_timestamp(), updated_at=clock_timestamp()
                WHERE conversation_id=@conversation AND project_id=@project AND owner_user_id=@owner AND state='open'
                  AND (SELECT auto_update_pull_requests FROM upstream)
                RETURNING 1
            )
            SELECT (SELECT auto_update_pull_requests FROM upstream), EXISTS(SELECT 1 FROM queued)
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("commit", commit);
        command.Parameters.AddWithValue("rewritten", rewritten);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.IsDBNull(0)) return UpstreamQueueStatus.NoUpstream;
        if (!reader.GetBoolean(0)) return UpstreamQueueStatus.AutoUpdateDisabled;
        return reader.GetBoolean(1) ? UpstreamQueueStatus.Queued : UpstreamQueueStatus.NoOpenPullRequest;
    }

    /// <summary>Claims due pull-request work: a queued push, a due poll, or an unsettled merge.</summary>
    internal async Task<IReadOnlyList<UpstreamLease>> ClaimPullRequestsAsync(int limit, CancellationToken cancellationToken) =>
        await _pullRequestRotation.ClaimUpToAsync(await AccountDirectory.OwnersWithDueUpstreamWorkAsync(_connectionString, cancellationToken),
            limit, ClaimPullRequestsAsync, cancellationToken);

    private async Task<IReadOnlyList<UpstreamLease>> ClaimPullRequestsAsync(Guid ownerUserId, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_pull_requests p SET lease_id=gen_random_uuid(), lease_expires_at=clock_timestamp() + @lease
            FROM (SELECT conversation_id FROM project_pull_requests
                  WHERE owner_user_id=@owner AND (lease_id IS NULL OR lease_expires_at < clock_timestamp())
                    AND (next_poll_at <= clock_timestamp() OR next_push_at <= clock_timestamp())
                  ORDER BY LEAST(COALESCE(next_poll_at, 'infinity'), COALESCE(next_push_at, 'infinity')), conversation_id
                  LIMIT @limit FOR UPDATE SKIP LOCKED) due
            WHERE p.conversation_id=due.conversation_id
            RETURNING p.conversation_id, p.owner_user_id, p.project_id, p.lease_id
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("lease", LeaseDuration);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadLeasesAsync(command, cancellationToken);
    }

    internal async Task<IReadOnlyList<UpstreamLease>> ClaimFetchesAsync(int limit, CancellationToken cancellationToken) =>
        await _fetchRotation.ClaimUpToAsync(await AccountDirectory.OwnersWithDueUpstreamWorkAsync(_connectionString, cancellationToken),
            limit, ClaimFetchesAsync, cancellationToken);

    private async Task<IReadOnlyList<UpstreamLease>> ClaimFetchesAsync(Guid ownerUserId, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_upstreams u SET lease_id=gen_random_uuid(), lease_expires_at=clock_timestamp() + @lease
            FROM (SELECT project_id FROM project_upstreams
                  WHERE owner_user_id=@owner AND (lease_id IS NULL OR lease_expires_at < clock_timestamp()) AND next_fetch_at <= clock_timestamp()
                  ORDER BY next_fetch_at, project_id LIMIT @limit FOR UPDATE SKIP LOCKED) due
            WHERE u.project_id=due.project_id
            RETURNING u.project_id, u.owner_user_id, u.project_id, u.lease_id
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("lease", LeaseDuration);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadLeasesAsync(command, cancellationToken);
    }

    internal async Task ReleasePullRequestAsync(UpstreamLease lease, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, lease.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "UPDATE project_pull_requests SET lease_id=NULL, lease_expires_at=NULL WHERE conversation_id=@key AND owner_user_id=@owner AND lease_id=@lease",
            connection);
        command.Parameters.AddWithValue("owner", lease.OwnerUserId);
        command.Parameters.AddWithValue("key", lease.Key);
        command.Parameters.AddWithValue("lease", lease.LeaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Releases a fetch lease that did not reach <see cref="RecordFetchAsync"/> (it then retries later).</summary>
    internal async Task ReleaseFetchAsync(UpstreamLease lease, DateTimeOffset retryAt, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, lease.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE project_upstreams SET lease_id=NULL, lease_expires_at=NULL,
                next_fetch_at=CASE WHEN fetch_interval_seconds IS NULL THEN NULL ELSE @retry END
            WHERE project_id=@key AND owner_user_id=@owner AND lease_id=@lease
            """, connection);
        command.Parameters.AddWithValue("owner", lease.OwnerUserId);
        command.Parameters.AddWithValue("key", lease.Key);
        command.Parameters.AddWithValue("lease", lease.LeaseId);
        command.Parameters.AddWithValue("retry", retryAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<UpstreamLease>> ReadLeasesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var leases = new List<UpstreamLease>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            leases.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3)));
        return leases;
    }

    private static bool SameRepository(GitHubRepository left, GitHubRepository right) =>
        string.Equals(left.Owner, right.Owner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);

    private static UpstreamSettings ReadSettings(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), new(reader.GetString(2), reader.GetString(3)), reader.GetString(4),
        reader.GetString(5), reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetInt32(7),
        reader.IsDBNull(8) ? null : (byte[])reader[8], NullableTime(reader, 9), NullableTime(reader, 10), reader.GetInt64(11),
        NullableTime(reader, 12), NullableText(reader, 13), NullableText(reader, 14), NullableText(reader, 15),
        NullableText(reader, 16), NullableTime(reader, 17), reader.GetDateTime(18), reader.GetDateTime(19));

    private static UpstreamPullRequestRecord ReadPullRequest(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), NullableText(reader, 4),
        NullableText(reader, 5), NullableTime(reader, 6), NullableTime(reader, 7), NullableText(reader, 8),
        reader.GetBoolean(9), NullableTime(reader, 10), NullableText(reader, 11), NullableText(reader, 12),
        reader.IsDBNull(13) ? null : reader.GetInt32(13), NullableText(reader, 14), NullableText(reader, 15),
        NullableText(reader, 16), NullableText(reader, 17), NullableTime(reader, 18), NullableTime(reader, 19),
        NullableText(reader, 20), NullableTime(reader, 21), NullableTime(reader, 22), NullableText(reader, 23),
        NullableText(reader, 24), NullableTime(reader, 25), reader.GetDateTime(26), reader.GetDateTime(27), NullableText(reader, 28));

    private static string? NullableText(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime? NullableTime(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Time(string name, DateTimeOffset? value) =>
        new(name, NpgsqlDbType.TimestampTz) { Value = (object?)value?.UtcDateTime ?? DBNull.Value };

    internal static string? Bounded(string? text) =>
        text is null ? null : TextBounds.Ellipsize(text, MaximumErrorLength);
}
