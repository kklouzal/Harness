using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

internal sealed record FeedbackScreenshotRecord(Guid Id, int Ordinal, int Width, int Height, int ByteLength);

/// <summary>One submission as a list shows it: the body only as an excerpt.</summary>
internal sealed record FeedbackSummaryRecord(
    Guid Id, Guid OwnerUserId, string SubmitterName, string SubmitterUsername, string Category, string Excerpt, string Status,
    Guid? DuplicateOf, int ScreenshotCount, long Revision, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed record FeedbackDetailRecord(
    FeedbackSummaryRecord Summary, string Body, string? ContextJson, string? AdminNote, string? StatusChangedByName,
    DateTimeOffset? StatusChangedAt, IReadOnlyList<FeedbackScreenshotRecord> Screenshots);

internal sealed record FeedbackPage(IReadOnlyList<FeedbackSummaryRecord> Items, Guid? NextBefore);

internal sealed record FeedbackScreenshotUpload(byte[] Content, int Width, int Height);

internal abstract record FeedbackSubmission
{
    internal sealed record Created(FeedbackDetailRecord Feedback) : FeedbackSubmission;
    internal sealed record RateLimited(TimeSpan RetryAfter) : FeedbackSubmission;
}

internal abstract record FeedbackUpdate
{
    internal sealed record Updated(FeedbackDetailRecord Feedback) : FeedbackUpdate;
    internal sealed record NotFound : FeedbackUpdate;
    internal sealed record Conflict(long CurrentRevision) : FeedbackUpdate;
}

/// <summary>
/// Feedback rows (docs/design/feedback.md). Every statement runs in the caller's own owner transaction, so row-level
/// security decides what a User or an Administrator sees; the admin routes add the role gate in front of it.
/// </summary>
internal sealed class FeedbackStore(IConfiguration configuration)
{
    private const int ExcerptLength = 280;
    // Serializes Administrators' status changes, so two concurrent duplicate links cannot form a cycle.
    private const long UpdateLockKey = 0x48524E5346454544; // "HRNSFEED"

    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private static readonly string SummaryColumns = $"""
        f.id, f.owner_user_id, u.display_name, u.username, f.category, left(f.body, {ExcerptLength}), f.status, f.duplicate_of,
        (SELECT count(*)::integer FROM feedback_screenshots s WHERE s.feedback_id = f.id), f.revision, f.created_at, f.updated_at
        """;

    private static FeedbackSummaryRecord ReadSummary(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
        reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.GetInt32(8), reader.GetInt64(9),
        reader.GetFieldValue<DateTimeOffset>(10), reader.GetFieldValue<DateTimeOffset>(11));

    internal async Task<FeedbackSubmission> SubmitAsync(
        Guid owner, string category, string body, string? contextJson, IReadOnlyList<FeedbackScreenshotUpload> screenshots,
        CancellationToken cancellationToken)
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
    internal Task<FeedbackPage> ListAllAsync(Guid viewer, string? category, string? status, Guid? before, int limit, CancellationToken cancellationToken) =>
        ListAsync(viewer, ownOnly: false, category, status, before, limit, cancellationToken);

    private async Task<FeedbackPage> ListAsync(
        Guid viewer, bool ownOnly, string? category, string? status, Guid? before, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {SummaryColumns}
            FROM feedback f JOIN users u ON u.id = f.owner_user_id
            WHERE (NOT @own OR f.owner_user_id = @viewer)
              AND (@category::text IS NULL OR f.category = @category)
              AND (@status::text IS NULL OR f.status = @status)
              AND (@before::uuid IS NULL OR (f.created_at, f.id) < (SELECT b.created_at, b.id FROM feedback b WHERE b.id = @before))
            ORDER BY f.created_at DESC, f.id DESC
            LIMIT @limit
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("own", ownOnly);
        command.Parameters.AddWithValue("viewer", viewer);
        command.Parameters.Add("category", NpgsqlDbType.Text).Value = (object?)category ?? DBNull.Value;
        command.Parameters.Add("status", NpgsqlDbType.Text).Value = (object?)status ?? DBNull.Value;
        command.Parameters.Add("before", NpgsqlDbType.Uuid).Value = (object?)before ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", limit + 1);
        var items = new List<FeedbackSummaryRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) items.Add(ReadSummary(reader));
        var more = items.Count > limit;
        if (more) items.RemoveAt(limit);
        return new FeedbackPage(items, more ? items[^1].Id : null);
    }

    /// <summary>How many submissions still have status new, of those the caller can read.</summary>
    internal async Task<long> CountNewAsync(Guid viewer, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, viewer, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM feedback WHERE status = 'new'", ownerDb.Connection);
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
            SELECT {SummaryColumns}, f.body, f.context::text, f.admin_note, c.display_name, f.status_changed_at
            FROM feedback f JOIN users u ON u.id = f.owner_user_id LEFT JOIN users c ON c.id = f.status_changed_by
            WHERE f.id = @id;
            SELECT id, ordinal, width, height, byte_length FROM feedback_screenshots WHERE feedback_id = @id ORDER BY ordinal;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var summary = ReadSummary(reader);
        var body = reader.GetString(12);
        var context = reader.IsDBNull(13) ? null : reader.GetString(13);
        var note = reader.IsDBNull(14) ? null : reader.GetString(14);
        var changedBy = reader.IsDBNull(15) ? null : reader.GetString(15);
        DateTimeOffset? changedAt = reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16);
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

    /// <summary>
    /// An Administrator's change of status, duplicate link and note, against the revision they read. A duplicate names
    /// another submission that is not itself a duplicate (so links never form a chain or a cycle); any other status
    /// clears the link. The change is audited with the account audit events.
    /// </summary>
    internal async Task<FeedbackUpdate> UpdateAsync(
        Guid administrator, Guid id, string status, Guid? duplicateOf, string? adminNote, long expectedRevision, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, administrator, cancellationToken);
        var connection = ownerDb.Connection;
        await using (var guard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection))
        {
            guard.Parameters.AddWithValue("key", UpdateLockKey);
            await guard.ExecuteNonQueryAsync(cancellationToken);
        }
        string previousStatus;
        Guid? previousDuplicate;
        Guid submitter;
        string? previousNote;
        await using (var current = new NpgsqlCommand(
            "SELECT status, duplicate_of, revision, owner_user_id, admin_note FROM feedback WHERE id = @id FOR UPDATE", connection))
        {
            current.Parameters.AddWithValue("id", id);
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return new FeedbackUpdate.NotFound();
            previousStatus = reader.GetString(0);
            previousDuplicate = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            var revision = reader.GetInt64(2);
            submitter = reader.GetGuid(3);
            previousNote = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (revision != expectedRevision) return new FeedbackUpdate.Conflict(revision);
        }
        if (status == "duplicate")
        {
            // A duplicate whose original was deleted keeps its status without a link until it is changed.
            var keepsOrphan = duplicateOf is null && previousStatus == "duplicate" && previousDuplicate is null;
            if (duplicateOf is null && !keepsOrphan)
                throw new FeedbackValidationException("duplicate_target_required", "Choose the submission this one duplicates.", "duplicateOf");
            if (duplicateOf == id)
                throw new FeedbackValidationException("duplicate_target_self", "A submission cannot duplicate itself.", "duplicateOf");
            if (duplicateOf is { } target)
            {
                await using var lookup = new NpgsqlCommand("SELECT status FROM feedback WHERE id = @target", connection);
                lookup.Parameters.AddWithValue("target", target);
                var targetStatus = await lookup.ExecuteScalarAsync(cancellationToken) as string;
                if (targetStatus is null)
                    throw new FeedbackValidationException("duplicate_target_missing", "The submission it duplicates does not exist.", "duplicateOf");
                if (targetStatus == "duplicate")
                    throw new FeedbackValidationException("duplicate_target_is_duplicate",
                        "That submission is itself a duplicate; link to the original instead.", "duplicateOf");
            }
        }
        else if (duplicateOf is not null)
            throw new FeedbackValidationException("duplicate_target_unexpected", "Only a duplicate links to another submission.", "duplicateOf");

        await using (var update = new NpgsqlCommand("""
            UPDATE feedback SET status = @status, duplicate_of = @duplicate, admin_note = @note,
                status_changed_by = CASE WHEN status <> @status THEN @administrator ELSE status_changed_by END,
                status_changed_at = CASE WHEN status <> @status THEN clock_timestamp() ELSE status_changed_at END,
                revision = revision + 1, updated_at = clock_timestamp()
            WHERE id = @id
            """, connection))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.Add("duplicate", NpgsqlDbType.Uuid).Value = (object?)duplicateOf ?? DBNull.Value;
            update.Parameters.Add("note", NpgsqlDbType.Text).Value = (object?)adminNote ?? DBNull.Value;
            update.Parameters.AddWithValue("administrator", administrator);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await AccountStore.AuditAsync(connection, ownerDb.Transaction, administrator, "feedback.update", submitter, "feedback", "success",
            new { feedbackId = id, previousStatus, status, duplicateOf, noteChanged = previousNote != adminNote }, cancellationToken);
        var updated = await ReadDetailAsync(connection, id, cancellationToken)
            ?? throw new InvalidOperationException("The updated feedback is not visible to its Administrator.");
        await ownerDb.CommitAsync(cancellationToken);
        return new FeedbackUpdate.Updated(updated);
    }
}
