using Npgsql;
using NpgsqlTypes;

internal sealed record ConversationMaintenanceFailureResponse(
    Guid ExecutionScopeId, string Kind, string State, string Phase,
    Guid? ProviderId, string? ProviderName, string? ProviderModel, string Diagnostic,
    DateTime FirstFailedAt, DateTime LastFailedAt, long FailureCount, DateTime? ResolvedAt, Guid FailureId);

// One latest failure episode per scope/kind. A versioned resolution never clears
// a failure published by a concurrent pass after the successful pass started.
internal static class ConversationMaintenanceFailures
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS conversation_maintenance_failures (
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            execution_scope_id uuid NOT NULL,
            kind text NOT NULL CHECK(kind IN ('conversation','toolPair')),
            state text NOT NULL CHECK(state IN ('failed','resolved')),
            phase text NOT NULL CHECK(phase IN ('measurement','preparation','summarization','persistence')),
            provider_id uuid, provider_name text, provider_model text,
            diagnostic text NOT NULL CHECK(char_length(diagnostic) BETWEEN 1 AND 1000),
            first_failed_at timestamptz NOT NULL, last_failed_at timestamptz NOT NULL,
            failure_count bigint NOT NULL CHECK(failure_count BETWEEN 1 AND 9007199254740991),
            resolved_at timestamptz, latest_failure_id uuid NOT NULL,
            PRIMARY KEY(execution_scope_id,kind),
            FOREIGN KEY(conversation_id,owner_user_id)
                REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(execution_scope_id,owner_user_id,conversation_id)
                REFERENCES execution_scopes(id,owner_user_id,conversation_id) ON DELETE CASCADE,
            CHECK(provider_name IS NULL OR char_length(provider_name) BETWEEN 1 AND 100),
            CHECK(provider_model IS NULL OR char_length(provider_model) BETWEEN 1 AND 500),
            CHECK(first_failed_at<=last_failed_at),
            CHECK(isfinite(first_failed_at) AND isfinite(last_failed_at)
                AND (resolved_at IS NULL OR isfinite(resolved_at))),
            CONSTRAINT maintenance_failure_lifecycle CHECK((state='failed' AND resolved_at IS NULL)
                OR (state='resolved' AND resolved_at IS NOT NULL AND resolved_at>=last_failed_at))
        );
        """;

    internal static async Task<Guid?> ReadVersionAsync(string connectionString, Guid owner,
        Guid conversation, Guid scope, string kind, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT latest_failure_id FROM conversation_maintenance_failures
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND execution_scope_id=@scope AND kind=@kind AND state='failed';
            """, connection);
        Identity(command, owner, conversation, scope, kind);
        return await command.ExecuteScalarAsync(token) is Guid version ? version : null;
    }

    internal static async Task RecordAsync(string connectionString, Guid owner,
        Guid conversation, Guid scope, string kind, string phase, ProviderConfig? provider,
        Exception failure, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversation_maintenance_failures(owner_user_id,conversation_id,
                execution_scope_id,kind,state,phase,provider_id,provider_name,provider_model,
                diagnostic,first_failed_at,last_failed_at,failure_count,latest_failure_id)
            VALUES(@owner,@conversation,@scope,@kind,'failed',@phase,@provider,@name,@model,
                @diagnostic,clock_timestamp(),clock_timestamp(),1,@version)
            ON CONFLICT(execution_scope_id,kind) DO UPDATE SET
                state='failed',phase=excluded.phase,provider_id=excluded.provider_id,
                provider_name=excluded.provider_name,provider_model=excluded.provider_model,
                diagnostic=excluded.diagnostic,
                first_failed_at=CASE WHEN conversation_maintenance_failures.state='resolved'
                    THEN excluded.first_failed_at ELSE conversation_maintenance_failures.first_failed_at END,
                last_failed_at=GREATEST(conversation_maintenance_failures.last_failed_at,excluded.last_failed_at),
                failure_count=CASE WHEN conversation_maintenance_failures.state='resolved' THEN 1
                    ELSE conversation_maintenance_failures.failure_count+1 END,
                resolved_at=NULL,latest_failure_id=excluded.latest_failure_id
            WHERE conversation_maintenance_failures.owner_user_id=excluded.owner_user_id
              AND conversation_maintenance_failures.conversation_id=excluded.conversation_id;
            """, connection);
        Identity(command, owner, conversation, scope, kind);
        command.Parameters.AddWithValue("phase", phase);
        command.Parameters.Add("provider", NpgsqlDbType.Uuid).Value = (object?)provider?.Id ?? DBNull.Value;
        command.Parameters.Add("name", NpgsqlDbType.Text).Value = (object?)provider?.Name ?? DBNull.Value;
        command.Parameters.Add("model", NpgsqlDbType.Text).Value = (object?)provider?.Model ?? DBNull.Value;
        command.Parameters.AddWithValue("diagnostic", Diagnostic(failure));
        command.Parameters.AddWithValue("version", Guid.NewGuid());
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Maintenance diagnostic ownership or lifecycle changed during recording.");
    }

    internal static Task RecordPreservingFailureAsync(string connectionString, Guid owner,
        Guid conversation, Guid scope, string kind, string phase, ProviderConfig? provider,
        Exception failure, CancellationToken token) => PreserveFailureAsync(
            () => RecordAsync(connectionString, owner, conversation, scope, kind, phase, provider, failure, token),
            failure, token);

    internal static async Task PreserveFailureAsync(Func<Task> publish, Exception primary, CancellationToken token)
    {
        try { await publish(); }
        catch (Exception secondary)
        {
            var combined = new AggregateException("Maintenance failed and its diagnostic could not be persisted.", primary, secondary);
            if (token.IsCancellationRequested)
                throw new OperationCanceledException("Maintenance diagnostic recording was cancelled.", combined, token);
            throw combined;
        }
    }

    internal static async Task ResolveAsync(string connectionString, Guid owner,
        Guid conversation, Guid scope, string kind, Guid? version, CancellationToken token)
    {
        if (version is null) return;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_maintenance_failures SET state='resolved',
                resolved_at=GREATEST(last_failed_at,clock_timestamp())
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND execution_scope_id=@scope AND kind=@kind AND state='failed'
              AND latest_failure_id=@version;
            """, connection);
        Identity(command, owner, conversation, scope, kind);
        command.Parameters.AddWithValue("version", version.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    // The owner dismisses a resolved notice: its row is removed. A failed episode
    // stays until maintenance succeeds. A slow dismissal must not delete the next
    // episode if it too has already resolved. Older clients omit the version.
    internal static async Task<bool> DismissResolvedAsync(string connectionString, Guid owner,
        Guid conversation, Guid scope, string kind, Guid? expectedFailureId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            DELETE FROM conversation_maintenance_failures
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND execution_scope_id=@scope AND kind=@kind AND state='resolved'
              AND (@expected IS NULL OR latest_failure_id=@expected);
            """, ownerDb.Connection, ownerDb.Transaction);
        Identity(command, owner, conversation, scope, kind);
        command.Parameters.Add("expected", NpgsqlDbType.Uuid).Value = (object?)expectedFailureId ?? DBNull.Value;
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    internal static void MapMaintenanceFailureEndpoints(this WebApplication app) =>
        app.MapDelete("/api/conversations/{conversationId:guid}/maintenance-failures/{scopeId:guid}/{kind}", DismissAsync);

    private static async Task<IResult> DismissAsync(Guid conversationId, Guid scopeId, string kind, Guid? expectedFailureId,
        IConfiguration configuration, CurrentIdentity currentIdentity, AssistantDeltaBroadcaster broadcaster,
        CancellationToken cancellationToken)
    {
        if (kind is not ("conversation" or "toolPair"))
            return Results.BadRequest(new { error = "kind must be conversation or toolPair.", code = "invalid_request" });
        if (!await DismissResolvedAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id,
                conversationId, scopeId, kind, expectedFailureId, cancellationToken))
            return Results.Conflict(new
            {
                error = expectedFailureId.HasValue ? "That notice changed or was already dismissed." : "There is no resolved maintenance notice to dismiss.",
                code = "maintenance_notice_not_resolved"
            });
        broadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        return Results.NoContent();
    }

    internal static async Task<IReadOnlyList<ConversationMaintenanceFailureResponse>> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid conversation, Guid? run, CancellationToken token)
    {
        var sql = $"""
            SELECT execution_scope_id,kind,state,phase,provider_id,provider_name,provider_model,
                   diagnostic,first_failed_at,last_failed_at,failure_count,resolved_at,latest_failure_id
            FROM conversation_maintenance_failures
            WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
              AND execution_scope_id={ExecutionScopes.ContextSelectionSql}
            ORDER BY kind LIMIT 2;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", owner);
        command.Parameters.AddWithValue("conversation_id", conversation);
        command.Parameters.Add("scope_run", NpgsqlDbType.Uuid).Value = (object?)run ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<ConversationMaintenanceFailureResponse>(2);
        while (await reader.ReadAsync(token)) result.Add(new(reader.GetGuid(0), reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7), reader.GetDateTime(8), reader.GetDateTime(9), reader.GetInt64(10),
            reader.IsDBNull(11) ? null : reader.GetDateTime(11), reader.GetGuid(12)));
        return result;
    }

    internal static string Diagnostic(Exception failure) => failure switch
    {
        CompactionContextChangedException => "Maintenance source or counted context changed while work was in flight; no stale projection was published.",
        ProviderContextDiagnosticException context when context.Message == MaintenancePromptMeasurement.MissingUserDiagnostic
            => "No retained user message was available for a native-template-valid maintenance window; original context was retained.",
        ProviderContextDiagnosticException context when context.Message == MaintenancePromptMeasurement.MissingQueryDiagnostic
            => "Retained users contain only protocol tool-response wrappers, not a native user query anchor; original context was retained.",
        ProviderContextUnavailableException => "Native prompt measurement was unavailable or rejected; original context was retained.",
        CompactionProviderUnavailableException { OverlongCharacters: not null }
            => "The model's summary did not fit its limit; original context was retained.",
        CompactionProviderUnavailableException { InnerException: OperationCanceledException or ProviderUnavailableException { InnerException: OperationCanceledException } }
            => "The compaction provider did not answer within its time limit; original context was retained.",
        ProviderProtocolException or CompactionProviderUnavailableException { InnerException: ProviderProtocolException } => "Provider returned invalid metadata or summary output; original context was retained.",
        CompactionProviderUnavailableException => "Compaction provider was unavailable; original context was retained.",
        OperationCanceledException or TimeoutException => "Maintenance provider operation timed out; original context was retained.",
        NpgsqlException => "Maintenance storage operation failed; refresh durable state before retrying.",
        _ => "Maintenance preparation or persistence failed; refresh durable state before retrying."
    };

    private static void Identity(NpgsqlCommand command, Guid owner, Guid conversation, Guid scope, string kind)
    {
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("kind", kind);
    }

    internal static void MapConversationMaintenanceFailures(this WebApplication app) =>
        app.MapGet("/api/conversations/{conversationId:guid}/maintenance-failures", async (
            Guid conversationId, Guid? runId, IConfiguration configuration, CurrentIdentity identity,
            CancellationToken token) =>
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
            var connection = ownerDb.Connection;
            await using var exists = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner)
                    AND (@run IS NULL OR EXISTS(SELECT 1 FROM runs
                        WHERE id=@run AND conversation_id=@conversation AND owner_user_id=@owner));
                """, connection);
            exists.Parameters.AddWithValue("owner", identity.User.Id);
            exists.Parameters.AddWithValue("conversation", conversationId);
            exists.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)runId ?? DBNull.Value;
            if (await exists.ExecuteScalarAsync(token) is not true) return ApiErrors.NotFound("conversation");
            return Results.Ok(await ReadAsync(connection, null, identity.User.Id, conversationId, runId, token));
        });
}
