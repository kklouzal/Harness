using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

internal sealed record AttachFileArguments(string Path, string? MediaType);
internal sealed record TextToSpeechArguments(string Text);

internal static class AttachFileTool
{
    internal const string Name = "attach_file";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Snapshot a regular workspace file and attach it to the next assistant message. Use media_type only for an ambiguous filename; never put file bytes in chat.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = FileTools.MaxPathLength
                },
                media_type = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = 200
                }
            },
            required = new[] { "path" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(
        string json, out AttachFileArguments? arguments, out string? error)
    {
        arguments = null;
        if (!AttachmentToolJson.TryParseObject(
                json, Name, ["path", "media_type"], out var document, out error))
            return false;
        using (document)
        {
            if (!AttachmentToolJson.TryRequiredString(
                    document.RootElement, Name, "path", FileTools.MaxPathLength,
                    trim: false, out var path, out error))
                return false;

            string? mediaType = null;
            if (document.RootElement.TryGetProperty("media_type", out var media))
            {
                if (media.ValueKind != JsonValueKind.String
                    || media.GetString() is not { } value
                    || value.Length is < 1 or > 200
                    || value != value.Trim()
                    || value.Any(char.IsControl)
                    || !MediaTypeHeaderValue.TryParse(value, out var parsed)
                    || parsed.MediaType is not { Length: > 0 } parsedType
                    || parsedType.Contains('*'))
                {
                    error = "attach_file argument 'media_type' must be a valid MIME type of at most 200 characters.";
                    return false;
                }
                mediaType = parsed.MediaType.ToLowerInvariant();
            }

            arguments = new(path!, mediaType);
            return true;
        }
    }
}

internal static class TextToSpeechTool
{
    internal const string Name = "tts";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "When explicitly asked for speech or audio, use configured TTS/default voice and attach it to the next assistant message. Do not also call attach_file or repeat the transcript.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                text = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderSpeechContract.MaxTextCharacters
                }
            },
            required = new[] { "text" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(
        string json, out TextToSpeechArguments? arguments, out string? error)
    {
        arguments = null;
        if (!AttachmentToolJson.TryParseObject(
                json, Name, ["text"], out var document, out error))
            return false;
        using (document)
        {
            if (!AttachmentToolJson.TryRequiredString(
                    document.RootElement, Name, "text",
                    ProviderSpeechContract.MaxTextCharacters, trim: true,
                    out var text, out error))
                return false;
            arguments = new(text!);
            return true;
        }
    }
}

