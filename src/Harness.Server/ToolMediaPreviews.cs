using Npgsql;

// UI persistence only. This snapshot never enters transcript reconstruction.
internal sealed record HarnessMediaSnapshot(byte[] Content, string MediaType, byte[] Sha256);
internal sealed record ToolMediaPreviewMetadata(string Kind, string MediaType, int ByteLength);

internal static class ToolMediaPreviews
{
    internal static void MapToolMediaPreviews(this WebApplication app)
    {
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/media", MetadataAsync);
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/media/content", ContentAsync);
    }

    // A branch's preview shares the bytes of its original's (content_of).
    internal const string Bytes =
        "COALESCE(preview.content, (SELECT holder.content FROM tool_media_previews holder WHERE holder.tool_execution_id=preview.content_of))";

    internal const string OwnedPreview = """
        FROM tool_media_previews preview
        INNER JOIN tool_executions tool ON tool.id=preview.tool_execution_id
        WHERE tool.id=@id AND tool.owner_user_id=@owner
          AND tool.status='succeeded'
        """;

    internal static async Task<IResult> MetadataAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT preview.media_type, octet_length({Bytes}) " + OwnedPreview, connection);
        command.Parameters.AddWithValue("id", toolExecutionId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        response.Headers.CacheControl = "private, no-store";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("media preview");
        var mediaType = reader.GetString(0);
        var kind = Kind(mediaType);
        return kind is null ? ApiErrors.NotFound("media preview")
            : Results.Ok(new ToolMediaPreviewMetadata(kind, mediaType, reader.GetInt32(1)));
    }

    internal static async Task<IResult> ContentAsync(
        Guid toolExecutionId, bool? download, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT {Bytes}, preview.media_type, encode(preview.sha256, 'hex') " + OwnedPreview, connection);
        command.Parameters.AddWithValue("id", toolExecutionId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        response.Headers.CacheControl = "private, no-store";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        var mediaType = reader.GetString(1);
        if (Kind(mediaType) is null) return Results.NotFound();
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return Results.File(reader.GetFieldValue<byte[]>(0), mediaType,
            fileDownloadName: download == true ? FileName(mediaType) : null,
            enableRangeProcessing: true,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{reader.GetString(2)}\""));
    }

    internal static string FileName(string mediaType) => "viewed-media" + mediaType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "video/mp4" => ".mp4",
        "audio/wav" => ".wav",
        _ => ".mkv"
    };

    private static string? Kind(string mediaType) => mediaType switch
    {
        "image/png" or "image/jpeg" or "image/webp" => "image",
        "video/mp4" or "video/x-matroska" => "video",
        "audio/wav" => "audio",
        _ => null
    };
}
