using Npgsql;

internal static class ExecutionScopeEndpoints
{
    internal static void MapExecutionScopeEndpoints(this WebApplication app) =>
        app.MapGet("/api/conversations/{conversationId:guid}/execution-scopes", ReadAsync);

    private static async Task<IResult> ReadAsync(Guid conversationId, CurrentIdentity identity,
        IConfiguration configuration, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner),
                COALESCE((SELECT scope.kind<>'ordinary' FROM runs latest
                    JOIN execution_scopes scope ON scope.id=latest.execution_scope_id
                    WHERE latest.conversation_id=@conversation AND latest.owner_user_id=@owner
                    ORDER BY latest.created_at DESC,latest.id DESC LIMIT 1),false);
            SELECT candidate.id,candidate.created_at,scope.kind
            FROM execution_scopes scope
            -- Any ordinary run resolves the same scope; keep its selector stable as runs append.
            JOIN LATERAL (
                SELECT id,created_at FROM runs
                WHERE execution_scope_id=scope.id
                    AND (scope.kind='ordinary' OR id=scope.root_run_id)
                ORDER BY created_at,id LIMIT 1
            ) candidate ON true
            WHERE scope.conversation_id=@conversation AND scope.owner_user_id=@owner
                AND scope.kind IN ('ordinary','isolated')
            ORDER BY (scope.kind='ordinary') DESC,candidate.created_at DESC,candidate.id DESC LIMIT 101;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        var selectionRequired = reader.GetBoolean(1);
        await reader.NextResultAsync(cancellationToken);
        var scopes = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
            scopes.Add(new { resumeRunId = reader.GetGuid(0), createdAt = reader.GetDateTime(1), kind = reader.GetString(2) });
        return Results.Ok(new { selectionRequired, scopes });
    }
}