internal sealed class AssistantAttachmentService(
    IConfiguration configuration,
    ProviderSpeechService speech,
    ProviderImageGenerationService? images = null)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<string> AttachFileAsync(
        RunWorker.RunClaim claim,
        Guid agentId,
        Guid toolExecutionId,
        string workspace,
        AttachFileArguments arguments,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadWorkspaceFileAsync(
            workspace, arguments.Path, cancellationToken);
        var fileName = Path.GetFileName(arguments.Path);
        if (!AttachmentEndpoints.TryFileName(fileName, out fileName))
            throw new IOException("The workspace file name is invalid for an attachment.");
        return await PersistAsync(
            claim, agentId, toolExecutionId, workspace, AttachFileTool.Name,
            fileName, arguments.MediaType, bytes, cancellationToken);
    }

    internal async Task<string> SynthesizeAsync(
        RunWorker.RunClaim claim,
        Guid agentId,
        Guid toolExecutionId,
        string workspace,
        TextToSpeechArguments arguments,
        CancellationToken cancellationToken)
    {
        await using var audio = new MemoryStream();
        await using var bounded = new AttachmentBoundedWriteStream(
            audio, AttachmentLimits.MaxFileBytes);
        var metadata = await speech.SynthesizeAsync(
            claim.OwnerUserId,
            new ProviderTextToSpeechRequest(arguments.Text),
            bounded,
            cancellationToken);
        await bounded.FlushAsync(cancellationToken);
        if (audio.Length == 0)
            throw new ProviderProtocolException(
                "Text-to-speech provider returned empty audio.");
        var mediaType = metadata.MediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        var fileName = $"speech{AudioExtension(mediaType)}";
        return await PersistAsync(
            claim, agentId, toolExecutionId, workspace, TextToSpeechTool.Name,
            fileName, mediaType, audio.ToArray(), cancellationToken);
    }

    internal async Task<string> GenerateImageAsync(
        RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string workspace,
        ProviderImageGenerationRequest arguments, CancellationToken cancellationToken)
    {
        if (images is null) throw new InvalidOperationException("Image generation is unavailable for this run.");
        ProviderImageGenerationContract.Validate(arguments, requireResolvedSource: false);
        if (arguments.SourceImagePath is { } sourcePath)
        {
            var source = await ReadWorkspaceFileAsync(workspace, sourcePath, cancellationToken,
                ProviderImageGenerationContract.MaxSourceImageBytes);
            // Identify the PNG container and bound decoded dimensions before sending it to the provider.
            if (source.Length < 33 || !source.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                || !source.AsSpan(12, 4).SequenceEqual("IHDR"u8))
                throw new IOException("source_image must be a PNG image.");
            var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(16, 4));
            var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(20, 4));
            if (width is 0 or > 16384 || height is 0 or > 16384 || (ulong)width * height > 64 * 1024 * 1024)
                throw new IOException("source_image dimensions exceed 16384 per side or 64 megapixels.");
            arguments = arguments with { SourceImageBase64 = Convert.ToBase64String(source) };
        }
        var image = await images.GenerateAsync(claim.OwnerUserId, arguments, cancellationToken);
        var extension = image.MediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => throw new ProviderProtocolException("Image provider returned unsupported media.")
        };
        return await PersistAsync(claim, agentId, toolExecutionId, workspace, ImageGenerateTool.Name,
            "generated" + extension, image.MediaType, image.Content, cancellationToken, image);
    }

    private async Task<string> PersistAsync(
        RunWorker.RunClaim claim,
        Guid agentId,
        Guid toolExecutionId,
        string workspace,
        string expectedToolName,
        string fileName,
        string? declaredMediaType,
        byte[] bytes,
        CancellationToken cancellationToken,
        ProviderGeneratedImage? image = null)
    {
        if (bytes.LongLength > AttachmentLimits.MaxFileBytes)
            throw new IOException("Attachments may not exceed 10 MiB.");
        var attachmentId = Guid.NewGuid();
        var relativePath = Path.Combine(
                "outbox", attachmentId.ToString("D"), fileName)
            .Replace(Path.DirectorySeparatorChar, '/');
        var (kind, mediaType) = AttachmentMedia.Classify(declaredMediaType, fileName);
        var hash = SHA256.HashData(bytes);
        var payload = new Dictionary<string, object?>
        {
            ["status"] = "attached",
            ["attachment_id"] = attachmentId,
            ["file_name"] = fileName,
            ["kind"] = kind,
            ["media_type"] = mediaType,
            ["byte_length"] = bytes.LongLength,
            ["sha256"] = Convert.ToHexString(hash).ToLowerInvariant(),
            ["workspace_path"] = relativePath,
            ["delivery"] = "next_assistant_message"
        };
        if (image is not null)
        {
            payload["generation"] = new { requested_width = image.Width, requested_height = image.Height, seed = image.Seed };
            payload["inspection"] = "You have not seen the pixels. To inspect or critique, call media_view with workspace_path as path (requires supported vision input).";
        }
        var providerContent = JsonSerializer.Serialize(payload);

        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
            relativePath, workspace, bytes, cancellationToken);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var active = new NpgsqlCommand("""
            SELECT tool.provider_tool_name
            FROM tool_executions tool
            INNER JOIN runs run
              ON run.id=tool.run_id AND run.owner_user_id=tool.owner_user_id
             AND run.conversation_id=tool.conversation_id
            WHERE tool.id=@tool AND tool.run_id=@run
              AND tool.owner_user_id=@owner AND tool.conversation_id=@conversation
              AND tool.agent_id=@agent AND tool.status='running'
              AND run.status='running'
            FOR UPDATE OF tool, run;
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("tool", toolExecutionId);
            active.Parameters.AddWithValue("run", claim.Id);
            active.Parameters.AddWithValue("owner", claim.OwnerUserId);
            active.Parameters.AddWithValue("conversation", claim.ConversationId);
            active.Parameters.AddWithValue("agent", agentId);
            var actualToolName = await active.ExecuteScalarAsync(cancellationToken) as string;
            if (!string.Equals(actualToolName, expectedToolName, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Attachment tool execution was no longer active.");
        }

        await using (var totals = new NpgsqlCommand("""
            SELECT count(*), COALESCE(sum(attachment.byte_length), 0)
            FROM message_attachments attachment
            INNER JOIN tool_executions tool
              ON tool.id=attachment.source_tool_execution_id
            WHERE tool.run_id=@run AND tool.owner_user_id=@owner
              AND tool.conversation_id=@conversation
              AND attachment.message_id IS NULL;
            """, connection, transaction))
        {
            totals.Parameters.AddWithValue("run", claim.Id);
            totals.Parameters.AddWithValue("owner", claim.OwnerUserId);
            totals.Parameters.AddWithValue("conversation", claim.ConversationId);
            await using var reader = await totals.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) >= AttachmentLimits.MaxFilesPerTurn
                || reader.GetInt64(1) + bytes.LongLength > AttachmentLimits.MaxTurnBytes)
                throw new InvalidOperationException(
                    $"A single assistant message may attach at most {AttachmentLimits.MaxFilesPerTurn} files totaling 25 MiB.");
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO message_attachments
                (id, owner_user_id, agent_id, conversation_id,
                 original_file_name, kind, media_type, byte_length, sha256,
                 content, workspace_relative_path, source_tool_execution_id)
            VALUES (@id, @owner, @agent, @conversation, @name, @kind, @media,
                    @length, @sha, @content, @path, @tool);

            UPDATE tool_executions
            SET status='succeeded', exit_code=0, error=NULL,
                provider_result_content=@result,
                completed_at=GREATEST(clock_timestamp(), started_at)
            WHERE id=@tool AND run_id=@run AND owner_user_id=@owner
              AND conversation_id=@conversation AND agent_id=@agent
              AND status='running';
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", attachmentId);
            insert.Parameters.AddWithValue("owner", claim.OwnerUserId);
            insert.Parameters.AddWithValue("agent", agentId);
            insert.Parameters.AddWithValue("conversation", claim.ConversationId);
            insert.Parameters.AddWithValue("name", fileName);
            insert.Parameters.AddWithValue("kind", kind);
            insert.Parameters.AddWithValue("media", (object?)mediaType ?? DBNull.Value);
            insert.Parameters.AddWithValue("length", bytes.LongLength);
            insert.Parameters.AddWithValue("sha", hash);
            insert.Parameters.AddWithValue("content", bytes);
            insert.Parameters.AddWithValue("path", relativePath);
            insert.Parameters.AddWithValue("tool", toolExecutionId);
            insert.Parameters.AddWithValue("run", claim.Id);
            insert.Parameters.AddWithValue("result", providerContent);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 2)
                throw new InvalidOperationException(
                    "Attachment tool execution was no longer active while saving its result.");
        }

        await transaction.CommitAsync(cancellationToken);
        createdFile.Commit();
        return providerContent;
    }

    internal static async Task<byte[]> ReadWorkspaceFileAsync(
        string workspace, string relativePath, CancellationToken cancellationToken,
        long maximumBytes = AttachmentLimits.MaxFileBytes)
    {
        await using var input = WorkspaceFileSystem.OpenFileForRead(relativePath, workspace);
        return await ReadFileBytesAsync(input, cancellationToken, maximumBytes);
    }

    // Caller owns the stream; consume from its current position through EOF.
    internal static async Task<byte[]> ReadFileBytesAsync(
        Stream input, CancellationToken cancellationToken, long maximumBytes)
    {
        if (!input.CanSeek)
            throw new IOException("A regular workspace file is required.");
        var initialLength = input.Length;
        if (initialLength > maximumBytes)
            throw new IOException($"Workspace file exceeds the {maximumBytes} byte limit.");
        await using var output = new MemoryStream((int)initialLength);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length > maximumBytes - read)
                throw new IOException($"Workspace file exceeds the {maximumBytes} byte limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    private static string AudioExtension(string mediaType) => mediaType switch
    {
        "audio/mpeg" => ".mp3",
        "audio/ogg" => ".ogg",
        "audio/webm" => ".webm",
        "audio/mp4" => ".m4a",
        "audio/flac" => ".flac",
        "audio/aac" => ".aac",
        _ => ".wav"
    };

    private sealed class AttachmentBoundedWriteStream(Stream destination, long maximum)
        : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }
        public override void Flush() => destination.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            destination.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            destination.Write(buffer, offset, count);
        }
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            await destination.WriteAsync(buffer, cancellationToken);
        }
        private void Check(int count)
        {
            if (count < 0 || _length > maximum - count)
                throw new ProviderProtocolException(
                    "Synthesized audio exceeds the 10 MiB attachment limit.");
            _length += count;
        }
        protected override void Dispose(bool disposing) { }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal static class AttachmentToolJson
{
    internal static bool TryParseObject(
        string json,
        string toolName,
        string[] allowed,
        out JsonDocument document,
        out string? error)
    {
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException)
        {
            document = null!;
            error = $"{toolName} arguments must be valid JSON.";
            return false;
        }
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null!;
            error = $"{toolName} arguments must be a JSON object.";
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var propertyName = property.Name;
                if (!allowed.Contains(propertyName))
                {
                    var name = Bound(propertyName, 100);
                    document.Dispose();
                    document = null!;
                    error = $"{toolName} arguments contain unsupported property '{name}'.";
                    return false;
                }
                if (!seen.Add(propertyName))
                {
                    var name = Bound(propertyName, 100);
                    document.Dispose();
                    document = null!;
                    error = $"{toolName} arguments contain duplicate property '{name}'.";
                    return false;
                }
                // JSON parsing defers escaped-surrogate validation until decoding.
                // Reject invalid flat string arguments before tool-specific getters.
                if (property.Value.ValueKind == JsonValueKind.String)
                    _ = property.Value.GetString();
            }
        }
        catch (InvalidOperationException)
        {
            document.Dispose();
            document = null!;
            error = $"{toolName} arguments must contain valid Unicode.";
            return false;
        }
        error = null;
        return true;
    }

    internal static bool TryRequiredString(
        JsonElement root,
        string toolName,
        string propertyName,
        int maximumLength,
        bool trim,
        out string? value,
        out string? error)
    {
        value = null;
        if (!root.TryGetProperty(propertyName, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            error = $"{toolName} requires string argument '{propertyName}'.";
            return false;
        }
        value = element.GetString()!;
        if (trim) value = value.Trim();
        if (value.Length is < 1 || value.Length > maximumLength)
        {
            value = null;
            error = $"{toolName} argument '{propertyName}' must contain 1 to {maximumLength} characters.";
            return false;
        }
        error = null;
        return true;
    }

    private static string Bound(string value, int maximum) =>
        TextBounds.Truncate(value, maximum);
}
