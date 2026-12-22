using System.Data.Common;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

internal sealed record FeedbackReviewMessage(
    Guid Id, int Sequence, string Kind, Guid? AuthorUserId, string? AuthorName, string? Body, string? AnalysisJson,
    string? ProviderName, string? ProviderModel, int? Steps, long? PromptTokens, long? CompletionTokens, DateTimeOffset CreatedAt);

internal sealed record FeedbackCurationJob(
    Guid Id, string Kind, Guid? FeedbackId, Guid? TopicId, string State, int Attempts, DateTimeOffset AvailableAt, string? LastError,
    Guid? LeaseId, Guid? RequestedBy);

internal sealed record FeedbackTopicMember(
    Guid FeedbackId, string Category, string Excerpt, string? Direction, string? Contribution, string SubmitterName,
    int ScreenshotCount, DateTimeOffset CreatedAt, DateTimeOffset JoinedAt);

internal sealed record FeedbackTopicRecord(
    Guid Id, string Status, int Version, JsonObject Content, IReadOnlyList<Guid> VersionMemberIds, IReadOnlyList<FeedbackTopicMember> Members,
    long Revision, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? RetiredAt, Guid? MergedInto)
{
    internal bool Stale => !new HashSet<Guid>(VersionMemberIds).SetEquals(Members.Select(member => member.FeedbackId));
    internal int Priority => FeedbackCurationOutput.Priority(Content, Members.Count);
    internal DateTimeOffset? FirstReport => Members.Count == 0 ? null : Members.Min(member => member.CreatedAt);
    internal DateTimeOffset? LastReport => Members.Count == 0 ? null : Members.Max(member => member.CreatedAt);
}

internal sealed record FeedbackTopicVersion(int Version, string Origin, JsonObject Content, IReadOnlyList<Guid> MemberIds, Guid? FeedbackId, DateTimeOffset CreatedAt);

/// <summary>What the curator is given about one submission (the thread included), read in an Administrator's transaction.</summary>
internal sealed record FeedbackCurationSubject(
    Guid Id, string Category, string Body, string? ContextJson, DateTimeOffset CreatedAt, string ReviewState, string? Direction,
    int? ReadySequence, IReadOnlyList<FeedbackScreenshotRecord> Screenshots, IReadOnlyList<FeedbackReviewMessage> Thread, Guid? TopicId);

internal abstract record FeedbackReviewAction
{
    internal sealed record Done(long Revision) : FeedbackReviewAction;
    internal sealed record NotFound : FeedbackReviewAction;
    internal sealed record Conflict(long CurrentRevision) : FeedbackReviewAction;
    internal sealed record Refused(string Code, string Message) : FeedbackReviewAction;
}

