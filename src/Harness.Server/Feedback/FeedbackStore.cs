using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

internal sealed record FeedbackScreenshotRecord(Guid Id, int Ordinal, int Width, int Height, int ByteLength);

/// <summary>
/// One submission as a list shows it: the body only as an excerpt. The curation fields (the latest analysis's verdict and
/// summary, the pending or failed job) are read under row-level security, so they are null in a submitter's transaction.
/// </summary>
internal sealed record FeedbackSummaryRecord(
    Guid Id, Guid OwnerUserId, string SubmitterName, string SubmitterUsername, string Category, string Excerpt, string ReviewState,
    string? Resolution, string SubmitterStatus, int ScreenshotCount, long Revision, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? Verdict, string? CurationSummary, string? JobKind, string? JobState, Guid? TopicId);

internal sealed record FeedbackDetailRecord(
    FeedbackSummaryRecord Summary, string Body, string? ContextJson, string? AdminNote, string? StateChangedByName,
    DateTimeOffset? StateChangedAt, IReadOnlyList<FeedbackScreenshotRecord> Screenshots);

internal sealed record FeedbackPage(IReadOnlyList<FeedbackSummaryRecord> Items, Guid? NextBefore);

internal sealed record FeedbackScreenshotUpload(byte[] Content, int Width, int Height);

internal abstract record FeedbackSubmission
{
    internal sealed record Created(FeedbackDetailRecord Feedback) : FeedbackSubmission;
    internal sealed record RateLimited(TimeSpan RetryAfter) : FeedbackSubmission;
    /// <summary>The account's stored screenshots plus these would pass <see cref="FeedbackContract.ScreenshotBudgetBytes"/>.</summary>
    internal sealed record OverBudget(long StoredBytes) : FeedbackSubmission;
}

/// <summary>
/// Feedback rows (docs/design/feedback.md). Every statement runs in the caller's own owner transaction, so row-level
/// security decides what a User or an Administrator sees; the admin routes add the role gate in front of it. The review
/// workflow and curation are <see cref="FeedbackCurationStore"/>'s.
/// </summary>
internal sealed class FeedbackStore(IConfiguration configuration)
{
    private const int ExcerptLength = 280;

    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private static readonly string SummaryColumns = $"""
        f.id, f.owner_user_id, u.display_name, u.username, f.category, left(f.body, {ExcerptLength}), f.review_state, f.resolution,
        {FeedbackContract.SubmitterStatusSql("f")},
        (SELECT count(*)::integer FROM feedback_screenshots s WHERE s.feedback_id = f.id), f.revision, f.created_at, f.updated_at,
        latest.analysis->>'verdict', left(latest.analysis->>'summary', 400), job.kind, job.state,
        (SELECT tm.topic_id FROM feedback_topic_members tm WHERE tm.feedback_id = f.id)
        """;

    // The latest curator analysis and the submission's most relevant job (failed first, then running, then pending).
    private const string CurationJoins = """
        LEFT JOIN LATERAL (SELECT m.analysis FROM feedback_review_messages m WHERE m.feedback_id = f.id AND m.analysis IS NOT NULL
            ORDER BY m.sequence DESC LIMIT 1) latest ON TRUE
        LEFT JOIN LATERAL (SELECT j.kind, j.state FROM feedback_curation_jobs j WHERE j.feedback_id = f.id
            ORDER BY CASE j.state WHEN 'failed' THEN 0 WHEN 'running' THEN 1 ELSE 2 END, j.created_at LIMIT 1) job ON TRUE
        """;

    private const int ReaderColumns = 18;

