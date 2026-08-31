using System.Net.Http.Headers;
using System.Security.Cryptography;
using Npgsql;

internal sealed record AttachmentMetadata(
    Guid Id,
    string FileName,
    string Kind,
    string? MediaType,
    bool Previewable,
    long ByteLength,
    string Sha256,
    string WorkspacePath,
    DateTime CreatedAt);

internal static class AttachmentLimits
{
    internal const int MaxFilesPerTurn = 8;
    internal const long MaxFileBytes = 10 * 1024 * 1024;
    internal const long MaxTurnBytes = 25 * 1024 * 1024;
    internal const long MaxMultipartBytes = MaxFileBytes + 64 * 1024;
}

internal static class AttachmentMedia
{
    private static readonly IReadOnlyDictionary<string, string> ExtensionMediaTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".avif"] = "image/avif",
            [".bmp"] = "image/bmp",
            [".ico"] = "image/x-icon",
            [".mp3"] = "audio/mpeg",
            [".wav"] = "audio/wav",
            [".ogg"] = "audio/ogg",
            [".oga"] = "audio/ogg",
            [".opus"] = "audio/ogg",
            [".flac"] = "audio/flac",
            [".aac"] = "audio/aac",
            [".m4a"] = "audio/mp4",
            [".mp4"] = "video/mp4",
            [".m4v"] = "video/mp4",
            [".webm"] = "video/webm",
            [".ogv"] = "video/ogg",
            [".mov"] = "video/quicktime"
        };

    private static readonly HashSet<string> PreviewMediaTypes = new(
        [
            "image/jpeg", "image/png", "image/gif", "image/webp", "image/avif",
            "image/bmp", "image/x-icon",
            "audio/mpeg", "audio/wav", "audio/x-wav", "audio/ogg", "audio/webm",
            "audio/mp4", "audio/flac", "audio/aac",
            "video/mp4", "video/webm", "video/ogg", "video/quicktime"
        ], StringComparer.Ordinal);

    internal static (string Kind, string? MediaType) Classify(
        string? declaredMediaType, string fileName)
    {
        string? mediaType = null;
        if (!string.IsNullOrWhiteSpace(declaredMediaType)
            && MediaTypeHeaderValue.TryParse(declaredMediaType, out var parsed)
            && parsed.MediaType is { Length: > 0 } parsedType)
            mediaType = parsedType.ToLowerInvariant();
        if (mediaType is null or "application/octet-stream")
            ExtensionMediaTypes.TryGetValue(Path.GetExtension(fileName), out mediaType);

        var kind = mediaType switch
        {
            "image/svg+xml" => "file",
            { } value when value.StartsWith("image/", StringComparison.Ordinal) => "image",
            { } value when value.StartsWith("video/", StringComparison.Ordinal) => "video",
            { } value when value.StartsWith("audio/", StringComparison.Ordinal) => "audio",
            _ => "file"
        };
        return (kind, mediaType);
    }

    internal static bool CanPreview(string kind, string? mediaType) =>
        mediaType is not null
        && PreviewMediaTypes.Contains(mediaType)
        && kind switch
        {
            "image" => mediaType.StartsWith("image/", StringComparison.Ordinal),
            "video" => mediaType.StartsWith("video/", StringComparison.Ordinal),
            "audio" => mediaType.StartsWith("audio/", StringComparison.Ordinal),
            _ => false
        };
}

internal static class AttachmentEndpoints
{
    internal static void MapAttachments(this WebApplication app)
    {
        app.MapGet("/api/conversations/{conversationId:guid}/attachments", ListStagedAsync);
        app.MapPost("/api/conversations/{conversationId:guid}/attachments", UploadAsync)
            .DisableAntiforgery();
        app.MapDelete("/api/conversations/{conversationId:guid}/attachments/{attachmentId:guid}", DeleteStagedAsync);
        app.MapGet("/api/attachments/{attachmentId:guid}/content", DownloadAsync);
        app.MapGet("/api/attachments/{attachmentId:guid}/preview", PreviewAsync);
    }

    private static async Task<IResult> ListStagedAsync(
        Guid conversationId, IConfiguration configuration, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'), workspace_relative_path, created_at
            FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND message_id IS NULL
            ORDER BY created_at, id;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return Results.NotFound();
        await reader.NextResultAsync(cancellationToken);
        var result = new List<AttachmentMetadata>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(Read(reader));
        return Results.Ok(result);
    }

