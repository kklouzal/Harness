using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

// Bounded attention delivery (docs/api.md, "Attention and push"). Instead of every retained
// question, this owned protocol returns one keyset page plus the exact total, the
// pending conversations of one agent (a subset of that agent's directory) and the selected
// conversation's question, so a browser never materializes the whole retained set.
internal sealed record AttentionSelected(Guid ConversationId, PendingUserQuestion? PendingQuestion);

internal sealed record AttentionAgent(Guid AgentId, IReadOnlyList<Guid> PendingConversationIds);

internal sealed record AttentionPage(
    string Protocol,
    long TotalCount,
    IReadOnlyList<PendingUserQuestion> PendingQuestions,
    string? PreviousCursor,
    string? NextCursor,
    AttentionAgent? Agent,
    AttentionSelected? Selected,
    AttentionDeviceConfirmations DeviceConfirmations,
    AttentionMemoryRequests MemoryRequests);

/// <summary>
/// The owner's failed explicit memory requests (remember, revise or forget asked for in a conversation or the Memory
/// Wiki) that a requeue in Memory status would schedule (MemoryEditQueue.OwnerRequeueEligibleSql), less those a later
/// identical request has since curated: the exact total and the newest failures, at most <see cref="AttentionPages.PageSize"/>.
/// A requeue or a superseding identical request (active or curated) removes one.
/// </summary>
internal sealed record AttentionMemoryRequests(long TotalCount, IReadOnlyList<AttentionMemoryRequest> Requests);

internal sealed record AttentionMemoryRequest(Guid Id, Guid AgentId, string AgentName, string Action, string Snippet,
    bool Truncated, DateTime FailedAt);

/// <summary>
/// The owner's device calls waiting for a confirmation (DeviceConfirmationService): the exact pending total and the
/// conversations holding them, oldest first, at most <see cref="AttentionPages.PageSize"/>.
/// </summary>
internal sealed record AttentionDeviceConfirmations(long TotalCount, IReadOnlyList<AttentionDeviceConfirmationConversation> Conversations);

internal sealed record AttentionDeviceConfirmationConversation(Guid ConversationId, Guid AgentId, string ConversationTitle, string AgentName,
    int Count, DateTime CreatedAt, DateTime ExpiresAt);

