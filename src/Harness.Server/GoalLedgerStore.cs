using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class GoalLedgerStore(IConfiguration configuration)
{
    internal const int MaxObservedEvents = 128;
    internal const int MaxObservedEventCharacters = 16_384;
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<GoalLedgerObservationSource> BeginAsync(
        Guid ownerUserId, Guid conversationId, Guid runId, bool isolated,
        ProviderConfig? provider, CancellationToken cancellationToken,
        int maxInputBytes = GoalLedgerSettings.MaxObserverInputBytes)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        Guid sourceId;
        DateTime sourceTime;
        byte[] sourceHash;
        await using (var command = new NpgsqlCommand("""
            SELECT m.id,m.created_at,sha256(convert_to(m.content,'UTF8'))
            FROM messages m JOIN runs r ON r.id=m.run_id AND r.owner_user_id=m.owner_user_id
              AND r.conversation_id=m.conversation_id
            WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation
              AND m.role='user'
            ORDER BY m.run_sequence DESC,m.created_at DESC,m.id DESC LIMIT 1;
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("run", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("Goal-ledger observation requires the run's canonical user message.");
            sourceId = reader.GetGuid(0);
            sourceTime = reader.GetDateTime(1);
            sourceHash = reader.GetFieldValue<byte[]>(2);
        }

        GoalLedger? previousLedger = null;
        GoalLedgerCursor? cursor = null;
        long baseRevision = 0;
        await using (var command = new NpgsqlCommand("""
            SELECT gl.revision,gl.ledger::text,gl.observation_cursor::text
            FROM conversation_goal_ledger_updates gl
            JOIN messages m ON m.id=gl.source_message_id AND m.owner_user_id=gl.owner_user_id
              AND m.conversation_id=gl.conversation_id
            WHERE gl.owner_user_id=@owner AND gl.conversation_id=@conversation
              AND gl.status='succeeded' AND gl.isolated=@isolated
              AND gl.evidence_version=(SELECT goal_ledger_evidence_version FROM conversations
                WHERE id=@conversation AND owner_user_id=@owner)
              AND (NOT @isolated OR gl.run_id=@run)
              AND (gl.observation_cursor IS NOT NULL
                OR gl.source_content_sha256=sha256(convert_to(m.content,'UTF8')))
            ORDER BY gl.revision DESC LIMIT 1;
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("isolated", isolated);
            command.Parameters.AddWithValue("run", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                baseRevision = reader.GetInt64(0);
                previousLedger = GoalLedgerContract.ParseStored(reader.GetString(1));
                // Legacy suffix-only observations are not proof of complete coverage.
                if (!reader.IsDBNull(2))
                    cursor = JsonSerializer.Deserialize<GoalLedgerCursor>(reader.GetString(2));
            }
        }

        var candidates = new List<GoalLedgerObservedEvent>();
        await using (var command = new NpgsqlCommand("""
            WITH evidence AS (
                SELECT m.id,COALESCE(m.goal_ledger_changed_at,m.created_at) AS at,0 AS kind,m.role,
                  m.content || COALESCE((SELECT E'\n[Attachment metadata]\n' || string_agg(
                    a.original_file_name || '; ' || a.kind || '; ' || COALESCE(a.media_type,'unknown')
                    || '; bytes=' || a.byte_length::text,E'\n' ORDER BY a.ordinal)
                    FROM message_attachments a WHERE a.message_id=m.id),'') AS content
                FROM messages m WHERE m.owner_user_id=@owner AND m.conversation_id=@conversation
                  AND (NOT @isolated OR m.run_id=@run) AND m.role IN ('user','assistant')
                UNION ALL
                SELECT t.id,COALESCE(t.goal_ledger_changed_at,t.completed_at),1,'tool',
                  'Tool ' || COALESCE(t.provider_tool_name,'exec') || '; status=' || t.status
                  || E'\nArguments: ' || COALESCE(t.provider_arguments_json,t.command,'')
                  || E'\nResult: ' || COALESCE(t.provider_result_content,t.provider_pair_summary,
                     t.stdout || E'\n' || t.stderr)
                  || CASE WHEN t.error IS NULL THEN '' ELSE E'\nError: ' || t.error END
                FROM tool_executions t WHERE t.owner_user_id=@owner AND t.conversation_id=@conversation
                  AND (NOT @isolated OR t.run_id=@run) AND t.completed_at IS NOT NULL
            ), pending AS (
                SELECT *,CASE WHEN (at,kind,id)=(@at,@kind,@event)
                    AND (@hash::text IS NULL OR encode(sha256(convert_to(content,'UTF8')),'hex')=@hash)
                    THEN @offset ELSE 0 END AS skip
                FROM evidence WHERE @event::uuid IS NULL OR (at,kind,id)>(@at,@kind,@event)
                  OR ((at,kind,id)=(@at,@kind,@event) AND (char_length(content)>@offset
                    OR (@partial AND encode(sha256(convert_to(content,'UTF8')),'hex') IS DISTINCT FROM @hash)))
                ORDER BY at,kind,id LIMIT @count
            )
            SELECT id,at,kind,role,substring(content FROM skip+1 FOR @characters),
              skip,char_length(content),encode(sha256(convert_to(content,'UTF8')),'hex')
            FROM pending ORDER BY at,kind,id;
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("isolated", isolated);
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("at", cursor?.At ?? DateTime.UnixEpoch);
            command.Parameters.AddWithValue("kind", cursor?.Kind ?? 0);
            command.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid) { Value = (object?)cursor?.Id ?? DBNull.Value });
            command.Parameters.AddWithValue("offset", cursor?.Offset ?? 0);
            command.Parameters.AddWithValue("partial", cursor is not null && cursor.Offset < cursor.TotalCharacters);
            command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Text) { Value = (object?)cursor?.ContentSha256 ?? DBNull.Value });
            command.Parameters.AddWithValue("count", MaxObservedEvents + 1);
            command.Parameters.AddWithValue("characters", MaxObservedEventCharacters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add(new(reader.GetGuid(0), reader.GetString(3), reader.GetString(4), reader.GetDateTime(1))
                {
                    Kind = reader.GetInt32(2),
                    Offset = reader.GetInt32(5),
                    TotalCharacters = reader.GetInt32(6),
                    ContentSha256 = reader.GetString(7)
                });
        }

        var selected = Select(candidates, previousLedger, maxInputBytes);
        if (selected.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(Guid.Empty, baseRevision, sourceId, sourceTime, previousLedger, selected, false)
            { HasNewEvents = false };
        }
        long revision;
        await using (var command = new NpgsqlCommand("SELECT COALESCE(max(revision),0)+1 FROM conversation_goal_ledger_updates WHERE owner_user_id=@owner AND conversation_id=@conversation", connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            revision = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        var attemptId = Guid.NewGuid();
        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversation_goal_ledger_updates (id,owner_user_id,conversation_id,run_id,
              revision,status,isolated,source_message_id,source_message_created_at,source_content_sha256,
              provider_id,provider_name,provider_type,provider_base_url,provider_model,
              provider_request_timeout_seconds,provider_configuration,prompt_version,schema_version,
              started_at,base_revision,observation_cursor,evidence_version)
            VALUES (@id,@owner,@conversation,@run,@revision,'pending',@isolated,@source,@time,@hash,
              @provider_id,@provider_name,@provider_type,@provider_url,@provider_model,@provider_timeout,
              @provider_configuration::jsonb,@prompt,@schema,clock_timestamp(),@base,@cursor::jsonb,
              (SELECT goal_ledger_evidence_version FROM conversations WHERE id=@conversation AND owner_user_id=@owner));
            """, connection, transaction))
        {
            Identity(command, ownerUserId, conversationId);
            command.Parameters.AddWithValue("id", attemptId);
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("revision", revision);
            command.Parameters.AddWithValue("isolated", isolated);
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("time", sourceTime);
            command.Parameters.AddWithValue("hash", sourceHash);
            command.Parameters.AddWithValue("base", baseRevision);
            command.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(Cursor(selected[^1])));
            command.Parameters.AddWithValue("prompt", GoalLedgerObserver.PromptVersion);
            command.Parameters.AddWithValue("schema", GoalLedgerObserver.SchemaVersion);
            command.Parameters.Add(new NpgsqlParameter("provider_id", NpgsqlDbType.Uuid) { Value = (object?)provider?.Id ?? DBNull.Value });
            foreach (var (name, value) in new[] { ("provider_name", provider?.Name), ("provider_type", provider?.Type), ("provider_url", provider?.BaseUrl?.AbsoluteUri), ("provider_model", provider?.Model) })
                command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("provider_timeout", NpgsqlDbType.Integer) { Value = provider is null ? DBNull.Value : (int)provider.RequestTimeout.TotalSeconds });
            command.Parameters.AddWithValue("provider_configuration", provider?.ConfigurationJson ?? "{}");
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(attemptId, revision, sourceId, sourceTime, previousLedger, selected, false)
        { Candidates = candidates, HasMoreEvents = HasMore(candidates, selected) };
    }

    internal async Task<GoalLedgerObservationSource> ResizeAsync(GoalLedgerObservationSource source,
        Guid ownerUserId, Guid conversationId, int maxInputBytes, CancellationToken cancellationToken)
    {
        var events = Select(source.Candidates, source.PreviousLedger, maxInputBytes);
        if (events.Count == 0) throw new InvalidOperationException("Goal-ledger batch cannot be empty.");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goal_ledger_updates SET observation_cursor=@cursor::jsonb
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending';
            """, connection);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", source.AttemptId);
        command.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(Cursor(events[^1])));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Goal-ledger attempt changed while fitting input.");
        return source with { Events = events, HasMoreEvents = HasMore(source.Candidates, events) };
    }

    internal async Task CompleteAsync(Guid attemptId, Guid ownerUserId, Guid conversationId,
        GoalLedger ledger, HarnessTextUsage? usage, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goal_ledger_updates target
            SET status='succeeded',ledger=@ledger::jsonb,prompt_tokens=@prompt,
              completion_tokens=@completion,total_tokens=@total,completed_at=clock_timestamp(),error=NULL
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending'
              AND evidence_version=(SELECT goal_ledger_evidence_version FROM conversations
                WHERE id=@conversation AND owner_user_id=@owner)
              AND source_content_sha256=(SELECT sha256(convert_to(content,'UTF8')) FROM messages
                WHERE id=target.source_message_id AND owner_user_id=@owner AND conversation_id=@conversation)
              AND NOT EXISTS (SELECT 1 FROM conversation_goal_ledger_updates newer
                WHERE newer.owner_user_id=@owner AND newer.conversation_id=@conversation
                  AND newer.status='succeeded' AND newer.isolated=target.isolated
                  AND newer.evidence_version=target.evidence_version
                  AND (newer.observation_cursor IS NOT NULL OR newer.source_content_sha256=(SELECT sha256(convert_to(m.content,'UTF8'))
                    FROM messages m WHERE m.id=newer.source_message_id
                      AND m.owner_user_id=@owner AND m.conversation_id=@conversation))
                  AND (NOT target.isolated OR newer.run_id=target.run_id)
                  AND newer.revision>target.base_revision);
            """, connection, transaction);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", attemptId);
        command.Parameters.AddWithValue("ledger", GoalLedgerContract.Serialize(ledger));
        command.Parameters.Add(new NpgsqlParameter("prompt", NpgsqlDbType.Integer) { Value = (object?)usage?.PromptTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("completion", NpgsqlDbType.Integer) { Value = (object?)usage?.CompletionTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("total", NpgsqlDbType.Integer) { Value = (object?)usage?.TotalTokens ?? DBNull.Value });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Goal-ledger attempt or its conversation input changed before completion.");
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task FailAsync(Guid attemptId, Guid ownerUserId, Guid conversationId,
        string error, CancellationToken cancellationToken, HarnessTextUsage? usage = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goal_ledger_updates SET status='failed',completed_at=clock_timestamp(),error=@error,
              prompt_tokens=@prompt,completion_tokens=@completion,total_tokens=@total
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND status='pending';
            """, connection);
        Identity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", attemptId);
        command.Parameters.AddWithValue("error", TextBounds.Truncate(error, 1_000));
        command.Parameters.Add(new NpgsqlParameter("prompt", NpgsqlDbType.Integer) { Value = (object?)usage?.PromptTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("completion", NpgsqlDbType.Integer) { Value = (object?)usage?.CompletionTokens ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("total", NpgsqlDbType.Integer) { Value = (object?)usage?.TotalTokens ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static List<GoalLedgerObservedEvent> Select(IReadOnlyList<GoalLedgerObservedEvent> candidates,
        GoalLedger? previous, int budget)
    {
        if (budget <= 0 || budget > GoalLedgerSettings.MaxObserverInputBytes)
            throw new ArgumentOutOfRangeException(nameof(budget));
        var selected = new List<GoalLedgerObservedEvent>();
        int Size() => Encoding.UTF8.GetByteCount(GoalLedgerObserver.SystemPrompt)
            + Encoding.UTF8.GetByteCount(GoalLedgerObserver.CreatePayload(previous, selected, false));
        foreach (var candidate in candidates.Take(MaxObservedEvents))
        {
            selected.Add(candidate);
            if (Size() > budget)
            {
                selected.RemoveAt(selected.Count - 1);
                if (selected.Count > 0) break;
                var runes = candidate.Content.EnumerateRunes().ToArray();
                var low = 0;
                var high = runes.Length;
                while (low < high)
                {
                    var count = low + (high - low + 1) / 2;
                    selected.Clear();
                    selected.Add(candidate with { Content = string.Concat(runes.Take(count).Select(r => r.ToString())) });
                    if (Size() <= budget) low = count; else high = count - 1;
                }
                if (low == 0) throw new GoalLedgerUnavailableException("Goal-ledger budget cannot fit its previous ledger and one evidence character within configured headroom.");
                selected.Clear();
                selected.Add(candidate with { Content = string.Concat(runes.Take(low).Select(r => r.ToString())) });
                break;
            }
            if (Cursor(candidate).Offset < candidate.TotalCharacters) break;
        }
        return selected;
    }

    private static bool HasMore(IReadOnlyList<GoalLedgerObservedEvent> candidates, IReadOnlyList<GoalLedgerObservedEvent> selected) =>
        selected.Count < candidates.Count || selected.Count > 0 && Cursor(selected[^1]).Offset < selected[^1].TotalCharacters;

    private static GoalLedgerCursor Cursor(GoalLedgerObservedEvent item) =>
        new(item.CreatedAt, item.Kind, item.Id, item.Offset + item.Content.EnumerateRunes().Count(),
            item.TotalCharacters, item.ContentSha256);

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction);
        Identity(command, owner, conversation);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new InvalidOperationException("Goal-ledger conversation was unavailable.");
    }

    private static void Identity(NpgsqlCommand command, Guid owner, Guid conversation)
    {
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
    }
}

internal sealed record GoalLedgerCursor(DateTime At, int Kind, Guid Id, int Offset,
    int TotalCharacters = 0, string? ContentSha256 = null);

internal sealed record GoalLedgerObservationSource(Guid AttemptId, long Revision, Guid SourceMessageId,
    DateTime SourceMessageCreatedAt, GoalLedger? PreviousLedger,
    IReadOnlyList<GoalLedgerObservedEvent> Events, bool EarlierEventsOmitted)
{
    internal bool HasNewEvents { get; init; } = true;
    internal bool HasMoreEvents { get; init; }
    internal IReadOnlyList<GoalLedgerObservedEvent> Candidates { get; init; } = [];
}

internal sealed record GoalLedgerObservedEvent(Guid Id, string Role, string Content, DateTime CreatedAt)
{
    internal int Kind { get; init; }
    internal int Offset { get; init; }
    internal int TotalCharacters { get; init; }
    internal string? ContentSha256 { get; init; }
}
