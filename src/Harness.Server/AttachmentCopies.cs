using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Attaches a file that Harness already has to the next message of a conversation (docs/media.md "Attach a file again"): one
/// of an earlier message, a file a tool made, or the picture kept of a file a tool viewed. The conversation gets a file of its
/// own, as from an upload, with a copy in the workspace for the agent. A message's file shares its bytes in the database
/// (message_attachments.content_of), which stay until the last file that needs them is deleted.
/// </summary>
internal static class AttachmentCopies
{
    internal sealed record CopyRequest(Guid? AttachmentId = null, Guid? ToolExecutionId = null);

    private sealed record Source(Guid? AttachmentId, string FileName, string? MediaType, int Length);

    internal static void MapAttachmentCopies(this WebApplication app) =>
        app.MapPost("/api/conversations/{conversationId:guid}/attachments/copy", CopyAsync);

    private static async Task<IResult> CopyAsync(Guid conversationId, CopyRequest request, HttpResponse response,
        IConfiguration configuration, CurrentIdentity identity, AttachmentStaging staging, ILoggerFactory loggerFactory,
        MediaMemoryGate memory, CancellationToken cancellationToken)
    {
        if (request.AttachmentId is null == request.ToolExecutionId is null)
            return Results.BadRequest(new { error = "Send exactly one of attachmentId and toolExecutionId." });
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var owner = identity.User.Id;
        if (await FindAsync(connectionString, owner, request, cancellationToken) is not { } source) return ApiErrors.NotFound("file");
        // The bytes are held for the workspace copy. No connection is open while this waits for room.
        using var lease = await memory.AcquireAsync(source.Length, MediaMemoryGate.RequestWait, cancellationToken);
        if (lease is null) return AttachmentEndpoints.MediaBusy(response, memory, source.Length);
        if (await ReadAsync(connectionString, owner, source.AttachmentId ?? request.ToolExecutionId!.Value,
            source.AttachmentId is null, cancellationToken) is not { } bytes) return ApiErrors.NotFound("file");
        if (!AttachmentLimits.FitsFileLimit(bytes)) return AttachmentEndpoints.FileTooLarge();
        return await AttachmentEndpoints.StageAsync(staging, loggerFactory, owner, conversationId, source.FileName, source.MediaType,
            bytes, source.AttachmentId, cancellationToken);
    }

    // A tool call's own file (generated media) goes before the picture of what it viewed.
    private static async Task<Source?> FindAsync(string connectionString, Guid owner, CopyRequest request, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT id, original_file_name, media_type, byte_length::integer FROM message_attachments
            WHERE owner_user_id=@owner AND (id=@attachment OR source_tool_execution_id=@id);
            SELECT preview.media_type, octet_length({ToolMediaPreviews.Bytes}) {ToolMediaPreviews.OwnedPreview};
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add("attachment", NpgsqlDbType.Uuid).Value = (object?)request.AttachmentId ?? DBNull.Value;
        command.Parameters.Add("id", NpgsqlDbType.Uuid).Value = (object?)request.ToolExecutionId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            return new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt32(3));
        await reader.NextResultAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var mediaType = reader.GetString(0);
        return new(null, ToolMediaPreviews.FileName(mediaType), mediaType, reader.GetInt32(1));
    }

    private static async Task<byte[]?> ReadAsync(string connectionString, Guid owner, Guid id, bool preview, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(preview ? $"SELECT {ToolMediaPreviews.Bytes} {ToolMediaPreviews.OwnedPreview}"
            : $"SELECT {AttachmentSql.Content} FROM message_attachments a WHERE a.id=@id AND a.owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }
}