// A position in the canonical (created_at, tool_execution_id) order, not a capability: every
// read stays owner-scoped. A deleted row's position remains a valid position.
internal readonly partial record struct AttentionCursor(bool Before, DateTime CreatedAt, Guid ExecutionId)
{
    internal const int MaxLength = 64;

    [GeneratedRegex("^([ab])(0|-?[1-9][0-9]{0,18})\\.([0-9a-f]{32})$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    internal string Format() => string.Create(CultureInfo.InvariantCulture,
        $"{(Before ? 'b' : 'a')}{(CreatedAt.Ticks - DateTime.UnixEpoch.Ticks) / 10}.{ExecutionId:N}");

    internal static bool TryParse(string? value, out AttentionCursor cursor)
    {
        cursor = default;
        if (value is null || value.Length > MaxLength) return false;
        var match = Shape().Match(value);
        if (!match.Success || !long.TryParse(match.Groups[2].ValueSpan, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var microseconds)) return false;
        // PostgreSQL timestamps have microsecond resolution; reject positions DateTime cannot hold.
        if (microseconds > (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10
            || microseconds < (DateTime.MinValue.Ticks - DateTime.UnixEpoch.Ticks) / 10) return false;
        cursor = new(match.Groups[1].ValueSpan[0] == 'b',
            new DateTime(DateTime.UnixEpoch.Ticks + microseconds * 10, DateTimeKind.Utc),
            Guid.ParseExact(match.Groups[3].Value, "N"));
        return true;
    }
}

internal static class AttentionPages
{
    internal const string Protocol = "attention-pages-v1";
    internal const int PageSize = 50;
    // Characters of a failed memory request shown in its attention row.
    internal const int MemoryRequestSnippetLength = 120;
    // Of the requeue-eligible failures: explicit ones, the oldest of identical failures, and not one that a later identical
    // explicit request has since curated (an active one already excludes it in the eligible set). Requeue still offers
    // that one in Memory status; it needs nothing from the owner.
    private const string FailedMemoryRequestFilter = """
        eligible.origin='explicit' AND eligible.duplicate_rank=1
          AND NOT EXISTS (
              SELECT 1 FROM memory_write_candidates later
              WHERE later.owner_user_id=@owner AND later.agent_id=eligible.agent_id
                AND later.origin='explicit' AND later.action=eligible.action
                AND later.content_hash=eligible.content_hash AND later.status='curated'
                AND later.created_at > eligible.created_at)
        """;

    private const string QuestionColumns = """
        q.conversation_id, c.agent_id, q.run_id, q.tool_execution_id,
        c.title, a.name, q.created_at, q.reminder_due_at
        """;
    private const string QuestionSource = """
        pending_user_questions q
        JOIN conversations c ON c.id=q.conversation_id AND c.owner_user_id=q.owner_user_id
        JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
        """;

    internal static async Task<AttentionPage> ReadAsync(
        string? connectionString, Guid owner, AttentionCursor? cursor, Guid? agentId, Guid? conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString!, owner, cancellationToken, IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        // One short read-only snapshot: the count, page, agent set and selected point agree.
        var transaction = ownerDb.Transaction;
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            await readOnly.ExecuteNonQueryAsync(cancellationToken);

        var before = cursor is { Before: true };
        // The FK chain keeps every question joined to its conversation and agent, so the
        // count of the owned table equals the number of rows the pages can reach.
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(Command(
            "SELECT count(*) FROM pending_user_questions WHERE owner_user_id=@owner", owner));
        var page = Command($"""
            SELECT {QuestionColumns} FROM {QuestionSource}
            WHERE q.owner_user_id=@owner
              AND (NOT @positioned OR {(before
                  ? "(q.created_at, q.tool_execution_id) < (@at, @execution)"
                  : "(q.created_at, q.tool_execution_id) > (@at, @execution)")})
            ORDER BY q.created_at {(before ? "DESC" : "ASC")}, q.tool_execution_id {(before ? "DESC" : "ASC")}
            LIMIT {PageSize + 1}
            """, owner);
        page.Parameters.AddWithValue("positioned", cursor is not null);
        page.Parameters.AddWithValue("at", cursor?.CreatedAt ?? DateTime.UnixEpoch);
        page.Parameters.AddWithValue("execution", cursor?.ExecutionId ?? Guid.Empty);
        batch.BatchCommands.Add(page);
        if (agentId is { } agent)
        {
            var pending = Command("""
                SELECT q.conversation_id FROM pending_user_questions q
                JOIN conversations c ON c.id=q.conversation_id AND c.owner_user_id=q.owner_user_id
                WHERE q.owner_user_id=@owner AND c.agent_id=@agent
                ORDER BY q.conversation_id
                """, owner);
            pending.Parameters.AddWithValue("agent", agent);
            batch.BatchCommands.Add(pending);
        }
        if (conversationId is { } conversation)
        {
            // A missing or foreign conversation has no question for this owner; both read as
            // absence, which discloses nothing about other owners' identifiers.
            var selected = Command($"""
                SELECT {QuestionColumns} FROM {QuestionSource}
                WHERE q.owner_user_id=@owner AND q.conversation_id=@conversation
                """, owner);
            selected.Parameters.AddWithValue("conversation", conversation);
            batch.BatchCommands.Add(selected);
        }

        // Pending device confirmations: few by construction (eight per conversation at most), listed by conversation.
        batch.BatchCommands.Add(Command($"""
            SELECT count(*) FROM device_action_confirmations
            WHERE owner_user_id=@owner AND status='pending' AND expires_at > clock_timestamp()
            """, owner));
        batch.BatchCommands.Add(Command($"""
            SELECT d.conversation_id, c.agent_id, c.title, a.name, count(*)::integer, min(d.created_at), min(d.expires_at)
            FROM device_action_confirmations d
            JOIN conversations c ON c.id=d.conversation_id AND c.owner_user_id=d.owner_user_id
            JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE d.owner_user_id=@owner AND d.status='pending' AND d.expires_at > clock_timestamp()
            GROUP BY d.conversation_id, c.agent_id, c.title, a.name
            ORDER BY min(d.created_at), d.conversation_id
            LIMIT {PageSize}
            """, owner));

        // Failed explicit memory requests, across the owner's agents (only explicit ones: Dreaming findings are reviewed
        // in Memory status, not raised as needing the owner).
        batch.BatchCommands.Add(Command($"""
            SELECT count(*) FROM ({MemoryEditQueue.OwnerRequeueEligibleSql}) eligible
            WHERE {FailedMemoryRequestFilter}
            """, owner));
        var memoryRequests = Command($"""
            SELECT eligible.id, eligible.agent_id, a.name, eligible.action, left(eligible.content, @snippet),
                   char_length(eligible.content) > @snippet, eligible.updated_at
            FROM ({MemoryEditQueue.OwnerRequeueEligibleSql}) eligible
            JOIN agents a ON a.id=eligible.agent_id AND a.owner_user_id=@owner
            WHERE {FailedMemoryRequestFilter}
            ORDER BY eligible.updated_at DESC, eligible.id
            LIMIT {PageSize}
            """, owner);
        memoryRequests.Parameters.AddWithValue("snippet", MemoryRequestSnippetLength);
        batch.BatchCommands.Add(memoryRequests);

        long total;
        long confirmationTotal;
        long memoryTotal;
        var failedMemory = new List<AttentionMemoryRequest>();
        var confirmations = new List<AttentionDeviceConfirmationConversation>();
        var rows = new List<PendingUserQuestion>(PageSize + 1);
        var agentConversations = new List<Guid>();
        PendingUserQuestion? selectedQuestion = null;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The attention count returned no row.");
            total = reader.GetInt64(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadQuestion(reader));
            if (agentId is not null)
            {
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) agentConversations.Add(reader.GetGuid(0));
            }
            if (conversationId is not null)
            {
                await reader.NextResultAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken)) selectedQuestion = ReadQuestion(reader);
            }
            await reader.NextResultAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The device confirmation count returned no row.");
            confirmationTotal = reader.GetInt64(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                confirmations.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                    reader.GetDateTime(5), reader.GetDateTime(6)));
            await reader.NextResultAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The failed memory request count returned no row.");
            memoryTotal = reader.GetInt64(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                failedMemory.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetBoolean(5), reader.GetDateTime(6)));
        }

        var more = rows.Count > PageSize;
        if (more) rows.RemoveAt(PageSize);
        if (before) rows.Reverse();
        string? previous = null, next = null;
        if (rows.Count > 0)
        {
            var first = new AttentionCursor(true, rows[0].CreatedAt, rows[0].ExecutionId);
            var last = new AttentionCursor(false, rows[^1].CreatedAt, rows[^1].ExecutionId);
            // The overfetch proves more rows in the read direction; the opposite direction
            // needs one existence probe unless this is the unpositioned first page.
            var olderExists = before ? more : cursor is not null && await ExistsAsync(
                connection, transaction, owner, first, cancellationToken);
            var newerExists = before ? await ExistsAsync(connection, transaction, owner, last, cancellationToken) : more;
            if (olderExists) previous = first.Format();
            if (newerExists) next = last.Format();
        }
        await transaction.CommitAsync(cancellationToken);
        return new(Protocol, total, rows, previous, next,
            agentId is { } requestedAgent ? new(requestedAgent, agentConversations) : null,
            conversationId is { } requested ? new(requested, selectedQuestion) : null,
            new(confirmationTotal, confirmations), new(memoryTotal, failedMemory));

        NpgsqlBatchCommand Command(string sql, Guid ownerUserId)
        {
            var command = new NpgsqlBatchCommand(sql);
            command.Parameters.AddWithValue("owner", ownerUserId);
            return command;
        }
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, AttentionCursor beyond, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM pending_user_questions q
                WHERE q.owner_user_id=@owner AND {(beyond.Before
                    ? "(q.created_at, q.tool_execution_id) < (@at, @execution)"
                    : "(q.created_at, q.tool_execution_id) > (@at, @execution)")})
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("at", beyond.CreatedAt);
        command.Parameters.AddWithValue("execution", beyond.ExecutionId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// GET /api/conversations/{id}/pending-question: the exact tool receipt of the conversation's
    /// current pending question (the row its card renders and answers), or null. The chat reads it when
    /// that question's run is outside its loaded history window. 404 for a conversation the owner does
    /// not have. Output columns follow the history reader (ToolOutputColumns, sizes when omitted).
    /// </summary>
    internal static async Task<IResult> GetPendingQuestionReceiptAsync(
        Guid conversationId,
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var sql = $"""
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT te.id, te.owner_user_id, te.agent_id, te.conversation_id, te.run_id,
                   te.sequence, te.run_sequence, te.provider_call_id, te.provider_turn_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.command, te.status, {ToolOutputColumns.Output("te", false)},
                   te.error, te.exit_code, te.requested_at, te.started_at, te.completed_at,
                   NOT {TranscriptVisibility.ToolSql("te")}{ToolOutputColumns.Sizes("te", false)}
            FROM pending_user_questions q
            JOIN tool_executions te ON te.id=q.tool_execution_id AND te.owner_user_id=q.owner_user_id
                AND te.conversation_id=q.conversation_id AND te.run_id=q.run_id
            WHERE q.owner_user_id=@owner AND q.conversation_id=@conversation
              AND te.status='succeeded' AND te.provider_tool_name='ask_user'
              AND {TranscriptVisibility.ToolSql("te")};
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", currentIdentity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        ToolExecutionResponse? question = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            var row = ToolExecutionResponse.Read(reader);
            // A row whose arguments no longer project a question cannot be answered.
            // pending_user_questions is keyed by conversation: there is at most one row.
            if (row.Question is not null) question = row;
        }
        return Results.Ok(new { question });
    }

    private static PendingUserQuestion ReadQuestion(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
        reader.GetString(4), reader.GetString(5), reader.GetDateTime(6), reader.GetDateTime(7));
}
