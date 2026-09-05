using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed class GoalLedgerStore(IConfiguration configuration)
{
    internal const int MaxObservedEvents = 128;
    internal const int MaxObservedEventCharacters = 16_384;
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<GoalLedgerObservationSource> BeginAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid runId,
        bool isolated,
        ProviderConfig? provider,
        CancellationToken cancellationToken)
    {
        const string currentSourceSql = """
            SELECT m.id, m.created_at, sha256(convert_to(m.content, 'UTF8'))
            FROM messages m
            INNER JOIN runs r
                ON r.id=m.run_id AND r.owner_user_id=m.owner_user_id
               AND r.conversation_id=m.conversation_id
            WHERE r.id=@run_id AND r.owner_user_id=@owner_user_id
              AND r.conversation_id=@conversation_id AND r.status='running'
              AND m.role='user'
            ORDER BY m.run_sequence DESC, m.created_at DESC, m.id DESC
            LIMIT 1;
            """;
        const string previousSql = """
            SELECT gl.revision, gl.source_message_id, gl.source_message_created_at, gl.ledger::text
            FROM conversation_goal_ledger_updates gl
            INNER JOIN messages source ON source.id=gl.source_message_id
                AND source.owner_user_id=gl.owner_user_id
                AND source.conversation_id=gl.conversation_id
            WHERE gl.owner_user_id=@owner_user_id AND gl.conversation_id=@conversation_id
              AND gl.status='succeeded' AND NOT gl.isolated
              AND gl.source_content_sha256=sha256(convert_to(source.content, 'UTF8'))
            ORDER BY gl.revision DESC LIMIT 1;
            """;
        const string revisionSql = """
            SELECT COALESCE(max(revision), 0) + 1
            FROM conversation_goal_ledger_updates
            WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id;
            """;
        const string continuousEventsSql = """
            SELECT id, role, content, created_at, content_was_truncated, attachment_summary
            FROM (
                SELECT m.id, m.role,
                       left(m.content, @max_event_characters) AS content,
                       char_length(m.content) > @max_event_characters AS content_was_truncated,
                       m.created_at,
                       COALESCE((
                           SELECT E'\n\n[Harness attachment metadata]\n' || string_agg(
                               '- name: ' || a.original_file_name
                               || '; kind: ' || a.kind
                               || '; media type: ' || COALESCE(a.media_type, 'unknown')
                               || '; bytes: ' || a.byte_length::text, E'\n'
                               ORDER BY a.ordinal)
                           FROM message_attachments a WHERE a.message_id=m.id
                       ), '') AS attachment_summary
                FROM messages m
                WHERE m.owner_user_id=@owner_user_id
                  AND m.conversation_id=@conversation_id
                  AND (m.created_at, m.id) <= (@source_created_at, @source_message_id)
                  AND (@previous_message_id::uuid IS NULL OR
                       (m.created_at, m.id) > (@previous_created_at, @previous_message_id))
                ORDER BY m.created_at DESC, m.id DESC
                LIMIT @max_events
            ) recent
            ORDER BY created_at, id;
            """;
        const string isolatedEventsSql = """
            SELECT id, role, content, created_at, content_was_truncated, attachment_summary
            FROM (
                SELECT m.id, m.role, left(m.content, @max_event_characters) AS content,
                       m.created_at,
                       char_length(m.content) > @max_event_characters AS content_was_truncated,
                       COALESCE((
                           SELECT E'\n\n[Harness attachment metadata]\n' || string_agg(
                               '- name: ' || a.original_file_name
                               || '; kind: ' || a.kind
                               || '; media type: ' || COALESCE(a.media_type, 'unknown')
                               || '; bytes: ' || a.byte_length::text, E'\n'
                               ORDER BY a.ordinal)
                           FROM message_attachments a WHERE a.message_id=m.id
                       ), '') AS attachment_summary
                FROM messages m
                WHERE m.owner_user_id=@owner_user_id AND m.conversation_id=@conversation_id
                  AND m.run_id=@run_id AND m.role IN ('user', 'assistant')
                ORDER BY m.created_at DESC, m.id DESC
                LIMIT @max_events
            ) recent
            ORDER BY created_at, id;
            """;
        const string insertSql = """
            INSERT INTO conversation_goal_ledger_updates (
                id, owner_user_id, conversation_id, run_id, revision, status, isolated,
                source_message_id, source_message_created_at, source_content_sha256,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration,
                prompt_version, schema_version, started_at)
            VALUES (
                @id, @owner_user_id, @conversation_id, @run_id, @revision, 'pending', @isolated,
                @source_message_id, @source_created_at, @source_content_sha256,
                @provider_id, @provider_name, @provider_type, @provider_base_url, @provider_model,
                @provider_timeout, @provider_configuration::jsonb,
                @prompt_version, @schema_version, clock_timestamp());
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockConversation = new NpgsqlCommand(
            "SELECT 1 FROM conversations WHERE id=@conversation_id AND owner_user_id=@owner_user_id FOR UPDATE",
            connection, transaction))
        {
            AddIdentity(lockConversation, ownerUserId, conversationId);
            if (await lockConversation.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Goal-ledger conversation was unavailable.");
        }

        Guid sourceMessageId;
        DateTime sourceCreatedAt;
        byte[] sourceContentSha256;
        await using (var currentSource = new NpgsqlCommand(
            currentSourceSql, connection, transaction))
        {
            AddIdentity(currentSource, ownerUserId, conversationId);
            currentSource.Parameters.AddWithValue("run_id", runId);
            await using var reader = await currentSource.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    "Goal-ledger observation requires the active run's canonical user message.");
            sourceMessageId = reader.GetGuid(0);
            sourceCreatedAt = reader.GetDateTime(1);
            sourceContentSha256 = reader.GetFieldValue<byte[]>(2);
        }

        GoalLedger? previousLedger = null;
        Guid? previousMessageId = null;
        DateTime? previousCreatedAt = null;
        if (!isolated)
        {
            await using var previous = new NpgsqlCommand(previousSql, connection, transaction);
            AddIdentity(previous, ownerUserId, conversationId);
            await using var reader = await previous.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                previousMessageId = reader.GetGuid(1);
                previousCreatedAt = reader.GetDateTime(2);
                previousLedger = GoalLedgerContract.ParseStored(reader.GetString(3));
            }
        }

        long revision;
        await using (var revisionCommand = new NpgsqlCommand(revisionSql, connection, transaction))
        {
            AddIdentity(revisionCommand, ownerUserId, conversationId);
            revision = (long)(await revisionCommand.ExecuteScalarAsync(cancellationToken))!;
        }

        var events = new List<GoalLedgerObservedEvent>();
        await using (var eventCommand = new NpgsqlCommand(
            isolated ? isolatedEventsSql : continuousEventsSql, connection, transaction))
        {
            AddIdentity(eventCommand, ownerUserId, conversationId);
            eventCommand.Parameters.AddWithValue("run_id", runId);
            eventCommand.Parameters.AddWithValue("max_event_characters", MaxObservedEventCharacters);
            eventCommand.Parameters.AddWithValue("max_events", MaxObservedEvents + 1);
            if (!isolated)
            {
                eventCommand.Parameters.AddWithValue("source_message_id", sourceMessageId);
                eventCommand.Parameters.AddWithValue("source_created_at", sourceCreatedAt);
                eventCommand.Parameters.Add(new NpgsqlParameter<Guid?>("previous_message_id",
                    NpgsqlDbType.Uuid)
                { TypedValue = previousMessageId });
                eventCommand.Parameters.Add(new NpgsqlParameter<DateTime>("previous_created_at",
                    NpgsqlDbType.TimestampTz)
                {
                    TypedValue = previousCreatedAt ?? DateTime.UnixEpoch
                });
            }
            await using var reader = await eventCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var content = reader.GetString(2) + reader.GetString(5);
                if (reader.GetBoolean(4)) content += "\n[Event content truncated by Harness]";
                events.Add(new(reader.GetGuid(0), reader.GetString(1), content,
                    reader.GetDateTime(3)));
            }
        }

        // Finish all fallible in-memory projection work before making the pending
        // attempt durable. A preparation failure must not strand a pending row.
        var selection = SelectBoundedEvents(events, previousLedger);
        var attemptId = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            AddIdentity(insert, ownerUserId, conversationId);
            insert.Parameters.AddWithValue("id", attemptId);
            insert.Parameters.AddWithValue("run_id", runId);
            insert.Parameters.AddWithValue("revision", revision);
            insert.Parameters.AddWithValue("isolated", isolated);
            insert.Parameters.AddWithValue("source_message_id", sourceMessageId);
            insert.Parameters.AddWithValue("source_created_at", sourceCreatedAt);
            insert.Parameters.AddWithValue("source_content_sha256", sourceContentSha256);
            AddProviderSnapshot(insert, provider);
            insert.Parameters.AddWithValue("prompt_version", GoalLedgerObserver.PromptVersion);
            insert.Parameters.AddWithValue("schema_version", GoalLedgerObserver.SchemaVersion);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(attemptId, revision, sourceMessageId, sourceCreatedAt,
            previousLedger, selection.Events, selection.EarlierEventsOmitted);
    }

    internal async Task CompleteAsync(
        Guid attemptId,
        Guid ownerUserId,
        Guid conversationId,
        GoalLedger ledger,
        HarnessTextUsage? usage,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_goal_ledger_updates
            SET status='succeeded', ledger=@ledger::jsonb,
                prompt_tokens=@prompt_tokens, completion_tokens=@completion_tokens,
                total_tokens=@total_tokens, completed_at=clock_timestamp(), error=NULL
            WHERE id=@id AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='pending'
              AND source_content_sha256=(
                  SELECT sha256(convert_to(content, 'UTF8')) FROM messages
                  WHERE id=source_message_id AND owner_user_id=@owner_user_id
                    AND conversation_id=@conversation_id);
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddIdentity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", attemptId);
        command.Parameters.AddWithValue("ledger", GoalLedgerContract.Serialize(ledger));
        command.Parameters.Add(new NpgsqlParameter<int?>("prompt_tokens", NpgsqlDbType.Integer)
        { TypedValue = usage?.PromptTokens });
        command.Parameters.Add(new NpgsqlParameter<int?>("completion_tokens", NpgsqlDbType.Integer)
        { TypedValue = usage?.CompletionTokens });
        command.Parameters.Add(new NpgsqlParameter<int?>("total_tokens", NpgsqlDbType.Integer)
        { TypedValue = usage?.TotalTokens });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException(
                "Goal-ledger attempt or its conversation input changed before completion.");
    }

    internal async Task FailAsync(
        Guid attemptId,
        Guid ownerUserId,
        Guid conversationId,
        string error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_goal_ledger_updates
            SET status='failed', completed_at=clock_timestamp(), error=@error
            WHERE id=@id AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='pending';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddIdentity(command, ownerUserId, conversationId);
        command.Parameters.AddWithValue("id", attemptId);
        command.Parameters.AddWithValue("error", Bound(error, 1_000));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static GoalLedgerEventSelection SelectBoundedEvents(
        IReadOnlyList<GoalLedgerObservedEvent> events,
        GoalLedger? previousLedger)
    {
        var firstIncluded = Math.Max(0, events.Count - MaxObservedEvents);
        var selected = new List<GoalLedgerObservedEvent>();
        var used = 0;
        for (var index = events.Count - 1; index >= 0; index--)
        {
            if (index < firstIncluded) break;
            var item = events[index];
            var bytes = Encoding.UTF8.GetByteCount(item.Content) + 128;
            if (used + bytes > GoalLedgerSettings.MaxObserverInputBytes)
            {
                if (selected.Count == 0)
                    selected.Add(item with
                    {
                        Content = TruncateUtf8(item.Content,
                            GoalLedgerSettings.MaxObserverInputBytes - 256)
                            + "\n[Event content truncated by Harness]"
                    });
                selected.Reverse();
                return FitSerializedInput(selected, previousLedger, earlierEventsOmitted: true);
            }
            selected.Add(item);
            used += bytes;
        }
        selected.Reverse();
        return FitSerializedInput(selected, previousLedger, firstIncluded > 0);
    }

    private static GoalLedgerEventSelection FitSerializedInput(
        List<GoalLedgerObservedEvent> events,
        GoalLedger? previousLedger,
        bool earlierEventsOmitted)
    {
        static int Size(GoalLedger? previous, IReadOnlyList<GoalLedgerObservedEvent> selected,
            bool omitted) => Encoding.UTF8.GetByteCount(GoalLedgerObserver.SystemPrompt)
                + Encoding.UTF8.GetByteCount(
                    GoalLedgerObserver.CreatePayload(previous, selected, omitted));

        while (events.Count > 1
               && Size(previousLedger, events, earlierEventsOmitted)
                    > GoalLedgerSettings.MaxObserverInputBytes)
        {
            events.RemoveAt(0);
            earlierEventsOmitted = true;
        }
        while (events.Count == 1
               && Size(previousLedger, events, earlierEventsOmitted)
                    > GoalLedgerSettings.MaxObserverInputBytes)
        {
            var item = events[0];
            var contentBytes = Encoding.UTF8.GetByteCount(item.Content);
            var totalBytes = Size(previousLedger, events, earlierEventsOmitted);
            var nextLimit = Math.Max(0,
                contentBytes - Math.Max(1_024,
                    totalBytes - GoalLedgerSettings.MaxObserverInputBytes + 256));
            var nextContent = TruncateUtf8(item.Content, nextLimit);
            if (nextContent.Length == item.Content.Length)
                throw new InvalidOperationException(
                    "Goal-ledger observer input could not be bounded.");
            events[0] = item with
            {
                Content = nextContent + "\n[Event content truncated by Harness]"
            };
            earlierEventsOmitted = true;
        }
        if (Size(previousLedger, events, earlierEventsOmitted)
            > GoalLedgerSettings.MaxObserverInputBytes)
            throw new InvalidOperationException("Goal-ledger observer input exceeded its limit.");
        return new(events, earlierEventsOmitted);
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        var builder = new StringBuilder();
        var used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var bytes = rune.Utf8SequenceLength;
            if (used + bytes > maxBytes) break;
            builder.Append(rune.ToString());
            used += bytes;
        }
        return builder.ToString();
    }

    private static void AddIdentity(NpgsqlCommand command, Guid ownerUserId, Guid conversationId)
    {
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
    }

    private static void AddProviderSnapshot(NpgsqlCommand command, ProviderConfig? provider)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid?>("provider_id", NpgsqlDbType.Uuid)
        { TypedValue = provider?.Id });
        command.Parameters.Add(new NpgsqlParameter<string?>("provider_name", NpgsqlDbType.Text)
        { TypedValue = provider?.Name });
        command.Parameters.Add(new NpgsqlParameter<string?>("provider_type", NpgsqlDbType.Text)
        { TypedValue = provider?.Type });
        command.Parameters.Add(new NpgsqlParameter<string?>("provider_base_url", NpgsqlDbType.Text)
        { TypedValue = provider?.BaseUrl?.AbsoluteUri });
        command.Parameters.Add(new NpgsqlParameter<string?>("provider_model", NpgsqlDbType.Text)
        { TypedValue = provider?.Model });
        command.Parameters.Add(new NpgsqlParameter<int?>("provider_timeout", NpgsqlDbType.Integer)
        { TypedValue = provider is null ? null : (int)provider.RequestTimeout.TotalSeconds });
        command.Parameters.AddWithValue("provider_configuration",
            NpgsqlDbType.Jsonb, provider?.ConfigurationJson ?? "{}");
    }

    private static string Bound(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum];
}

internal sealed record GoalLedgerObservationSource(
    Guid AttemptId,
    long Revision,
    Guid SourceMessageId,
    DateTime SourceMessageCreatedAt,
    GoalLedger? PreviousLedger,
    IReadOnlyList<GoalLedgerObservedEvent> Events,
    bool EarlierEventsOmitted);

internal sealed record GoalLedgerEventSelection(
    IReadOnlyList<GoalLedgerObservedEvent> Events,
    bool EarlierEventsOmitted);

internal sealed record GoalLedgerObservedEvent(
    Guid Id,
    string Role,
    string Content,
    DateTime CreatedAt);
