using System.Data.Common;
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
    DateTime CreatedAt)
{
    internal static AttachmentMetadata Read(DbDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetString(offset + 1), reader.GetString(offset + 2),
        reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3),
        AttachmentMedia.CanPreview(reader.GetString(offset + 2),
            reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3)),
        reader.GetInt64(offset + 4), reader.GetString(offset + 5),
        reader.GetString(offset + 6), reader.GetDateTime(offset + 7));

    // The result set is already ordered and scoped by its caller. Consume only
    // that set; advancing/disposing the reader remains the query owner's job.
    internal static async Task<Dictionary<Guid, List<AttachmentMetadata>>> ReadByMessageAsync(
        DbDataReader reader, CancellationToken cancellationToken)
    {
        var attachments = new Dictionary<Guid, List<AttachmentMetadata>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var messageId = reader.GetGuid(0);
            if (!attachments.TryGetValue(messageId, out var list))
                attachments[messageId] = list = [];
            list.Add(Read(reader, 1));
        }
        return attachments;
    }
}

internal static class AttachmentLimits
{
    internal const int MaxFilesPerTurn = 6;
    internal const long MaxFileBytes = 25 * 1024 * 1024;
    internal const long MaxTurnBytes = 150 * 1024 * 1024;
    internal const string TurnLimitDescription = "6 files, 25 MiB per file, and 150 MiB total";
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
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/image", PreviewGeneratedImageAsync);
        app.MapToolMediaPreviews();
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
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id IS NULL AND source_tool_execution_id IS NULL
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
        while (await reader.ReadAsync(cancellationToken)) result.Add(AttachmentMetadata.Read(reader));
        return Results.Ok(result);
    }

    private static async Task<IResult> UploadAsync(
        Guid conversationId, HttpRequest request, IConfiguration configuration,
        CurrentIdentity identity, WorkspaceSettings workspaces,
        ILoggerFactory loggerFactory,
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
              AND message_id IS NULL AND source_tool_execution_id IS NULL;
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
                    error = $"A turn may stage at most {AttachmentLimits.TurnLimitDescription}."
                }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var id = Guid.NewGuid();
        var hash = SHA256.HashData(bytes);
        var relative = Path.Combine("inbox", id.ToString("D"), fileName).Replace(Path.DirectorySeparatorChar, '/');
        var workspace = workspaces.EnsureAgentWorkspace(agentId);
        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
            relative, workspace, bytes, cancellationToken);
        try
        {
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
            insert.Parameters.AddWithValue("sha256", hash);
            insert.Parameters.AddWithValue("content", bytes);
            insert.Parameters.AddWithValue("path", relative);
            AttachmentMetadata metadata;
            await using (var insertedReader = await insert.ExecuteReaderAsync(cancellationToken))
            {
                await insertedReader.ReadAsync(cancellationToken);
                metadata = AttachmentMetadata.Read(insertedReader);
            }
            await ManagedAttachmentPublication.CommitAsync(connection, transaction,
                configuration.GetConnectionString("Postgres")!, createdFile,
                new(id, identity.User.Id, agentId, conversationId, fileName, kind, mediaType,
                    bytes.LongLength, hash, relative), cancellationToken);
            return Results.Json(metadata, statusCode: StatusCodes.Status201Created);
        }
        catch (AttachmentPublicationUnconfirmedException failure)
        {
            createdFile.Rollback(failure); // Retained by the unconfirmed publication owner.
            var logger = loggerFactory.CreateLogger("Harness.AttachmentPublication");
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                "Attachment {AttachmentId} publication could not complete its acknowledgement/retirement; " +
                "its managed copy remains retained. Failure category: {FailureCategory}.",
                failure.AttachmentId, failure.InnerException?.GetType().Name ?? "unknown");
            return Results.Json(new
            {
                error = failure.Message,
                attachmentId = failure.AttachmentId,
                workspacePath = failure.WorkspacePath,
                publicationUnconfirmed = !failure.PublicationConfirmed,
                publicationConfirmed = failure.PublicationConfirmed
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception failure)
        {
            createdFile.Rollback(failure);
            throw;
        }
    }

    private static async Task<IResult> DeleteStagedAsync(
        Guid conversationId, Guid attachmentId, IConfiguration configuration,
        CurrentIdentity identity, WorkspaceSettings workspaces, CancellationToken cancellationToken,
        bool confirmMissingCopies = false)
    {
        var sql = $"""
            SELECT {ManagedAttachmentRetirements.Columns}
            FROM message_attachments
            WHERE id=@id AND conversation_id=@conversation AND owner_user_id=@owner
              AND message_id IS NULL AND source_tool_execution_id IS NULL
            FOR UPDATE;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, identity.User.Id, cancellationToken))
            return Results.NotFound();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        ManagedAttachmentRetirement? copy;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            copy = await reader.ReadAsync(cancellationToken) ? ManagedAttachmentRetirement.Read(reader) : null;
        }
        try
        {
            if (copy is null)
            {
                // This is deliberate same-ID reconciliation, not replay of an
                // ambiguous database mutation. Retired ownership survives parents.
                await transaction.RollbackAsync(cancellationToken);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                copy = await ManagedAttachmentRetirements.ReadOwnedAsync(
                    configuration.GetConnectionString("Postgres")!, identity.User.Id,
                    conversationId, attachmentId, cancellationToken);
                if (copy is null) return Results.NotFound();
            }
            else
            {
                if (confirmMissingCopies)
                    return Results.BadRequest(new { error = "Missing-copy confirmation applies only to an already retired attachment." });
                await ManagedAttachmentRetirements.RecordAsync(connection, transaction, copy,
                    "user_deleted", cancellationToken);
                await ManagedAttachmentRetirements.CommitAsync(connection, transaction,
                    configuration.GetConnectionString("Postgres")!, [copy], cancellationToken);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
            }
            await ManagedAttachmentRetirements.CleanupAsync(configuration.GetConnectionString("Postgres")!,
                workspaces, copy, explicitReconciliation: true, cancellationToken, confirmMissingCopies);
            return Results.NoContent();
        }
        catch (AttachmentRetirementCleanupException failure)
        {
            return Results.Json(new
            {
                error = failure.Message,
                attachmentId,
                stagedRetired = true,
                cleanupPending = true,
                workspacePath = failure.Copy.WorkspacePath,
                quarantinePath = failure.Copy.QuarantinePath,
                errorCode = failure.ErrorCode
            },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (AttachmentRetirementUnconfirmedException failure)
        {
            return Results.Json(new
            {
                error = failure.Message,
                attachmentId,
                stagedRetired = failure.RetirementConfirmed,
                retirementUnconfirmed = !failure.RetirementConfirmed,
                cleanupPending = true,
                workspacePath = copy?.WorkspacePath
            },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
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

    private static Task<IResult> PreviewAsync(
        Guid attachmentId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken) =>
        ServePreviewAsync(attachmentId, false, response, configuration, identity, cancellationToken);

    internal static Task<IResult> PreviewGeneratedImageAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken) =>
        ServePreviewAsync(toolExecutionId, true, response, configuration, identity, cancellationToken);

    private static async Task<IResult> ServePreviewAsync(
        Guid id, bool generatedImage, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        var sql = generatedImage ? """
            SELECT a.content, a.kind, a.media_type, encode(a.sha256, 'hex')
            FROM message_attachments a
            INNER JOIN tool_executions t ON t.id=a.source_tool_execution_id
              AND t.owner_user_id=a.owner_user_id AND t.conversation_id=a.conversation_id
            WHERE t.id=@id AND a.owner_user_id=@owner
              AND t.provider_tool_name='image_generate' AND t.status='succeeded' AND a.kind='image';
            """ : """
            SELECT content, kind, media_type, encode(sha256, 'hex')
            FROM message_attachments
            WHERE id=@id AND owner_user_id=@owner;
            """;
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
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

    internal static bool TryFileName(string input, out string result)
    {
        if (!TextBounds.IsPersistable(input)) { result = string.Empty; return false; }
        result = Path.GetFileName(input).Trim();
        if (input.Contains('/') || input.Contains('\\')
            || result.Length is < 1 or > 255 || result is "." or ".."
            || System.Text.Encoding.UTF8.GetByteCount(result) > 240
            || result.Any(char.IsControl)) return false;
        result = string.Concat(result.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        return result.Length > 0;
    }

    private static IResult Invalid(string error) => Results.BadRequest(new { error });
    private static IResult TooLarge() => Results.Json(
        new { error = "Each file must be no larger than 25 MiB." },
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
            var managedRoot = directory is null ? null : Path.GetDirectoryName(directory);
            if (directory is null
                || managedRoot is null
                || !destination.StartsWith(
                    workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(directory), attachmentId.ToString("D"),
                    StringComparison.Ordinal)
                || Path.GetFileName(managedRoot) is not ("inbox" or "outbox"))
                return false;
            return WorkspaceFileSystem.TryDeleteFileAndEmptyParent(relativePath, workspace);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}