/// <summary>
/// Curation rows (docs/design/feedback.md section 7). Every statement runs in an active Administrator's own transaction:
/// the routes act as the signed-in Administrator, and the curation worker as the instance's earliest active Administrator
/// (<see cref="ActingAdministratorAsync"/>), so row-level security applies to the worker exactly as to a person. Changes
/// to a submission lock its row; whatever reads or changes a topic's members or decision also takes one transaction lock,
/// so a merge, a split and a curator's join never interleave. That lock is always taken first: an Administrator's topic
/// change updates submissions and queues jobs while it holds it. An account's purge takes it too (its feedback leaves).
/// </summary>
internal sealed class FeedbackCurationStore(IConfiguration configuration)
{
    internal const long TopicLockKey = 0x48524E53544F5043; // "HRNSTOPC"
    internal const int MaximumAttempts = 4;
    internal static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(30);

    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>The account the curation worker acts as: the earliest active Administrator, or none (then nothing runs).</summary>
    internal async Task<Guid?> ActingAdministratorAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id FROM users WHERE role = 'Administrator' AND state = 'active' ORDER BY created_at, id LIMIT 1", connection);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static NpgsqlCommand Command(OwnerTransaction scope, string sql, params (string Name, object? Value)[] values)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        foreach (var (name, value) in values)
            command.Parameters.Add(value switch
            {
                null => new NpgsqlParameter(name, DBNull.Value),
                Guid?[] ids => new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids },
                _ => new NpgsqlParameter(name, value),
            });
        return command;
    }

    private static NpgsqlParameter Text(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
    private static NpgsqlParameter Uuid(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = (object?)value ?? DBNull.Value };
    private static NpgsqlParameter Jsonb(string name, string? value) => new(name, NpgsqlDbType.Jsonb) { Value = (object?)value ?? DBNull.Value };

    internal static async Task LockTopicsAsync(OwnerTransaction scope, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "SELECT pg_advisory_xact_lock(@key)", ("key", TopicLockKey));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---- The thread and the Administrators' actions -------------------------------------------------------------------

    private sealed record Locked(string ReviewState, long Revision, Guid Submitter);

    private static async Task<Locked?> LockFeedbackAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "SELECT review_state, revision, owner_user_id FROM feedback WHERE id = @id FOR UPDATE", ("id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new(reader.GetString(0), reader.GetInt64(1), reader.GetGuid(2)) : null;
    }

    private static async Task<int> NextSequenceAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "SELECT coalesce(max(sequence), 0) + 1 FROM feedback_review_messages WHERE feedback_id = @id", ("id", id));
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task AppendAsync(OwnerTransaction scope, Guid feedbackId, string kind, Guid? author, string? body,
        string? analysisJson, FeedbackCuratorAccounting? accounting, CancellationToken cancellationToken)
    {
        var sequence = await NextSequenceAsync(scope, feedbackId, cancellationToken);
        if (sequence > FeedbackContract.MaximumThreadMessages)
            throw new FeedbackValidationException("thread_full", "This review thread has reached its message limit.");
        await using var command = Command(scope, """
            INSERT INTO feedback_review_messages (id, feedback_id, sequence, kind, author_user_id, body, analysis, provider_name,
                provider_model, steps, prompt_tokens, completion_tokens)
            VALUES (@id, @feedback, @sequence, @kind, @author, @body, @analysis, @provider, @model, @steps, @prompt, @completion)
            """, ("id", Guid.NewGuid()), ("feedback", feedbackId), ("sequence", sequence), ("kind", kind));
        command.Parameters.Add(Uuid("author", author));
        command.Parameters.Add(Text("body", body));
        command.Parameters.Add(Jsonb("analysis", analysisJson));
        command.Parameters.Add(Text("provider", accounting?.ProviderName));
        command.Parameters.Add(Text("model", accounting?.Model));
        command.Parameters.Add(new NpgsqlParameter("steps", NpgsqlDbType.Integer) { Value = (object?)accounting?.Steps ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("prompt", NpgsqlDbType.Bigint) { Value = (object?)accounting?.PromptTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("completion", NpgsqlDbType.Bigint) { Value = (object?)accounting?.CompletionTokens ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task TouchAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken, string? state = null, Guid? administrator = null)
    {
        await using var command = Command(scope, """
            UPDATE feedback SET revision = revision + 1, updated_at = clock_timestamp(),
                review_state = COALESCE(@state, review_state),
                state_changed_by = CASE WHEN @state IS NOT NULL AND @state <> review_state THEN @administrator ELSE state_changed_by END,
                state_changed_at = CASE WHEN @state IS NOT NULL AND @state <> review_state THEN clock_timestamp() ELSE state_changed_at END
            WHERE id = @id
            """, ("id", id));
        command.Parameters.Add(Text("state", state));
        command.Parameters.Add(Uuid("administrator", administrator));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> RevisionAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "SELECT revision FROM feedback WHERE id = @id", ("id", id));
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Queues a job for a submission, replacing a failed one of the same kind (a pending or running one stays).</summary>
    private static async Task QueueAsync(OwnerTransaction scope, string kind, Guid feedbackId, Guid? requestedBy, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, """
            INSERT INTO feedback_curation_jobs (id, kind, feedback_id, requested_by) VALUES (@id, @kind, @feedback, @by)
            ON CONFLICT (feedback_id, kind) WHERE feedback_id IS NOT NULL DO UPDATE SET state = 'pending', attempts = 0,
                available_at = clock_timestamp(), last_error = NULL, lease_id = NULL, lease_until = NULL, requested_by = EXCLUDED.requested_by
            WHERE feedback_curation_jobs.state = 'failed'
            """, ("id", Guid.NewGuid()), ("kind", kind), ("feedback", feedbackId));
        command.Parameters.Add(Uuid("by", requestedBy));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CancelJobsAsync(OwnerTransaction scope, Guid feedbackId, string[] kinds, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "DELETE FROM feedback_curation_jobs WHERE feedback_id = @id AND kind = ANY(@kinds)", ("id", feedbackId), ("kinds", kinds));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<FeedbackReviewAction> ActAsync(Guid administrator, Guid id, long expectedRevision, CancellationToken cancellationToken,
        Func<OwnerTransaction, Locked, Task<FeedbackReviewAction?>> action, bool topics = false)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        if (topics) await LockTopicsAsync(scope, cancellationToken);
        var locked = await LockFeedbackAsync(scope, id, cancellationToken);
        if (locked is null) return new FeedbackReviewAction.NotFound();
        if (locked.Revision != expectedRevision) return new FeedbackReviewAction.Conflict(locked.Revision);
        if (await action(scope, locked) is { } refused) return refused;
        var revision = await RevisionAsync(scope, id, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return new FeedbackReviewAction.Done(revision);
    }

    private static async Task AuditAsync(OwnerTransaction scope, Guid administrator, string action, Locked locked, object metadata, CancellationToken cancellationToken) =>
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, administrator, action, locked.Submitter, "feedback", "success", metadata, cancellationToken);

    private static FeedbackReviewAction.Refused Frozen(Locked locked) => new("review_closed", locked.ReviewState == "ready"
        ? "This feedback is marked ready. Reopen it to continue the discussion."
        : "This feedback is declined. Reopen it to continue the discussion.");

    /// <summary>
    /// An Administrator's message: the discussion opens (the first one moves the submission to In discussion) and one curator
    /// reply is queued. One reply at a time: a second message waits until the first is answered.
    /// </summary>
    internal Task<FeedbackReviewAction> PostMessageAsync(Guid administrator, Guid id, string text, long expectedRevision, CancellationToken cancellationToken) =>
        ActAsync(administrator, id, expectedRevision, cancellationToken, async (scope, locked) =>
        {
            if (locked.ReviewState is "ready" or "declined") return Frozen(locked);
            await using (var pending = Command(scope, "SELECT state FROM feedback_curation_jobs WHERE feedback_id = @id AND kind = 'reply'", ("id", id)))
                if (await pending.ExecuteScalarAsync(cancellationToken) is string state && state != "failed")
                    return new FeedbackReviewAction.Refused("reply_pending", "The curator is still answering the previous message. Wait for its reply.");
            await AppendAsync(scope, id, "administrator", administrator, text, null, null, cancellationToken);
            // The worker queues triage only for a submission awaiting review; one messaged before its pass reached it would
            // never be triaged. Queued here instead (an existing job, failed ones included, stays), it runs before the reply.
            await using (var triage = Command(scope, """
                INSERT INTO feedback_curation_jobs (id, kind, feedback_id, requested_by)
                SELECT @job, 'triage', @id, @administrator
                WHERE NOT EXISTS (SELECT 1 FROM feedback_review_messages m WHERE m.feedback_id = @id AND m.kind = 'triage')
                ON CONFLICT DO NOTHING
                """, ("job", Guid.NewGuid()), ("id", id), ("administrator", administrator)))
                await triage.ExecuteNonQueryAsync(cancellationToken);
            await QueueAsync(scope, "reply", id, administrator, cancellationToken);
            await TouchAsync(scope, id, cancellationToken, "in_discussion", administrator);
            if (locked.ReviewState != "in_discussion")
                await AuditAsync(scope, administrator, "feedback.review", locked, new { feedbackId = id, previousState = locked.ReviewState, state = "in_discussion" }, cancellationToken);
            return null;
        });

    /// <summary>
    /// Mark ready: freezes the latest curator analysis and the Administrator's direction (verbatim) and queues the overview
    /// step. A reply still pending is withdrawn (its message stays, unanswered). A submission already in a topic keeps it
    /// until the overview step places it again; it takes its topic's decision.
    /// </summary>
    internal Task<FeedbackReviewAction> MarkReadyAsync(Guid administrator, Guid id, string direction, long expectedRevision, CancellationToken cancellationToken) =>
        ActAsync(administrator, id, expectedRevision, cancellationToken, async (scope, locked) =>
        {
            if (locked.ReviewState is "ready" or "declined") return Frozen(locked);
            await CancelJobsAsync(scope, id, ["reply"], cancellationToken);
            await AppendAsync(scope, id, "ready", administrator, direction, null, null, cancellationToken);
            await using (var update = Command(scope, """
                UPDATE feedback f SET admin_direction = @direction, decline_reason = NULL,
                    ready_sequence = (SELECT max(m.sequence) FROM feedback_review_messages m WHERE m.feedback_id = f.id AND m.kind IN ('triage', 'curator')),
                    resolution = (SELECT NULLIF(t.status, 'open') FROM feedback_topic_members tm JOIN feedback_topics t ON t.id = tm.topic_id
                        WHERE tm.feedback_id = f.id),
                    review_state = 'ready', state_changed_by = @administrator, state_changed_at = clock_timestamp(),
                    revision = revision + 1, updated_at = clock_timestamp()
                WHERE id = @id
                """, ("id", id), ("direction", direction), ("administrator", administrator)))
                await update.ExecuteNonQueryAsync(cancellationToken);
            await QueueAsync(scope, "overview", id, administrator, cancellationToken);
            await AuditAsync(scope, administrator, "feedback.review", locked, new { feedbackId = id, previousState = locked.ReviewState, state = "ready" }, cancellationToken);
            return null;
        }, topics: true);

    /// <summary>Decline: never reaches the overview; it leaves its topic, and pending curation for it is withdrawn.</summary>
    internal Task<FeedbackReviewAction> DeclineAsync(Guid administrator, Guid id, string? reason, long expectedRevision, CancellationToken cancellationToken) =>
        ActAsync(administrator, id, expectedRevision, cancellationToken, async (scope, locked) =>
        {
            if (locked.ReviewState == "declined") return Frozen(locked);
            await CancelJobsAsync(scope, id, ["reply", "overview"], cancellationToken);
            await LeaveTopicAsync(scope, id, cancellationToken);
            await AppendAsync(scope, id, "declined", administrator, reason, null, null, cancellationToken);
            await using (var update = Command(scope, """
                UPDATE feedback SET review_state = 'declined', decline_reason = @reason, admin_direction = NULL, ready_sequence = NULL,
                    resolution = NULL, state_changed_by = @administrator, state_changed_at = clock_timestamp(),
                    revision = revision + 1, updated_at = clock_timestamp()
                WHERE id = @id
                """, ("id", id), ("administrator", administrator)))
            {
                update.Parameters.Add(Text("reason", reason));
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await AuditAsync(scope, administrator, "feedback.review", locked, new { feedbackId = id, previousState = locked.ReviewState, state = "declined" }, cancellationToken);
            return null;
        }, topics: true);

    /// <summary>Reopen a ready or declined submission for discussion. A ready one keeps its topic until it is marked ready again.</summary>
    internal Task<FeedbackReviewAction> ReopenAsync(Guid administrator, Guid id, long expectedRevision, CancellationToken cancellationToken) =>
        ActAsync(administrator, id, expectedRevision, cancellationToken, async (scope, locked) =>
        {
            if (locked.ReviewState is not ("ready" or "declined"))
                return new FeedbackReviewAction.Refused("not_closed", "Only feedback marked ready or declined can be reopened.");
            await CancelJobsAsync(scope, id, ["overview"], cancellationToken);
            await AppendAsync(scope, id, "reopened", administrator, null, null, null, cancellationToken);
            await using (var update = Command(scope, """
                UPDATE feedback SET review_state = 'in_discussion', admin_direction = NULL, ready_sequence = NULL, decline_reason = NULL,
                    resolution = NULL, state_changed_by = @administrator, state_changed_at = clock_timestamp(),
                    revision = revision + 1, updated_at = clock_timestamp()
                WHERE id = @id
                """, ("id", id), ("administrator", administrator)))
                await update.ExecuteNonQueryAsync(cancellationToken);
            await AuditAsync(scope, administrator, "feedback.review", locked, new { feedbackId = id, previousState = locked.ReviewState, state = "in_discussion" }, cancellationToken);
            return null;
        });

    internal Task<FeedbackReviewAction> UpdateNoteAsync(Guid administrator, Guid id, string? note, long expectedRevision, CancellationToken cancellationToken) =>
        ActAsync(administrator, id, expectedRevision, cancellationToken, async (scope, locked) =>
        {
            await using var update = Command(scope, "UPDATE feedback SET admin_note = @note, revision = revision + 1, updated_at = clock_timestamp() WHERE id = @id", ("id", id));
            update.Parameters.Add(Text("note", note));
            await update.ExecuteNonQueryAsync(cancellationToken);
            await AuditAsync(scope, administrator, "feedback.note", locked, new { feedbackId = id, cleared = note is null }, cancellationToken);
            return null;
        });

    /// <summary>Runs a failed job again from its first attempt.</summary>
    internal async Task<bool> RetryAsync(Guid administrator, Guid jobId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            UPDATE feedback_curation_jobs SET state = 'pending', attempts = 0, available_at = clock_timestamp(), last_error = NULL,
                requested_by = @administrator
            WHERE id = @id AND state = 'failed'
            """, ("id", jobId), ("administrator", administrator));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Queues a full overview refresh (every open topic is rewritten from its members); one at a time.</summary>
    internal async Task RequestRefreshAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await QueueRefreshAsync(scope, null, administrator, cancellationToken);
    }

    // ---- Reads for the pages --------------------------------------------------------------------------------------------

    private static FeedbackReviewMessage ReadMessage(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
        reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.IsDBNull(11) ? null : reader.GetInt64(11),
        reader.GetFieldValue<DateTimeOffset>(12));

    private const string MessageColumns = """
        m.id, m.sequence, m.kind, m.author_user_id, u.display_name, m.body, m.analysis::text, m.provider_name, m.provider_model,
        m.steps, m.prompt_tokens, m.completion_tokens, m.created_at
        """;

    private static FeedbackCurationJob ReadJob(DbDataReader reader, int at = 0) => new(
        reader.GetGuid(at), reader.GetString(at + 1), reader.IsDBNull(at + 2) ? null : reader.GetGuid(at + 2),
        reader.IsDBNull(at + 3) ? null : reader.GetGuid(at + 3), reader.GetString(at + 4), reader.GetInt32(at + 5),
        reader.GetFieldValue<DateTimeOffset>(at + 6), reader.IsDBNull(at + 7) ? null : reader.GetString(at + 7),
        reader.IsDBNull(at + 8) ? null : reader.GetGuid(at + 8), reader.IsDBNull(at + 9) ? null : reader.GetGuid(at + 9));

    private const string JobColumns = "j.id, j.kind, j.feedback_id, j.topic_id, j.state, j.attempts, j.available_at, j.last_error, j.lease_id, j.requested_by";

    internal sealed record Review(IReadOnlyList<FeedbackReviewMessage> Messages, IReadOnlyList<FeedbackCurationJob> Jobs, Guid? TopicId, string? TopicTitle,
        string? Direction, string? DeclineReason, int? ReadySequence, long Revision);

    /// <summary>
    /// A submission's thread, its curation jobs and its topic, with the revision they belong to (one snapshot, so an action
    /// taken on what the Administrator read is refused if a reply landed since); null when the caller cannot read it.
    /// </summary>
    internal async Task<Review?> ReviewAsync(Guid administrator, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        await using var command = Command(scope, $"""
            SELECT f.admin_direction, f.decline_reason, f.ready_sequence, tm.topic_id, v.content->>'title', f.revision
            FROM feedback f
            LEFT JOIN feedback_topic_members tm ON tm.feedback_id = f.id
            LEFT JOIN feedback_topics t ON t.id = tm.topic_id
            LEFT JOIN feedback_topic_versions v ON v.topic_id = t.id AND v.version = t.current_version
            WHERE f.id = @id;
            SELECT {MessageColumns} FROM feedback_review_messages m LEFT JOIN users u ON u.id = m.author_user_id
            WHERE m.feedback_id = @id ORDER BY m.sequence;
            SELECT {JobColumns} FROM feedback_curation_jobs j WHERE j.feedback_id = @id ORDER BY j.created_at;
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var direction = reader.IsDBNull(0) ? null : reader.GetString(0);
        var reason = reader.IsDBNull(1) ? null : reader.GetString(1);
        int? ready = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        Guid? topic = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        var title = reader.IsDBNull(4) ? null : reader.GetString(4);
        var revision = reader.GetInt64(5);
        await reader.NextResultAsync(cancellationToken);
        var messages = new List<FeedbackReviewMessage>();
        while (await reader.ReadAsync(cancellationToken)) messages.Add(ReadMessage(reader));
        await reader.NextResultAsync(cancellationToken);
        var jobs = new List<FeedbackCurationJob>();
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(ReadJob(reader));
        return new(messages, jobs, topic, title, direction, reason, ready, revision);
    }

    internal sealed record Counts(long AwaitingReview, long InDiscussion, long Ready, long Declined, long Topics, long FailedJobs, long PendingJobs);

    internal async Task<Counts> CountsAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            SELECT count(*) FILTER (WHERE review_state = 'awaiting_review'), count(*) FILTER (WHERE review_state = 'in_discussion'),
                   count(*) FILTER (WHERE review_state = 'ready'), count(*) FILTER (WHERE review_state = 'declined'),
                   (SELECT count(*) FROM feedback_topics WHERE retired_at IS NULL),
                   (SELECT count(*) FROM feedback_curation_jobs WHERE state = 'failed'),
                   (SELECT count(*) FROM feedback_curation_jobs WHERE state <> 'failed')
            FROM feedback
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6));
    }

    // ---- Topics --------------------------------------------------------------------------------------------------------

    private static async Task<List<FeedbackTopicRecord>> ReadTopicsAsync(OwnerTransaction scope, string where, CancellationToken cancellationToken,
        params (string Name, object? Value)[] values)
    {
        await using var command = Command(scope, $"""
            SELECT t.id, t.status, t.current_version, v.content::text, v.member_ids, t.revision, t.created_at, t.updated_at, t.retired_at, t.merged_into
            FROM feedback_topics t JOIN feedback_topic_versions v ON v.topic_id = t.id AND v.version = t.current_version
            WHERE {where} ORDER BY t.created_at, t.id;
            SELECT tm.topic_id, f.id, f.category, left(f.body, 280), f.admin_direction, tm.contribution, u.display_name,
                (SELECT count(*)::integer FROM feedback_screenshots s WHERE s.feedback_id = f.id), f.created_at, tm.joined_at
            FROM feedback_topic_members tm JOIN feedback_topics t ON t.id = tm.topic_id JOIN feedback f ON f.id = tm.feedback_id
            JOIN users u ON u.id = f.owner_user_id
            WHERE {where} ORDER BY f.created_at, f.id;
            """, values);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(Guid Id, string Status, int Version, string Content, Guid[] Members, long Revision, DateTimeOffset Created, DateTimeOffset Updated, DateTimeOffset? Retired, Guid? Merged)>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetFieldValue<Guid[]>(4), reader.GetInt64(5),
                reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8), reader.IsDBNull(9) ? null : reader.GetGuid(9)));
        await reader.NextResultAsync(cancellationToken);
        var members = new Dictionary<Guid, List<FeedbackTopicMember>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var topic = reader.GetGuid(0);
            if (!members.TryGetValue(topic, out var list)) members[topic] = list = [];
            list.Add(new(reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.GetInt32(7),
                reader.GetFieldValue<DateTimeOffset>(8), reader.GetFieldValue<DateTimeOffset>(9)));
        }
        return rows.Select(row => new FeedbackTopicRecord(row.Id, row.Status, row.Version, (JsonObject)JsonNode.Parse(row.Content)!, row.Members,
            members.GetValueOrDefault(row.Id) ?? [], row.Revision, row.Created, row.Updated, row.Retired, row.Merged)).ToList();
    }

    internal async Task<IReadOnlyList<FeedbackTopicRecord>> TopicsAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        return await ReadTopicsAsync(scope, "t.retired_at IS NULL", cancellationToken);
    }

    internal async Task<(FeedbackTopicRecord Topic, IReadOnlyList<FeedbackTopicVersion> Versions)?> TopicAsync(Guid administrator, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        var topic = (await ReadTopicsAsync(scope, "t.id = @id", cancellationToken, ("id", id))).SingleOrDefault();
        if (topic is null) return null;
        await using var command = Command(scope, """
            SELECT version, origin, content::text, member_ids, feedback_id, created_at FROM feedback_topic_versions
            WHERE topic_id = @id ORDER BY version DESC
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new List<FeedbackTopicVersion>();
        while (await reader.ReadAsync(cancellationToken))
            versions.Add(new(reader.GetInt32(0), reader.GetString(1), (JsonObject)JsonNode.Parse(reader.GetString(2))!, reader.GetFieldValue<Guid[]>(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5)));
        return (topic, versions);
    }

    internal abstract record TopicAction
    {
        internal sealed record Done : TopicAction;
        internal sealed record NotFound : TopicAction;
        internal sealed record Conflict(long CurrentRevision) : TopicAction;
        internal sealed record Refused(string Code, string Message) : TopicAction;
    }

    /// <summary>An Administrator's decision on a topic, copied onto every ready member (open clears it). Never automatic.</summary>
    internal async Task<TopicAction> SetTopicStatusAsync(Guid administrator, Guid id, string status, long expectedRevision, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        await LockTopicsAsync(scope, cancellationToken);
        await using (var current = Command(scope, "SELECT revision, retired_at IS NOT NULL, status FROM feedback_topics WHERE id = @id FOR UPDATE", ("id", id)))
        await using (var reader = await current.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return new TopicAction.NotFound();
            if (reader.GetInt64(0) != expectedRevision) return new TopicAction.Conflict(reader.GetInt64(0));
            if (reader.GetBoolean(1)) return new TopicAction.Refused("topic_retired", "This topic was merged or emptied; change the topic it went into.");
        }
        await using (var update = Command(scope, """
            UPDATE feedback_topics SET status = @status, status_changed_by = @administrator, status_changed_at = clock_timestamp(),
                revision = revision + 1, updated_at = clock_timestamp() WHERE id = @id;
            UPDATE feedback f SET resolution = NULLIF(@status, 'open'), revision = revision + 1, updated_at = clock_timestamp()
            FROM feedback_topic_members tm WHERE tm.topic_id = @id AND tm.feedback_id = f.id AND f.review_state = 'ready'
                AND f.resolution IS DISTINCT FROM NULLIF(@status, 'open');
            """, ("id", id), ("status", status), ("administrator", administrator)))
            await update.ExecuteNonQueryAsync(cancellationToken);
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, administrator, "feedback.topic_status", null, "feedback", "success",
            new { topicId = id, status }, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return new TopicAction.Done();
    }

    /// <summary>
    /// Merges topics into one: their members move, the sources are retired (kept with their history), and the target is
    /// rewritten from all its members by a queued refresh. Moved ready members take the target's decision.
    /// </summary>
    internal async Task<TopicAction> MergeTopicsAsync(Guid administrator, Guid target, IReadOnlyList<Guid> sources, CancellationToken cancellationToken)
    {
        if (sources.Count is 0 or > 50 || sources.Contains(target) || sources.Distinct().Count() != sources.Count)
            return new TopicAction.Refused("invalid_merge", "Choose one to fifty other topics to merge into this one.");
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        await LockTopicsAsync(scope, cancellationToken);
        await using (var check = Command(scope, "SELECT count(*) FROM feedback_topics WHERE id = ANY(@ids) AND retired_at IS NULL",
            ("ids", sources.Append(target).Select(id => (Guid?)id).ToArray())))
            if ((long)(await check.ExecuteScalarAsync(cancellationToken))! != sources.Count + 1) return new TopicAction.NotFound();
        await using (var merge = Command(scope, """
            UPDATE feedback_topic_members SET topic_id = @target WHERE topic_id = ANY(@sources);
            UPDATE feedback_topics SET retired_at = clock_timestamp(), merged_into = @target, revision = revision + 1, updated_at = clock_timestamp()
            WHERE id = ANY(@sources);
            UPDATE feedback_topics SET revision = revision + 1, updated_at = clock_timestamp() WHERE id = @target;
            UPDATE feedback f SET resolution = NULLIF(t.status, 'open'), revision = f.revision + 1, updated_at = clock_timestamp()
            FROM feedback_topic_members tm JOIN feedback_topics t ON t.id = tm.topic_id
            WHERE tm.topic_id = @target AND tm.feedback_id = f.id AND f.review_state = 'ready'
                AND f.resolution IS DISTINCT FROM NULLIF(t.status, 'open');
            """, ("target", target), ("sources", sources.Select(id => (Guid?)id).ToArray())))
            await merge.ExecuteNonQueryAsync(cancellationToken);
        await QueueRefreshAsync(scope, target, administrator, cancellationToken);
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, administrator, "feedback.topic_merge", null, "feedback", "success",
            new { topicId = target, merged = sources }, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return new TopicAction.Done();
    }

    /// <summary>
    /// Splits submissions off a topic into a new one, which starts as a copy of the topic and is rewritten from its own
    /// members by a queued refresh, as is the remainder. The new topic is open, so the moved submissions' decision clears.
    /// </summary>
    internal async Task<(TopicAction Result, Guid? Created)> SplitTopicAsync(Guid administrator, Guid id, IReadOnlyList<Guid> feedbackIds, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        await LockTopicsAsync(scope, cancellationToken);
        var topic = (await ReadTopicsAsync(scope, "t.id = @id AND t.retired_at IS NULL", cancellationToken, ("id", id))).SingleOrDefault();
        if (topic is null) return (new TopicAction.NotFound(), null);
        var members = topic.Members.Select(member => member.FeedbackId).ToHashSet();
        if (feedbackIds.Count == 0 || feedbackIds.Distinct().Count() != feedbackIds.Count || !feedbackIds.All(members.Contains) || feedbackIds.Count == members.Count)
            return (new TopicAction.Refused("invalid_split", "Choose some, but not all, of this topic's submissions to split off."), null);
        var created = Guid.NewGuid();
        var moved = feedbackIds.Select(value => (Guid?)value).ToArray();
        await using (var split = Command(scope, """
            INSERT INTO feedback_topics (id) VALUES (@created);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin, created_by)
            VALUES (@created, 1, @content, @moved, 'split', @administrator);
            UPDATE feedback_topic_members SET topic_id = @created WHERE feedback_id = ANY(@moved);
            UPDATE feedback SET resolution = NULL, revision = revision + 1, updated_at = clock_timestamp()
            WHERE id = ANY(@moved) AND resolution IS NOT NULL;
            UPDATE feedback_topics SET revision = revision + 1, updated_at = clock_timestamp() WHERE id = @id;
            """, ("created", created), ("moved", moved), ("administrator", administrator), ("id", id)))
        {
            split.Parameters.Add(Jsonb("content", topic.Content.ToJsonString()));
            await split.ExecuteNonQueryAsync(cancellationToken);
        }
        await QueueRefreshAsync(scope, id, administrator, cancellationToken);
        await QueueRefreshAsync(scope, created, administrator, cancellationToken);
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, administrator, "feedback.topic_split", null, "feedback", "success",
            new { topicId = id, created, moved = feedbackIds }, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return (new TopicAction.Done(), created);
    }

    /// <summary>Queues a topic's rewrite, or with no topic the full refresh; a failed one is replaced, a queued one stays.</summary>
    private static async Task QueueRefreshAsync(OwnerTransaction scope, Guid? topic, Guid? requestedBy, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, """
            INSERT INTO feedback_curation_jobs (id, kind, topic_id, requested_by) VALUES (@id, 'refresh', @topic, @by)
            ON CONFLICT (COALESCE(topic_id, '00000000-0000-0000-0000-000000000000'::uuid)) WHERE kind = 'refresh'
            DO UPDATE SET state = 'pending', attempts = 0, available_at = clock_timestamp(), last_error = NULL
            WHERE feedback_curation_jobs.state = 'failed'
            """, ("id", Guid.NewGuid()));
        command.Parameters.Add(Uuid("topic", topic));
        command.Parameters.Add(Uuid("by", requestedBy));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A submission leaves its topic; a topic left without members is retired (kept with its history).</summary>
    private static async Task LeaveTopicAsync(OwnerTransaction scope, Guid feedbackId, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, """
            WITH left_topic AS (DELETE FROM feedback_topic_members WHERE feedback_id = @id RETURNING topic_id)
            UPDATE feedback_topics t SET retired_at = clock_timestamp(), revision = revision + 1, updated_at = clock_timestamp()
            FROM left_topic WHERE t.id = left_topic.topic_id
                AND NOT EXISTS (SELECT 1 FROM feedback_topic_members m WHERE m.topic_id = t.id AND m.feedback_id <> @id);
            """, ("id", feedbackId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---- The worker's side --------------------------------------------------------------------------------------------

    /// <summary>
    /// Makes the durable work visible: a triage job for every submission awaiting review that has none and no triage yet,
    /// and a running job whose lease lapsed (a stop or crash) back to pending. A failed rewrite of a topic retired since goes:
    /// no page offers its Retry, so it would be reported as failed for good.
    /// </summary>
    internal async Task<int> EnqueueDueAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            UPDATE feedback_curation_jobs SET state = 'pending', lease_id = NULL, lease_until = NULL, available_at = clock_timestamp()
            WHERE state = 'running' AND lease_until < clock_timestamp();
            DELETE FROM feedback_curation_jobs j USING feedback_topics t
            WHERE j.state = 'failed' AND j.topic_id = t.id AND t.retired_at IS NOT NULL;
            INSERT INTO feedback_curation_jobs (id, kind, feedback_id)
            SELECT gen_random_uuid(), 'triage', f.id FROM feedback f
            WHERE f.review_state = 'awaiting_review'
              AND NOT EXISTS (SELECT 1 FROM feedback_review_messages m WHERE m.feedback_id = f.id AND m.kind = 'triage')
            ON CONFLICT DO NOTHING;
            """);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The next due job, leased: replies first (an Administrator is waiting), then overview placement, triage, refresh. A
    /// reply waits while its submission's triage is still queued or running, so the triage stays the thread's first analysis
    /// and the reply (the Administrator's direction applied) the latest; a failed triage no longer holds it.
    /// </summary>
    internal async Task<FeedbackCurationJob?> ClaimAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, $"""
            UPDATE feedback_curation_jobs j SET state = 'running', lease_id = gen_random_uuid(), lease_until = clock_timestamp() + @lease,
                attempts = j.attempts + 1
            WHERE j.id = (SELECT due.id FROM feedback_curation_jobs due WHERE due.state = 'pending' AND due.available_at <= clock_timestamp()
                AND NOT (due.kind = 'reply' AND EXISTS (SELECT 1 FROM feedback_curation_jobs triage
                    WHERE triage.feedback_id = due.feedback_id AND triage.kind = 'triage' AND triage.state <> 'failed'))
                ORDER BY CASE due.kind WHEN 'reply' THEN 0 WHEN 'overview' THEN 1 WHEN 'triage' THEN 2 ELSE 3 END, due.available_at, due.id
                LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING {JobColumns}
            """, ("lease", Lease));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    /// <summary>Back to pending without counting the attempt: the provider is down or busy, not the job at fault.</summary>
    internal async Task DeferAsync(Guid administrator, FeedbackCurationJob job, TimeSpan delay, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            UPDATE feedback_curation_jobs SET state = 'pending', lease_id = NULL, lease_until = NULL, attempts = greatest(attempts - 1, 0),
                available_at = clock_timestamp() + @delay
            WHERE id = @id AND lease_id = @lease
            """, ("id", job.Id), ("lease", job.LeaseId), ("delay", delay));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A failed attempt: retried with backoff, then left failed (with its error) for an Administrator's Retry.</summary>
    internal async Task<bool> FailAsync(Guid administrator, FeedbackCurationJob job, string error, CancellationToken cancellationToken)
    {
        var final = job.Attempts >= MaximumAttempts;
        var delay = final ? TimeSpan.Zero : Backoff[Math.Clamp(job.Attempts - 1, 0, Backoff.Length - 1)];
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            UPDATE feedback_curation_jobs SET state = CASE WHEN @final THEN 'failed' ELSE 'pending' END, lease_id = NULL, lease_until = NULL,
                last_error = @error, available_at = clock_timestamp() + @delay
            WHERE id = @id AND lease_id = @lease
            """, ("id", job.Id), ("lease", job.LeaseId), ("final", final), ("error", TextBounds.BoundDiagnostic(error, 1000)), ("delay", delay));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return final;
    }

    /// <summary>Ends the job inside the transaction that writes its result; false when it was withdrawn meanwhile.</summary>
    private static async Task<bool> RetireJobAsync(OwnerTransaction scope, FeedbackCurationJob job, CancellationToken cancellationToken)
    {
        await using var command = Command(scope, "DELETE FROM feedback_curation_jobs WHERE id = @id AND lease_id = @lease", ("id", job.Id), ("lease", job.LeaseId));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal async Task DiscardAsync(Guid administrator, FeedbackCurationJob job, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await RetireJobAsync(scope, job, cancellationToken);
    }

    /// <summary>Posts a triage or a reply into the thread. A withdrawn job (Mark ready or Decline meanwhile) writes nothing.</summary>
    internal async Task<bool> CompleteAnalysisAsync(Guid administrator, FeedbackCurationJob job, FeedbackCurationOutput.Analysis analysis,
        FeedbackCuratorAccounting accounting, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        if (await LockFeedbackAsync(scope, job.FeedbackId!.Value, cancellationToken) is null || !await RetireJobAsync(scope, job, cancellationToken)) return false;
        await AppendAsync(scope, job.FeedbackId.Value, job.Kind == "triage" ? "triage" : "curator", null, analysis.Reply,
            analysis.Value.ToJsonString(), accounting, cancellationToken);
        await TouchAsync(scope, job.FeedbackId.Value, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Places a ready submission in the overview: a new version of the topic it joined (or a new topic), its membership with
    /// what it contributed, and the topic's decision. Written only while the submission is still ready and the job current.
    /// </summary>
    internal async Task<bool> CompleteOverviewAsync(Guid administrator, FeedbackCurationJob job, FeedbackCurationOutput.Overview overview,
        CancellationToken cancellationToken)
    {
        var feedbackId = job.FeedbackId!.Value;
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        await LockTopicsAsync(scope, cancellationToken);
        var locked = await LockFeedbackAsync(scope, feedbackId, cancellationToken);
        if (locked is null || locked.ReviewState != "ready" || !await RetireJobAsync(scope, job, cancellationToken)) return false;
        Guid topicId;
        int version;
        if (overview.Join)
        {
            topicId = overview.TopicId!.Value;
            await using var current = Command(scope, "SELECT current_version FROM feedback_topics WHERE id = @id AND retired_at IS NULL FOR UPDATE", ("id", topicId));
            if (await current.ExecuteScalarAsync(cancellationToken) is not int at)
                throw new FeedbackCurationRetryException("The topic it joined was merged or emptied meanwhile.");
            version = at + 1;
        }
        else
        {
            topicId = Guid.NewGuid();
            version = 1;
            await using var create = Command(scope, "INSERT INTO feedback_topics (id) VALUES (@id)", ("id", topicId));
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        // Its previous topic (when reopened and placed elsewhere) loses it; the membership is then (re)written here.
        await using (var previous = Command(scope, "SELECT topic_id FROM feedback_topic_members WHERE feedback_id = @id", ("id", feedbackId)))
            if (await previous.ExecuteScalarAsync(cancellationToken) is Guid old && old != topicId)
                await LeaveTopicAsync(scope, feedbackId, cancellationToken);
        await using (var write = Command(scope, """
            INSERT INTO feedback_topic_members (feedback_id, topic_id, contribution) VALUES (@feedback, @topic, @contribution)
            ON CONFLICT (feedback_id) DO UPDATE SET topic_id = EXCLUDED.topic_id, contribution = EXCLUDED.contribution, joined_at = clock_timestamp();
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin, feedback_id)
            VALUES (@topic, @version, @content, ARRAY(SELECT feedback_id FROM feedback_topic_members WHERE topic_id = @topic ORDER BY feedback_id),
                @origin, @feedback);
            UPDATE feedback_topics SET current_version = @version, revision = revision + 1, updated_at = clock_timestamp() WHERE id = @topic;
            UPDATE feedback f SET resolution = NULLIF(t.status, 'open'), revision = f.revision + 1, updated_at = clock_timestamp()
            FROM feedback_topics t WHERE t.id = @topic AND f.id = @feedback;
            """, ("feedback", feedbackId), ("topic", topicId), ("contribution", overview.Contribution), ("version", version),
            ("origin", overview.Join ? "joined" : "created")))
        {
            write.Parameters.Add(Jsonb("content", overview.Topic.ToJsonString()));
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        await scope.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>A refreshed topic: a new version written from the members the curator was given (still stale if they changed).</summary>
    internal async Task<bool> CompleteRefreshAsync(Guid administrator, FeedbackCurationJob job, Guid topicId, JsonObject content,
        IReadOnlyCollection<Guid> members, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        await LockTopicsAsync(scope, cancellationToken);
        if (!await RetireJobAsync(scope, job, cancellationToken)) return false;
        await using (var current = Command(scope, "SELECT current_version FROM feedback_topics WHERE id = @id AND retired_at IS NULL FOR UPDATE", ("id", topicId)))
        {
            if (await current.ExecuteScalarAsync(cancellationToken) is not int version) { await scope.CommitAsync(cancellationToken); return false; }
            await using var write = Command(scope, """
                INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES (@topic, @version, @content, @members, 'refreshed');
                UPDATE feedback_topics SET current_version = @version, revision = revision + 1, updated_at = clock_timestamp() WHERE id = @topic;
                """, ("topic", topicId), ("version", version + 1), ("members", members.OrderBy(id => id).Select(id => (Guid?)id).ToArray()));
            write.Parameters.Add(Jsonb("content", content.ToJsonString()));
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        await scope.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>A full refresh fans out into one refresh job per open topic.</summary>
    internal async Task<int> FanOutRefreshAsync(Guid administrator, FeedbackCurationJob job, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        if (!await RetireJobAsync(scope, job, cancellationToken)) return 0;
        await using var command = Command(scope, """
            INSERT INTO feedback_curation_jobs (id, kind, topic_id, requested_by)
            SELECT gen_random_uuid(), 'refresh', t.id, @by FROM feedback_topics t WHERE t.retired_at IS NULL
            ON CONFLICT (COALESCE(topic_id, '00000000-0000-0000-0000-000000000000'::uuid)) WHERE kind = 'refresh'
            DO UPDATE SET state = 'pending', attempts = 0, available_at = clock_timestamp(), last_error = NULL
            WHERE feedback_curation_jobs.state = 'failed'
            """);
        command.Parameters.Add(Uuid("by", job.RequestedBy));
        var queued = await command.ExecuteNonQueryAsync(cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return queued;
    }

    /// <summary>At idle: a refresh for every open topic whose members changed since its current version (merge, split, leave).</summary>
    internal async Task<int> EnqueueStaleRefreshesAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            INSERT INTO feedback_curation_jobs (id, kind, topic_id)
            SELECT gen_random_uuid(), 'refresh', t.id FROM feedback_topics t
            JOIN feedback_topic_versions v ON v.topic_id = t.id AND v.version = t.current_version
            WHERE t.retired_at IS NULL
              AND v.member_ids IS DISTINCT FROM ARRAY(SELECT m.feedback_id FROM feedback_topic_members m WHERE m.topic_id = t.id ORDER BY m.feedback_id)
            ON CONFLICT DO NOTHING
            """);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<bool> HasPendingAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, "SELECT EXISTS (SELECT 1 FROM feedback_curation_jobs WHERE state <> 'failed')");
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // ---- What the curator reads ---------------------------------------------------------------------------------------

    internal async Task<FeedbackCurationSubject?> SubjectAsync(Guid administrator, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, $"""
            SELECT f.category, f.body, f.context::text, f.created_at, f.review_state, f.admin_direction, f.ready_sequence,
                (SELECT topic_id FROM feedback_topic_members tm WHERE tm.feedback_id = f.id)
            FROM feedback f WHERE f.id = @id;
            SELECT id, ordinal, width, height, byte_length FROM feedback_screenshots WHERE feedback_id = @id ORDER BY ordinal;
            SELECT {MessageColumns} FROM feedback_review_messages m LEFT JOIN users u ON u.id = m.author_user_id
            WHERE m.feedback_id = @id ORDER BY m.sequence;
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var (category, body, context, created, state, direction, ready, topic) = (reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? (int?)null : reader.GetInt32(6),
            reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7));
        await reader.NextResultAsync(cancellationToken);
        var screenshots = new List<FeedbackScreenshotRecord>();
        while (await reader.ReadAsync(cancellationToken))
            screenshots.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        await reader.NextResultAsync(cancellationToken);
        var thread = new List<FeedbackReviewMessage>();
        while (await reader.ReadAsync(cancellationToken)) thread.Add(ReadMessage(reader));
        return new(id, category, body, context, created, state, direction, ready, screenshots, thread, topic);
    }

    internal async Task<byte[]?> ScreenshotAsync(Guid administrator, Guid feedbackId, int ordinal, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, "SELECT content FROM feedback_screenshots WHERE feedback_id = @id AND ordinal = @ordinal", ("id", feedbackId), ("ordinal", ordinal));
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    internal sealed record FeedbackBrief(Guid Id, string Category, string ReviewState, DateTimeOffset CreatedAt, string Excerpt, string? Summary, Guid? TopicId);

    private const string BriefColumns = """
        f.id, f.category, f.review_state, f.created_at, left(f.body, @excerpt),
        (SELECT m.analysis->>'summary' FROM feedback_review_messages m WHERE m.feedback_id = f.id AND m.analysis IS NOT NULL ORDER BY m.sequence DESC LIMIT 1),
        (SELECT tm.topic_id FROM feedback_topic_members tm WHERE tm.feedback_id = f.id)
        """;

    private static FeedbackBrief ReadBrief(DbDataReader reader) => new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
        reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetGuid(6));

    private static async Task<List<FeedbackBrief>> BriefsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var result = new List<FeedbackBrief>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadBrief(reader));
        return result;
    }

    /// <summary>Other submissions matching words of the query (PostgreSQL full-text search, then a substring match).</summary>
    internal async Task<IReadOnlyList<FeedbackBrief>> SearchFeedbackAsync(Guid administrator, string query, Guid exclude, int limit, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, $"""
            SELECT {BriefColumns} FROM feedback f
            WHERE f.id <> @exclude AND (to_tsvector('english', f.body) @@ websearch_to_tsquery('english', @query)
                OR strpos(lower(f.body), lower(@query)) > 0)
            ORDER BY ts_rank(to_tsvector('english', f.body), websearch_to_tsquery('english', @query)) DESC, f.created_at DESC
            LIMIT @limit
            """, ("exclude", exclude), ("query", query), ("limit", limit), ("excerpt", 300));
        return await BriefsAsync(command, cancellationToken);
    }

    internal async Task<(FeedbackBrief Brief, string Body, string? Direction)?> FeedbackAsync(Guid administrator, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, $"SELECT {BriefColumns}, left(f.body, 4000), f.admin_direction FROM feedback f WHERE f.id = @id", ("id", id), ("excerpt", 300));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (ReadBrief(reader), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    /// <summary>The nearest other submissions in the current embedding space.</summary>
    internal async Task<IReadOnlyList<FeedbackBrief>> SimilarFeedbackAsync(Guid administrator, Guid id, byte[] fingerprint, int limit, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, $"""
            SELECT {BriefColumns} FROM feedback_embeddings mine
            JOIN feedback_embeddings other ON other.fingerprint = mine.fingerprint AND other.feedback_id <> mine.feedback_id
            JOIN feedback f ON f.id = other.feedback_id
            WHERE mine.feedback_id = @id AND mine.fingerprint = @fingerprint
            ORDER BY other.embedding OPERATOR(public.<=>) mine.embedding, f.id
            LIMIT @limit
            """, ("id", id), ("fingerprint", fingerprint), ("limit", limit), ("excerpt", 300));
        return await BriefsAsync(command, cancellationToken);
    }

    internal sealed record TopicBrief(Guid Id, string Title, string Status, int Reports, string Description);

    /// <summary>Open topics ranked by their closest member to this submission in the current embedding space.</summary>
    internal async Task<IReadOnlyList<TopicBrief>> SimilarTopicsAsync(Guid administrator, Guid id, byte[] fingerprint, int limit, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            SELECT t.id, v.content->>'title', t.status, (SELECT count(*)::integer FROM feedback_topic_members c WHERE c.topic_id = t.id),
                left(v.content->>'description', 600)
            FROM feedback_embeddings mine
            JOIN feedback_embeddings other ON other.fingerprint = mine.fingerprint AND other.feedback_id <> mine.feedback_id
            JOIN feedback_topic_members tm ON tm.feedback_id = other.feedback_id
            JOIN feedback_topics t ON t.id = tm.topic_id AND t.retired_at IS NULL
            JOIN feedback_topic_versions v ON v.topic_id = t.id AND v.version = t.current_version
            WHERE mine.feedback_id = @id AND mine.fingerprint = @fingerprint
            GROUP BY t.id, v.content, t.status
            ORDER BY min(other.embedding OPERATOR(public.<=>) mine.embedding), t.id
            LIMIT @limit
            """, ("id", id), ("fingerprint", fingerprint), ("limit", limit));
        return await TopicBriefsAsync(command, cancellationToken);
    }

    private static async Task<List<TopicBrief>> TopicBriefsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var result = new List<TopicBrief>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
        return result;
    }

    /// <summary>Open topics, optionally those whose title or description contain the query.</summary>
    internal async Task<IReadOnlyList<TopicBrief>> ListTopicsAsync(Guid administrator, string? query, int limit, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            SELECT t.id, v.content->>'title', t.status, (SELECT count(*)::integer FROM feedback_topic_members c WHERE c.topic_id = t.id),
                left(v.content->>'description', 600)
            FROM feedback_topics t JOIN feedback_topic_versions v ON v.topic_id = t.id AND v.version = t.current_version
            WHERE t.retired_at IS NULL AND (@query::text IS NULL OR strpos(lower(v.content->>'title' || ' ' || (v.content->>'description')), lower(@query)) > 0)
            ORDER BY t.updated_at DESC, t.id LIMIT @limit
            """, ("limit", limit));
        command.Parameters.Add(Text("query", query));
        return await TopicBriefsAsync(command, cancellationToken);
    }

    internal async Task<FeedbackTopicRecord?> OpenTopicAsync(Guid administrator, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        return (await ReadTopicsAsync(scope, "t.id = @id AND t.retired_at IS NULL", cancellationToken, ("id", id))).SingleOrDefault();
    }

    /// <summary>Every open topic's members, for validating where a submission may join.</summary>
    internal async Task<IReadOnlyDictionary<Guid, IReadOnlySet<Guid>>> OpenTopicMembersAsync(Guid administrator, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            SELECT t.id, ARRAY(SELECT m.feedback_id FROM feedback_topic_members m WHERE m.topic_id = t.id) FROM feedback_topics t WHERE t.retired_at IS NULL
            """);
        var result = new Dictionary<Guid, IReadOnlySet<Guid>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetGuid(0)] = reader.GetFieldValue<Guid[]>(1).ToHashSet();
        return result;
    }

    internal async Task<bool> HasEmbeddingAsync(Guid administrator, Guid id, byte[] fingerprint, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, "SELECT EXISTS (SELECT 1 FROM feedback_embeddings WHERE feedback_id = @id AND fingerprint = @fingerprint)",
            ("id", id), ("fingerprint", fingerprint));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task StoreEmbeddingAsync(Guid administrator, Guid id, byte[] fingerprint, float[] vector, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, administrator, cancellationToken);
        await using var command = Command(scope, """
            INSERT INTO feedback_embeddings (feedback_id, fingerprint, dimensions, embedding) VALUES (@id, @fingerprint, @dimensions, @embedding::public.vector)
            ON CONFLICT (feedback_id) DO UPDATE SET fingerprint = EXCLUDED.fingerprint, dimensions = EXCLUDED.dimensions,
                embedding = EXCLUDED.embedding, created_at = clock_timestamp()
            """, ("id", id), ("fingerprint", fingerprint), ("dimensions", vector.Length),
            ("embedding", "[" + string.Join(",", vector.Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "]"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>A result that could not be written for a reason that may pass (the topic it joined changed meanwhile).</summary>
internal sealed class FeedbackCurationRetryException(string message) : Exception(message);