    private static async Task<IResult> UploadAsync(
        Guid conversationId, HttpRequest request, IConfiguration configuration,
        CurrentIdentity identity, WorkspaceSettings workspaces,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
            return Invalid("Upload must use multipart/form-data.");
        if (request.ContentLength is > AttachmentLimits.MaxMultipartBytes)
            return TooLarge();

        IFormCollection form;
        try { form = await request.ReadFormAsync(cancellationToken); }
        catch (InvalidDataException) { return TooLarge(); }
        if (form.Files.Count != 1)
            return Invalid("Upload exactly one file per request.");
        var file = form.Files[0];
        if (file.Length > AttachmentLimits.MaxFileBytes) return TooLarge();
        if (file.Length < 0) return Invalid("File length is invalid.");
        if (!TryFileName(file.FileName, out var fileName))
            return Invalid("File name is invalid or too long for the workspace filesystem.");
        var declaredMediaType = string.IsNullOrWhiteSpace(file.ContentType)
            ? null : file.ContentType.Trim();
        if (declaredMediaType?.Length > 200 || declaredMediaType?.Any(char.IsControl) == true)
            return Invalid("Media type must not exceed 200 characters.");
        var (kind, mediaType) = AttachmentMedia.Classify(declaredMediaType, fileName);

        byte[] bytes;
        await using (var input = file.OpenReadStream())
        await using (var buffer = new MemoryStream((int)file.Length))
        {
            await input.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }
        if (bytes.LongLength != file.Length) return Invalid("Uploaded file length changed during transfer.");

        const string conversationSql = """
            SELECT agent_id FROM conversations
            WHERE id=@conversation AND owner_user_id=@owner
            FOR UPDATE;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid agentId;
        await using (var command = new NpgsqlCommand(conversationSql, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", identity.User.Id);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is null) return Results.NotFound();
            agentId = (Guid)value;
        }
        await using (var command = new NpgsqlCommand("""
            SELECT count(*), COALESCE(sum(byte_length), 0)
            FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id IS NULL;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", identity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) >= AttachmentLimits.MaxFilesPerTurn
                || reader.GetInt64(1) + bytes.LongLength > AttachmentLimits.MaxTurnBytes)
                return Results.Json(new
                {
                    error = $"A turn may stage at most {AttachmentLimits.MaxFilesPerTurn} files totaling 25 MiB."
                }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var id = Guid.NewGuid();
        var relative = Path.Combine("inbox", id.ToString("D"), fileName).Replace(Path.DirectorySeparatorChar, '/');
        var workspace = workspaces.EnsureAgentWorkspace(agentId);
        var inbox = Path.Combine(workspace, "inbox");
        Directory.CreateDirectory(inbox);
        if ((File.GetAttributes(inbox) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Attachment inbox must not be a symbolic link.");
        var directory = Path.Combine(inbox, id.ToString("D"));
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Attachment workspace directory must not be a symbolic link.");
        var destination = Path.Combine(directory, fileName);
        try
        {
            await File.WriteAllBytesAsync(destination, bytes, cancellationToken);
            const string insertSql = """
                INSERT INTO message_attachments
                    (id, owner_user_id, agent_id, conversation_id, original_file_name,
                     kind, media_type, byte_length, sha256, content, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                        @length, @sha256, @content, @path)
                RETURNING id, original_file_name, kind, media_type, byte_length,
                          encode(sha256, 'hex'), workspace_relative_path, created_at;
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", identity.User.Id);
            insert.Parameters.AddWithValue("agent", agentId);
            insert.Parameters.AddWithValue("conversation", conversationId);
            insert.Parameters.AddWithValue("name", fileName);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("media", (object?)mediaType ?? DBNull.Value);
            insert.Parameters.AddWithValue("length", bytes.LongLength);
            insert.Parameters.AddWithValue("sha256", SHA256.HashData(bytes));
            insert.Parameters.AddWithValue("content", bytes);
            insert.Parameters.AddWithValue("path", relative);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var metadata = Read(reader);
            await reader.DisposeAsync();
            await transaction.CommitAsync(cancellationToken);
            return Results.Json(metadata, statusCode: StatusCodes.Status201Created);
        }
        catch
        {
            TryDeleteWorkspaceCopy(directory, destination);
            throw;
        }
    }

    private static async Task<IResult> DeleteStagedAsync(
        Guid conversationId, Guid attachmentId, IConfiguration configuration,
        CurrentIdentity identity, WorkspaceSettings workspaces, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT agent_id, workspace_relative_path
            FROM message_attachments
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND message_id IS NULL
            FOR UPDATE;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        var agentId = reader.GetGuid(0);
        var relative = reader.GetString(1);
        await reader.DisposeAsync();
        if (!AttachmentWorkspace.TryDeleteManagedCopy(
                workspaces, attachmentId, agentId, relative))
            return Results.Json(new
            {
                error = "The staged attachment could not be removed from its managed workspace path."
            }, statusCode: StatusCodes.Status500InternalServerError);
        await using (var delete = new NpgsqlCommand("""
            DELETE FROM message_attachments
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND message_id IS NULL;
            """, connection, transaction))
        {
            delete.Parameters.AddWithValue("id", attachmentId);
            delete.Parameters.AddWithValue("conversation", conversationId);
            delete.Parameters.AddWithValue("owner", identity.User.Id);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> DownloadAsync(
        Guid attachmentId, IConfiguration configuration, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT content, original_file_name
            FROM message_attachments
            WHERE id=@id AND owner_user_id=@owner AND message_id IS NOT NULL;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        return Results.File(reader.GetFieldValue<byte[]>(0), "application/octet-stream",
            reader.GetString(1), enableRangeProcessing: true);
    }

    private static async Task<IResult> PreviewAsync(
        Guid attachmentId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT content, kind, media_type, encode(sha256, 'hex')
            FROM message_attachments
            WHERE id=@id AND owner_user_id=@owner;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        var kind = reader.GetString(1);
        var mediaType = reader.IsDBNull(2) ? null : reader.GetString(2);
        if (!AttachmentMedia.CanPreview(kind, mediaType)) return Results.NotFound();
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        response.Headers.CacheControl = "private, max-age=31536000, immutable";
        var entityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
            $"\"{reader.GetString(3)}\"");
        return Results.File(reader.GetFieldValue<byte[]>(0), mediaType!,
            enableRangeProcessing: true, entityTag: entityTag);
    }

    internal static AttachmentMetadata Read(NpgsqlDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetString(offset + 1), reader.GetString(offset + 2),
        reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3),
        AttachmentMedia.CanPreview(reader.GetString(offset + 2),
            reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3)),
        reader.GetInt64(offset + 4), reader.GetString(offset + 5),
        reader.GetString(offset + 6), reader.GetDateTime(offset + 7));

    private static bool TryFileName(string input, out string result)
    {
        result = Path.GetFileName(input).Trim();
        if (result.Length is < 1 or > 255 || result is "." or ".."
            || System.Text.Encoding.UTF8.GetByteCount(result) > 240
            || result.Any(char.IsControl)) return false;
        result = string.Concat(result.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        return result.Length > 0;
    }

    private static void TryDeleteWorkspaceCopy(string directory, string file)
    {
        try
        {
            File.Delete(file);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static IResult Invalid(string error) => Results.BadRequest(new { error });
    private static IResult TooLarge() => Results.Json(
        new { error = "Each file must be no larger than 10 MiB." },
        statusCode: StatusCodes.Status413PayloadTooLarge);
}

internal static class AttachmentWorkspace
{
    internal static bool TryDeleteManagedCopy(
        WorkspaceSettings workspaces,
        Guid attachmentId,
        Guid agentId,
        string relativePath)
    {
        try
        {
            var workspace = Path.GetFullPath(Path.Combine(
                workspaces.RootPath, agentId.ToString("D")));
            var destination = Path.GetFullPath(Path.Combine(workspace, relativePath));
            var directory = Path.GetDirectoryName(destination);
            var inbox = directory is null ? null : Path.GetDirectoryName(directory);
            if (directory is null
                || inbox is null
                || !destination.StartsWith(
                    workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(directory), attachmentId.ToString("D"),
                    StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(inbox), "inbox", StringComparison.Ordinal)
                || (Directory.Exists(workspaces.RootPath)
                    && (File.GetAttributes(workspaces.RootPath)
                        & FileAttributes.ReparsePoint) != 0)
                || (Directory.Exists(workspace)
                    && (File.GetAttributes(workspace) & FileAttributes.ReparsePoint) != 0)
                || (Directory.Exists(inbox)
                    && (File.GetAttributes(inbox) & FileAttributes.ReparsePoint) != 0)
                || (Directory.Exists(directory)
                    && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0))
                return false;
            if (File.Exists(destination)) File.Delete(destination);
            if (Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
            return !File.Exists(destination);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}
