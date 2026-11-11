using Npgsql;

// Call arguments are immutable audit data, apart from explicit payload retirement.
// Read one owned row on demand; large received/normalized arguments never enter
// transcript lists or live windows. Storage bounds each argument string to 1 MiB.
internal static class ToolCallDetails
{
    internal static void MapToolCallDetails(this WebApplication app) =>
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/call", ReadAsync);

    private static async Task<IResult> ReadAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT tool.provider_tool_name, tool.provider_arguments_json,
                   tool.provider_received_tool_name, tool.provider_received_arguments_json,
                   tool.provider_correction_note, tool.raw_payload_retired_at
            FROM tool_executions tool
            INNER JOIN conversations conversation ON conversation.id = tool.conversation_id
                AND conversation.owner_user_id = tool.owner_user_id
            WHERE tool.id = @id AND tool.owner_user_id = @owner
            """, connection);
        command.Parameters.AddWithValue("id", toolExecutionId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        response.Headers.CacheControl = "private, no-store";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("tool call");
        return Results.Ok(new CallDetail(
            toolExecutionId,
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetDateTime(5)));
    }

    // A null received field means unchanged from the corresponding normalized
    // field, unless RawPayloadRetiredAt says the original payload was retired.
    private sealed record CallDetail(
        Guid Id, string? ProviderToolName, string? ProviderArgumentsJson,
        string? ProviderReceivedToolName, string? ProviderReceivedArgumentsJson,
        string? ProviderCorrectionNote, DateTime? RawPayloadRetiredAt);
}
