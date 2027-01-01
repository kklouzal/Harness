using System.Data.Common;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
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
    DateTime CreatedAt,
    // The tool call that made the file (null for uploads): the web places a generate_audio clip at that call.
    Guid? SourceToolExecutionId)
{
    internal static AttachmentMetadata Read(DbDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetString(offset + 1), reader.GetString(offset + 2),
        reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3),
        AttachmentMedia.CanPreview(reader.GetString(offset + 2),
            reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3)),
        reader.GetInt64(offset + 4), reader.GetString(offset + 5),
        reader.GetString(offset + 6), reader.GetDateTime(offset + 7),
        reader.IsDBNull(offset + 8) ? null : reader.GetGuid(offset + 8));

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
    // What a channel adapter may report on one message (Cloak's own per-message count). A message with more than
    // MaxFilesPerTurn is a valid event that Harness answers with the limit; one over this is a protocol violation.
    internal const int MaxChannelAttachmentReferences = 8;
    // A file never sent to a model as media (companion specification 16.3).
    internal const long MaxFileBytes = 25 * 1024 * 1024;
    // Model media may be stored up to the deployment ceiling; the selected model's limit applies when it is viewed.
    internal const long MediaCeilingBytes = MediaLimits.CeilingBytes;
    internal const long MaxTurnBytes = 2 * MediaCeilingBytes;
    internal const string TurnLimitDescription = "6 files, 256 MiB per image, video or WAV file, 25 MiB per other file, and 512 MiB total";
    internal const long MaxMultipartBytes = MediaCeilingBytes + 64 * 1024;

    /// <summary>Decided by content, never by a declared type or name.</summary>
    internal static bool FitsFileLimit(ReadOnlySpan<byte> content) =>
        content.Length <= (MediaViewTool.TryDetectMediaType(content) is null ? MaxFileBytes : MediaCeilingBytes);

    internal static readonly string FileLimitMessage =
        $"Attachments may not exceed {MediaLimits.Describe(MediaCeilingBytes)} for an image, video or WAV file, or {MediaLimits.Describe(MaxFileBytes)} for any other file.";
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
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/video", PreviewGeneratedVideoAsync);
        app.MapGet("/api/tool-executions/{toolExecutionId:guid}/audio", PreviewGeneratedAudioAsync);
        app.MapToolMediaPreviews();
        app.MapAttachmentCopies();
    }

    private static async Task<IResult> ListStagedAsync(
        Guid conversationId, IConfiguration configuration, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT id, original_file_name, kind, media_type, byte_length,
                   encode(sha256, 'hex'), workspace_relative_path, created_at, source_tool_execution_id
            FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND message_id IS NULL AND {AttachmentProvenance.WebStaged}
              -- A file a queued message holds is that message's (ConversationTurnQueueService), not the composer's.
              AND NOT EXISTS (SELECT 1 FROM run_steering_requests held
                  WHERE held.conversation_id=@conversation AND held.owner_user_id=@owner AND held.disposition='queued'
                    AND held.delivery_status='pending' AND message_attachments.id = ANY(held.attachment_ids))
            ORDER BY created_at, id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return ApiErrors.NotFound("conversation");
        await reader.NextResultAsync(cancellationToken);
        var result = new List<AttachmentMetadata>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(AttachmentMetadata.Read(reader));
        return Results.Ok(result);
    }

    private static async Task<IResult> UploadAsync(
        Guid conversationId, HttpRequest request, CurrentIdentity identity, AttachmentStaging staging,
        ILoggerFactory loggerFactory, MediaMemoryGate memory,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
            return Invalid("Upload must use multipart/form-data.");
        // Kestrel's default 30,000,000-byte limit would refuse model media long before the ceiling.
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = AttachmentLimits.MaxMultipartBytes;
        if (request.ContentLength is > AttachmentLimits.MaxMultipartBytes)
            return TooLarge();

        // Before any of it is read, so a refused upload costs neither spool nor memory. The form spools to
        // the memory-backed /tmp and the file is then one array, so this covers the whole request.
        var size = request.ContentLength ?? AttachmentLimits.MaxMultipartBytes;
        using var lease = await memory.AcquireAsync(size, MediaMemoryGate.RequestWait, cancellationToken);
        if (lease is null) return MediaBusy(request.HttpContext.Response, memory, size);

        IFormCollection form;
        try { form = await request.ReadFormAsync(cancellationToken); }
        catch (InvalidDataException) { return TooLarge(); }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge) { return TooLarge(); }
        if (form.Files.Count != 1)
            return Invalid("Upload exactly one file per request.");
        var file = form.Files[0];
        if (file.Length > AttachmentLimits.MediaCeilingBytes) return TooLarge();
        if (file.Length > AttachmentLimits.MaxFileBytes)
        {
            // By content: a declared type cannot carry a large non-media file past this.
            var head = new byte[12];
            int headLength;
            await using (var input = file.OpenReadStream())
                headLength = await input.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
            if (MediaViewTool.TryDetectMediaType(head.AsSpan(0, headLength)) is null) return FileTooLarge();
        }
        if (!TryFileName(file.FileName, out var fileName))
            return Invalid("File name is invalid or too long for the workspace filesystem.");
        var declaredMediaType = string.IsNullOrWhiteSpace(file.ContentType)
            ? null : file.ContentType.Trim();
        if (declaredMediaType?.Length > 200 || declaredMediaType?.Any(char.IsControl) == true)
            return Invalid("Media type must not exceed 200 characters.");

        // One array of the exact size: at the ceiling, a growing copy would double this step's memory.
        var bytes = new byte[file.Length];
        await using (var input = file.OpenReadStream())
            if (await input.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken) != bytes.Length)
                return Invalid("Uploaded file length changed during transfer.");
        return await StageAsync(staging, loggerFactory, identity.User.Id, conversationId, fileName, declaredMediaType, bytes, null, cancellationToken);
    }

    internal static async Task<IResult> StageAsync(AttachmentStaging staging, ILoggerFactory loggerFactory, Guid owner, Guid conversationId,
        string fileName, string? declaredMediaType, byte[] bytes, Guid? copyOf, CancellationToken cancellationToken)
    {
        try
        {
            var staged = await staging.StageAsync(owner, conversationId, fileName, declaredMediaType, bytes, cancellationToken, copyOf);
            return staged.Status switch
            {
                AttachmentStaging.StageStatus.Staged => Results.Created(
                    $"/api/conversations/{conversationId}/attachments/{staged.Attachment!.Id}", staged.Attachment),
                AttachmentStaging.StageStatus.AgentChanged => Results.Conflict(new
                {
                    error = "The conversation's agent or project changed before the upload was admitted. Reload before uploading again."
                }),
                AttachmentStaging.StageStatus.TurnLimit => Results.Json(new
                {
                    error = $"A turn may stage at most {AttachmentLimits.TurnLimitDescription}."
                }, statusCode: StatusCodes.Status413PayloadTooLarge),
                _ => ApiErrors.NotFound("conversation")
            };
        }
        catch (AttachmentPublicationUnconfirmedException failure)
        {
            return PublicationUnconfirmed(loggerFactory, failure);
        }
    }

    internal static IResult PublicationUnconfirmed(ILoggerFactory loggerFactory, AttachmentPublicationUnconfirmedException failure)
    {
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

    private static async Task<IResult> DeleteStagedAsync(
        Guid conversationId, Guid attachmentId, CurrentIdentity identity, AttachmentStaging staging,
        CancellationToken cancellationToken, bool confirmMissingCopies = false)
    {
        try
        {
            return await staging.RetireAsync(identity.User.Id, conversationId, attachmentId, confirmMissingCopies, cancellationToken) switch
            {
                AttachmentStaging.RetireStatus.Retired => Results.NoContent(),
                AttachmentStaging.RetireStatus.ConfirmationNotApplicable => Results.BadRequest(new
                {
                    error = "Missing-copy confirmation applies only to an already retired attachment."
                }),
                _ => ApiErrors.NotFound("attachment")
            };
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
                quarantinePath = failure.QuarantinePath,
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
                workspacePath = failure.Copies.FirstOrDefault()?.WorkspacePath
            },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // The content leaves as one array, kept until the response has been written. The size is read in a scope of its own, closed
    // before the wait: up to 32 waiters for up to 15 s each must not hold as many pooled connections idle in a transaction.
    // The read that follows opens a new scope, whose owner predicate decides again.
    private static async Task<IResult?> ReserveForResponseAsync(string connectionString, string sizeSql, Guid id, Guid owner,
        HttpResponse response, MediaMemoryGate memory, CancellationToken cancellationToken, (string[] Tools, string Kind)? generated = null)
    {
        int size;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken))
        await using (var measure = new NpgsqlCommand(sizeSql, ownerDb.Connection))
        {
            measure.Parameters.AddWithValue("id", id);
            measure.Parameters.AddWithValue("owner", owner);
            if (generated is { } source)
            {
                measure.Parameters.AddWithValue("tools", source.Tools);
                measure.Parameters.AddWithValue("kind", source.Kind);
            }
            if (await measure.ExecuteScalarAsync(cancellationToken) is not int measured) return Results.NotFound();
            size = measured;
        }
        var lease = await memory.AcquireAsync(size, MediaMemoryGate.RequestWait, cancellationToken);
        if (lease is null) return MediaBusy(response, memory, size);
        response.RegisterForDispose(lease);
        return null;
    }

    internal static IResult MediaBusy(HttpResponse response, MediaMemoryGate memory, long bytes)
    {
        response.Headers.RetryAfter = MediaMemoryGate.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new { error = memory.BusyMessage(bytes), code = NodeErrors.MediaBusy, retryable = true },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> DownloadAsync(
        Guid attachmentId, HttpResponse response, IConfiguration configuration, CurrentIdentity identity, MediaMemoryGate memory,
        CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT {AttachmentSql.Content}, a.original_file_name
            FROM message_attachments a
            WHERE a.id=@id AND a.owner_user_id=@owner AND a.message_id IS NOT NULL;
            """;
        var connectionString = configuration.GetConnectionString("Postgres")!;
        if (await ReserveForResponseAsync(connectionString, """
            SELECT byte_length::integer FROM message_attachments
            WHERE id=@id AND owner_user_id=@owner AND message_id IS NOT NULL;
            """, attachmentId, identity.User.Id, response, memory, cancellationToken) is { } refused) return refused;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        return Results.File(reader.GetFieldValue<byte[]>(0), "application/octet-stream",
            reader.GetString(1), enableRangeProcessing: true);
    }

    private static Task<IResult> PreviewAsync(
        Guid attachmentId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, MediaMemoryGate memory, CancellationToken cancellationToken) =>
        ServePreviewAsync(attachmentId, null, response, configuration, identity, memory, cancellationToken);

    internal static Task<IResult> PreviewGeneratedImageAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, MediaMemoryGate memory, CancellationToken cancellationToken) =>
        ServePreviewAsync(toolExecutionId, (ImageTools.Names, "image"), response, configuration, identity, memory, cancellationToken);

    internal static Task<IResult> PreviewGeneratedVideoAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, MediaMemoryGate memory, CancellationToken cancellationToken) =>
        ServePreviewAsync(toolExecutionId, ([VideoGenerateTool.Name], "video"), response, configuration, identity, memory, cancellationToken);

    internal static Task<IResult> PreviewGeneratedAudioAsync(
        Guid toolExecutionId, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, MediaMemoryGate memory, CancellationToken cancellationToken) =>
        ServePreviewAsync(toolExecutionId, ([GenerateAudioTool.Name], "audio"), response, configuration, identity, memory, cancellationToken);

    // generated: the media a tool call produced (its tool and attachment kind), by the tool execution's id.
    private static async Task<IResult> ServePreviewAsync(
        Guid id, (string[] Tools, string Kind)? generated, HttpResponse response, IConfiguration configuration,
        CurrentIdentity identity, MediaMemoryGate memory, CancellationToken cancellationToken)
    {
        const string GeneratedFrom = """
            FROM message_attachments a
            INNER JOIN tool_executions t ON t.id=a.source_tool_execution_id
              AND t.owner_user_id=a.owner_user_id AND t.conversation_id=a.conversation_id
            WHERE t.id=@id AND a.owner_user_id=@owner
              AND t.provider_tool_name=ANY(@tools) AND t.status='succeeded' AND a.kind=@kind;
            """;
        var sql = generated is not null ? $"SELECT {AttachmentSql.Content}, a.kind, a.media_type, encode(a.sha256, 'hex') " + GeneratedFrom : $"""
            SELECT {AttachmentSql.Content}, a.kind, a.media_type, encode(a.sha256, 'hex')
            FROM message_attachments a
            WHERE a.id=@id AND a.owner_user_id=@owner;
            """;
        var connectionString = configuration.GetConnectionString("Postgres")!;
        if (await ReserveForResponseAsync(connectionString, generated is not null ? "SELECT a.byte_length::integer " + GeneratedFrom
            : "SELECT byte_length::integer FROM message_attachments WHERE id=@id AND owner_user_id=@owner;",
            id, identity.User.Id, response, memory, cancellationToken, generated) is { } refused) return refused;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        if (generated is { } source)
        {
            command.Parameters.AddWithValue("tools", source.Tools);
            command.Parameters.AddWithValue("kind", source.Kind);
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Results.NotFound();
        var kind = reader.GetString(1);
        var mediaType = reader.IsDBNull(2) ? null : reader.GetString(2);
        if (!AttachmentMedia.CanPreview(kind, mediaType)) return Results.NotFound();
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        response.Headers.CacheControl = "no-store";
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
        new
        {
            error = $"An image, video or WAV file must be no larger than {MediaLimits.Describe(AttachmentLimits.MediaCeilingBytes)}.",
            code = NodeErrors.MediaOverCeiling
        },
        statusCode: StatusCodes.Status413PayloadTooLarge);

    // Harness never sends these to a model as media, so the raised ceiling does not apply to them.
    internal static IResult FileTooLarge() => Results.Json(
        new
        {
            error = $"A file that is not an image, video or WAV must be no larger than {MediaLimits.Describe(AttachmentLimits.MaxFileBytes)}.",
            code = CompanionProtocol.Errors.FileTooLarge
        },
        statusCode: StatusCodes.Status413PayloadTooLarge);
}