    private static FeedbackSummaryRecord ReadSummary(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
        reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8), reader.GetInt32(9), reader.GetInt64(10),
        reader.GetFieldValue<DateTimeOffset>(11), reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15), reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.IsDBNull(17) ? null : reader.GetGuid(17));

    internal async Task<FeedbackSubmission> SubmitAsync(
        Guid owner, string category, string body, string? contextJson, IReadOnlyList<FeedbackScreenshotUpload> screenshots,
        bool administrator, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        // One submission at a time per account, so the window count below cannot be raced past the limit.
        await using (var guard = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('harness.feedback.submit:' || @owner::text, 0))", connection))
        {
            guard.Parameters.AddWithValue("owner", owner);
            await guard.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var window = new NpgsqlCommand("""
            SELECT count(*), min(created_at) + @window - clock_timestamp()
            FROM feedback WHERE owner_user_id = @owner AND created_at > clock_timestamp() - @window
            """, connection))
        {
            window.Parameters.AddWithValue("owner", owner);
            window.Parameters.AddWithValue("window", FeedbackContract.RateWindow);
            await using var reader = await window.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) >= FeedbackContract.RateLimit)
            {
                var wait = reader.GetFieldValue<TimeSpan>(1);
                return new FeedbackSubmission.RateLimited(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1));
            }
        }
        // The storage budget, under the same lock: a non-Administrator's screenshots across all their feedback.
        if (!administrator && screenshots.Count > 0)
        {
            await using var stored = new NpgsqlCommand("""
                SELECT coalesce(sum(s.byte_length), 0)::bigint FROM feedback_screenshots s JOIN feedback f ON f.id = s.feedback_id
                WHERE f.owner_user_id = @owner
                """, connection);
            stored.Parameters.AddWithValue("owner", owner);
            var used = (long)(await stored.ExecuteScalarAsync(cancellationToken))!;
            if (used + screenshots.Sum(screenshot => (long)screenshot.Content.Length) > FeedbackContract.ScreenshotBudgetBytes)
                return new FeedbackSubmission.OverBudget(used);
        }
        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO feedback (id, owner_user_id, category, body, context) VALUES (@id, @owner, @category, @body, @context::jsonb)
            """, connection))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("category", category);
            insert.Parameters.AddWithValue("body", body);
            insert.Parameters.Add("context", NpgsqlDbType.Text).Value = (object?)contextJson ?? DBNull.Value;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        for (var ordinal = 0; ordinal < screenshots.Count; ordinal++)
        {
            var screenshot = screenshots[ordinal];
            await using var image = new NpgsqlCommand("""
                INSERT INTO feedback_screenshots (id, feedback_id, ordinal, width, height, byte_length, content)
                VALUES (@id, @feedback, @ordinal, @width, @height, @length, @content)
                """, connection);
            image.Parameters.AddWithValue("id", Guid.NewGuid());
            image.Parameters.AddWithValue("feedback", id);
            image.Parameters.AddWithValue("ordinal", ordinal);
            image.Parameters.AddWithValue("width", screenshot.Width);
            image.Parameters.AddWithValue("height", screenshot.Height);
            image.Parameters.AddWithValue("length", screenshot.Content.Length);
            image.Parameters.Add("content", NpgsqlDbType.Bytea).Value = screenshot.Content;
            await image.ExecuteNonQueryAsync(cancellationToken);
        }
        var created = await ReadDetailAsync(connection, id, cancellationToken)
            ?? throw new InvalidOperationException("The submitted feedback is not visible to its submitter.");
        await ownerDb.CommitAsync(cancellationToken);
        return new FeedbackSubmission.Created(created);
    }

    /// <summary>The caller's own feedback (an Administrator's too), newest first.</summary>
    internal Task<FeedbackPage> ListOwnAsync(Guid owner, Guid? before, int limit, CancellationToken cancellationToken) =>
        ListAsync(owner, ownOnly: true, null, null, before, limit, cancellationToken);

    /// <summary>Every account's feedback the caller can read (all of it for an Administrator), newest first.</summary>
    internal Task<FeedbackPage> ListAllAsync(Guid viewer, string? category, string? state, Guid? before, int limit, CancellationToken cancellationToken) =>
        ListAsync(viewer, ownOnly: false, category, state, before, limit, cancellationToken);

    private async Task<FeedbackPage> ListAsync(
        Guid viewer, bool ownOnly, string? category, string? state, Guid? before, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {SummaryColumns}
            FROM feedback f JOIN users u ON u.id = f.owner_user_id
            {CurationJoins}
            WHERE (NOT @own OR f.owner_user_id = @viewer)
              AND (@category::text IS NULL OR f.category = @category)
              AND (@state::text IS NULL OR f.review_state = @state)
              AND (@before::uuid IS NULL OR (f.created_at, f.id) < (SELECT b.created_at, b.id FROM feedback b WHERE b.id = @before))
            ORDER BY f.created_at DESC, f.id DESC
            LIMIT @limit
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("own", ownOnly);
        command.Parameters.AddWithValue("viewer", viewer);
        command.Parameters.Add("category", NpgsqlDbType.Text).Value = (object?)category ?? DBNull.Value;
        command.Parameters.Add("state", NpgsqlDbType.Text).Value = (object?)state ?? DBNull.Value;
        command.Parameters.Add("before", NpgsqlDbType.Uuid).Value = (object?)before ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", limit + 1);
        var items = new List<FeedbackSummaryRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) items.Add(ReadSummary(reader));
        var more = items.Count > limit;
        if (more) items.RemoveAt(limit);
        return new FeedbackPage(items, more ? items[^1].Id : null);
    }

    /// <summary>How many submissions await review, of those the caller can read (the Administrators' badge).</summary>
    internal async Task<long> CountAwaitingReviewAsync(Guid viewer, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM feedback WHERE review_state = 'awaiting_review'", ownerDb.Connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<FeedbackDetailRecord?> GetAsync(Guid viewer, Guid id, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        return await ReadDetailAsync(ownerDb.Connection, id, cancellationToken);
    }

    private static async Task<FeedbackDetailRecord?> ReadDetailAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {SummaryColumns}, f.body, f.context::text, f.admin_note, c.display_name, f.state_changed_at
            FROM feedback f JOIN users u ON u.id = f.owner_user_id LEFT JOIN users c ON c.id = f.state_changed_by
            {CurationJoins}
            WHERE f.id = @id;
            SELECT id, ordinal, width, height, byte_length FROM feedback_screenshots WHERE feedback_id = @id ORDER BY ordinal;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var summary = ReadSummary(reader);
        var body = reader.GetString(ReaderColumns);
        var context = reader.IsDBNull(ReaderColumns + 1) ? null : reader.GetString(ReaderColumns + 1);
        var note = reader.IsDBNull(ReaderColumns + 2) ? null : reader.GetString(ReaderColumns + 2);
        var changedBy = reader.IsDBNull(ReaderColumns + 3) ? null : reader.GetString(ReaderColumns + 3);
        DateTimeOffset? changedAt = reader.IsDBNull(ReaderColumns + 4) ? null : reader.GetFieldValue<DateTimeOffset>(ReaderColumns + 4);
        await reader.NextResultAsync(cancellationToken);
        var screenshots = new List<FeedbackScreenshotRecord>();
        while (await reader.ReadAsync(cancellationToken))
            screenshots.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        return new FeedbackDetailRecord(summary, body, context, note, changedBy, changedAt, screenshots);
    }

    /// <summary>A screenshot's PNG, when the caller can read its feedback.</summary>
    internal async Task<byte[]?> ReadScreenshotAsync(Guid viewer, Guid feedbackId, Guid screenshotId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT content FROM feedback_screenshots WHERE id = @id AND feedback_id = @feedback", ownerDb.Connection);
        command.Parameters.AddWithValue("id", screenshotId);
        command.Parameters.AddWithValue("feedback", feedbackId);
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }
}
