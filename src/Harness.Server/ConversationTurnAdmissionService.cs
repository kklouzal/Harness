using Npgsql;

internal enum ConversationTurnAdmissionStatus
{
    Admitted,
    Replayed,
    NotFound,
    ContentConflict,
    ProviderDisabled,
    ProviderUnsupported,
    Busy,
    RequestConflict
}

internal sealed record ConversationTurnAdmissionOutcome(
    ConversationTurnAdmissionStatus Status,
    Guid? ConversationId = null,
    Guid? MessageId = null,
    Guid? RunId = null);

internal sealed class ConversationTurnAdmissionService(
    IConfiguration configuration,
    ProviderPluginDescriptorCatalog providerPlugins,
    RunWorkerWakeSignal runWorkerWakeSignal,
    AssistantDeltaBroadcaster deltaBroadcaster)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ConversationTurnAdmissionOutcome> AdmitAsync(
        Guid ownerUserId,
        Guid conversationId,
        string content,
        string? requestId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        ConversationTurnAdmissionOutcome outcome;
        try
        {
            outcome = await AdmitInTransactionAsync(
                connection, transaction, ownerUserId, conversationId,
                content, requestId, cancellationToken);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "runs_one_active_per_conversation_idx")
        {
            return new(ConversationTurnAdmissionStatus.Busy);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "runs_conversation_request_id_idx")
        {
            return new(ConversationTurnAdmissionStatus.RequestConflict);
        }
        if (outcome.Status == ConversationTurnAdmissionStatus.Admitted)
        {
            await transaction.CommitAsync(cancellationToken);
            runWorkerWakeSignal.Signal();
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        }
        return outcome;
    }

    internal async Task<ConversationTurnAdmissionOutcome> AdmitInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        string content,
        string? requestId,
        CancellationToken cancellationToken)
    {
        const string lockSql = """
            SELECT p.enabled, p.type
            FROM conversations c
            INNER JOIN providers p
                ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id
            FOR UPDATE OF c;
            """;
        const string replaySql = """
            SELECT m.id, m.content, r.id
            FROM runs r
            INNER JOIN messages m
                ON m.run_id = r.id
               AND m.owner_user_id = r.owner_user_id
               AND m.conversation_id = r.conversation_id
               AND m.role = 'user'
            WHERE r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id
              AND r.request_id = @request_id;
            """;
        const string activeSql = "SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id = @conversation_id AND status IN ('queued', 'running'))";
        const string runSql = "INSERT INTO runs (id, owner_user_id, conversation_id, request_id, status) VALUES (@id, @owner_user_id, @conversation_id, @request_id, 'queued')";
        const string messageSql = "INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content) VALUES (@id, @owner_user_id, @conversation_id, @run_id, 0, 'user', @content)";

        await using (var ownerLock = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner_user_id FOR UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await ownerLock.ExecuteScalarAsync(cancellationToken);
        }
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(ConversationTurnAdmissionStatus.NotFound);
            var enabled = reader.GetBoolean(0);
            var providerType = reader.GetString(1);
            await reader.DisposeAsync();
            if (requestId is not null)
            {
                await using var replay = new NpgsqlCommand(replaySql, connection, transaction);
                replay.Parameters.AddWithValue("owner_user_id", ownerUserId);
                replay.Parameters.AddWithValue("conversation_id", conversationId);
                replay.Parameters.AddWithValue("request_id", requestId);
                await using var replayReader = await replay.ExecuteReaderAsync(cancellationToken);
                if (await replayReader.ReadAsync(cancellationToken))
                {
                    if (!string.Equals(replayReader.GetString(1), content,
                            StringComparison.Ordinal))
                        return new(ConversationTurnAdmissionStatus.ContentConflict);
                    return new(ConversationTurnAdmissionStatus.Replayed, conversationId,
                        replayReader.GetGuid(0), replayReader.GetGuid(2));
                }
            }
            if (!enabled)
                return new(ConversationTurnAdmissionStatus.ProviderDisabled);
            if (!providerPlugins.TryGet(providerType, out var descriptor)
                || !descriptor.Supports(ProviderPurpose.Chat))
                return new(ConversationTurnAdmissionStatus.ProviderUnsupported);
        }
        await using (var active = new NpgsqlCommand(activeSql, connection, transaction))
        {
            active.Parameters.AddWithValue("conversation_id", conversationId);
            if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                return new(ConversationTurnAdmissionStatus.Busy);
        }

        var runId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await using (var run = new NpgsqlCommand(runSql, connection, transaction))
        {
            run.Parameters.AddWithValue("id", runId);
            run.Parameters.AddWithValue("owner_user_id", ownerUserId);
            run.Parameters.AddWithValue("conversation_id", conversationId);
            run.Parameters.AddWithValue("request_id", (object?)requestId ?? DBNull.Value);
            await run.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var message = new NpgsqlCommand(messageSql, connection, transaction))
        {
            message.Parameters.AddWithValue("id", messageId);
            message.Parameters.AddWithValue("owner_user_id", ownerUserId);
            message.Parameters.AddWithValue("conversation_id", conversationId);
            message.Parameters.AddWithValue("run_id", runId);
            message.Parameters.AddWithValue("content", content);
            await message.ExecuteNonQueryAsync(cancellationToken);
        }
        return new(ConversationTurnAdmissionStatus.Admitted, conversationId, messageId, runId);
    }
}
