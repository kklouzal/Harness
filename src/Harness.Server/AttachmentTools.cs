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
        "Send a workspace file to the chat as an attachment on the next assistant message, when someone asks " +
        "for a file; a path alone is not a download. Snapshots bytes; media_type for ambiguous names. No " +
        "inline bytes.",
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
        }), RequiresStrictArguments: false);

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
        "Make an audio file of spoken output when asked for a voice message, audio clip or recording: " +
        "synthesizes the text with the enabled TTS default and configured voice and attaches the audio to " +
        "the next assistant message. Ordinary voice-channel replies are spoken already and need no tts. " +
        "Returns an attachment receipt; no attach_file or duplicate transcript needed.",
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
        }), RequiresStrictArguments: false);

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
    ProviderImageGenerationService? images = null,
    MediaMemoryGate? memory = null,
    ProviderAudioGenerationService? audio = null,
    AudioSourceResolver? audioSources = null,
    ProviderVideoGenerationService? videos = null)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly MediaMemoryGate _memory = memory ?? new();

    /// <summary>Whether this service can run generate_audio, so a run offers it while an audio default is configured.</summary>
    internal bool GeneratesAudio => audio is not null;

    internal const string SubagentDeliveryNote = "A subagent's messages are not delivered to the user's chat or channel, so this " +
        "file is only in your own transcript. Give workspace_path to your parent in your report; your parent sends files to the user.";

    // An isolated member's worktree is not its parent's, and the outbox under .harness/ is excluded from git, so the
    // receipt's path never reaches the parent. A committed file does, when the parent merges the member's branch.
    internal const string IsolatedDeliveryNote = "A subagent's messages are not delivered to the user's chat or channel, so this " +
        "file is only in your own transcript, and workspace_path is in your own worktree, which your parent cannot read. Save the " +
        "file at a path in this worktree outside .harness/ and name that path in your report: it reaches your parent when it " +
        "merges your branch, and your parent sends files to the user.";

    /// <summary>
    /// A subagent member keeps the attachment tools (the catalogue is not restricted by role), but its assistant
    /// message is not the user's chat: the receipt says where the file went and how it reaches the user.
    /// </summary>
    internal static void DescribeDelivery(Dictionary<string, object?> payload, bool subagent, bool isolated = false)
    {
        if (!subagent) return;
        payload["delivery"] = "subagent_message_only";
        payload["note"] = ToolResultNote.Join(payload.GetValueOrDefault("note") as string, isolated ? IsolatedDeliveryNote : SubagentDeliveryNote);
    }

    /// <summary>A member whose workspace is a worktree of its own: the worktree directory is named by its conversation.</summary>
    internal static bool OwnsWorktree(string workspace, Guid conversationId) =>
        ExecutionRootLayout.ManagedAreaDirectory(workspace, "outbox").StartsWith(".harness/", StringComparison.Ordinal)
        && Guid.TryParseExact(Path.GetFileName(Path.TrimEndingDirectorySeparator(workspace)), "D", out var owner) && owner == conversationId;

    internal async Task<string> AttachFileAsync(
        RunWorker.RunClaim claim,
        Guid agentId,
        Guid toolExecutionId,
        string workspace,
        AttachFileArguments arguments,
        CancellationToken cancellationToken)
    {
        var path = WorkspacePathNormalization.Normalize(arguments.Path, workspace, out var pathNote);
        if (Path.IsPathFullyQualified(path))
            throw new IOException(WorkspacePathNormalization.OutsideWorkspaceMessage(workspace));
        byte[] bytes;
        MediaMemoryGate.Lease lease;
        await using (var input = WorkspaceFileSystem.OpenFileForRead(path, workspace))
        {
            if (!input.CanSeek)
                throw new IOException("A regular workspace file is required.");
            // Decided by content before any of the file is held, as an upload is: only media may exceed the 25 MiB
            // limit, so a larger file whose head is not media is refused unread. The file is then held in memory
            // until it is stored, under the server's media budget like an upload or a view.
            var length = input.Length;
            var head = new byte[12];
            var headLength = await input.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
            var media = MediaViewTool.TryDetectMediaType(head.AsSpan(0, headLength)) is not null;
            if (length > (media ? AttachmentLimits.MediaCeilingBytes : AttachmentLimits.MaxFileBytes))
                throw new IOException(AttachmentLimits.FileLimitMessage);
            input.Position = 0;
            lease = await _memory.AcquireAsync(length, MediaMemoryGate.ToolWait, cancellationToken)
                ?? throw new MediaRefusalException(NodeErrors.MediaBusy, _memory.BusyMessage(length), path, retryable: true);
            try
            {
                bytes = await ReadFileBytesAsync(input, cancellationToken,
                    media ? AttachmentLimits.MediaCeilingBytes : AttachmentLimits.MaxFileBytes);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        using (lease)
        {
            var fileName = Path.GetFileName(path);
            if (!AttachmentEndpoints.TryFileName(fileName, out fileName))
                throw new IOException("The workspace file name is invalid for an attachment.");
            return await PersistAsync(
                claim, agentId, toolExecutionId, workspace, AttachFileTool.Name,
                fileName, arguments.MediaType, bytes, cancellationToken, note: pathNote);
        }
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
        await using var bounded = new AttachmentWriteStream(
            audio, AttachmentLimits.MaxFileBytes,
            static () => new ProviderProtocolException("Synthesized audio exceeds the 25 MiB attachment limit."));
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
        ImageToolArguments arguments, CancellationToken cancellationToken, IHeldCall? call = null)
    {
        if (images is null) throw new InvalidOperationException("Image generation is unavailable for this run.");
        using var held = new MediaMemoryLeases();
        // Every picture is read and checked before the provider is asked for anything.
        var (tool, name, image) = arguments switch
        {
            ImageGenerateArguments generate => (ImageGenerateTool.Name, "generated", await images.GenerateAsync(claim.OwnerUserId,
                new(generate.Prompt, generate.NegativePrompt, generate.Width, generate.Height), cancellationToken)),
            ImageEditArguments edit => (ImageEditTool.Name, "edited", await EditAsync(edit)),
            ImageUpscaleArguments upscale => (ImageUpscaleTool.Name, "upscaled", await UpscaleAsync(upscale)),
            _ => throw new InvalidOperationException("Unknown image tool call.")
        };
        var extension = image.MediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => throw new ProviderProtocolException("Image provider returned unsupported media.")
        };
        return await PersistAsync(claim, agentId, toolExecutionId, workspace, tool,
            name + extension, image.MediaType, image.Content, cancellationToken, image, call: call);

        async Task<ProviderGeneratedImage> EditAsync(ImageEditArguments edit)
        {
            var request = await EditRequestAsync(workspace, edit, cancellationToken);
            await HoldAsync(request.Edit!.Source.Content.Length + (request.Edit.Mask?.Length ?? 0), request.Result.Width, request.Result.Height);
            return await images.GenerateAsync(claim.OwnerUserId, request, cancellationToken);
        }

        async Task<ProviderGeneratedImage> UpscaleAsync(ImageUpscaleArguments upscale)
        {
            var request = new ProviderImageUpscaleRequest(
                await ReadImageAsync(workspace, upscale.SourceImage, "source_image", cancellationToken), upscale.Scale, upscale.Drawing);
            await HoldAsync(request.Source.Content.Length, request.Source.Width * request.Scale, request.Source.Height * request.Scale);
            return await images.UpscaleAsync(claim.OwnerUserId, request, cancellationToken);
        }

        // Until the result is stored, a call holds its pictures as base64 too, the server's answer and the result: measured at
        // less than 16 MiB, 10 bytes for each byte sent and 5 for each byte of the result, a PNG of at most 3 bytes a pixel.
        async Task HoldAsync(long sent, int width, int height)
        {
            var result = Math.Min(3L * width * height, ProviderImageGenerationContract.MaxImageBytes);
            var weight = MediaMemoryGate.WeightOfCost(16L * 1024 * 1024 + 10 * sent + 5 * result);
            held.Hold(await _memory.AcquireAsync(weight, MediaMemoryGate.ToolWait, cancellationToken)
                ?? throw new MediaRefusalException(NodeErrors.MediaBusy, _memory.BusyMessage(weight), retryable: true));
        }
    }

    /// <summary>
    /// Pictures and memory are held only while the job is handed over and while the finished file is stored: the server works for
    /// minutes in between.
    /// </summary>
    internal async Task<string> GenerateVideoAsync(RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string workspace,
        VideoGenerateArguments arguments, Action<ProviderVideoProgress>? progress, CancellationToken cancellationToken, IHeldCall? call = null)
    {
        if (videos is null) throw new InvalidOperationException("Video generation is unavailable for this run.");
        ProviderVideoGenerationService.Run run;
        using (var sources = new MediaMemoryLeases())
        {
            var start = await ReadImageAsync(workspace, arguments.StartImage, "start_image", cancellationToken);
            var end = arguments.EndImage is { } path ? await ReadImageAsync(workspace, path, "end_image", cancellationToken) : null;
            // As for a picture: 10 bytes for each byte sent.
            var weight = MediaMemoryGate.WeightOfCost(16L * 1024 * 1024 + 10L * (start.Content.Length + (end?.Content.Length ?? 0)));
            sources.Hold(await _memory.AcquireAsync(weight, MediaMemoryGate.ToolWait, cancellationToken)
                ?? throw new MediaRefusalException(NodeErrors.MediaBusy, _memory.BusyMessage(weight), retryable: true));
            run = await videos.StartAsync(claim.OwnerUserId, new(arguments.Prompt, arguments.Sound, start, end, arguments.Seconds,
                arguments.Size, arguments.Quality, arguments.Model), cancellationToken);
        }
        await run.FollowAsync(progress, cancellationToken);
        using var held = new MediaMemoryLeases();
        // Minutes of work are done, so its file waits longer for room than a call that can simply be made again.
        var bytes = await run.ReadAsync(async length => held.Hold(await _memory.AcquireAsync(length, MediaMemoryGate.BackgroundWait, cancellationToken)
            ?? throw new MediaRefusalException(NodeErrors.MediaBusy, _memory.BusyMessage(length), retryable: true)), cancellationToken);
        var job = run.Job;
        return await PersistAsync(claim, agentId, toolExecutionId, workspace, VideoGenerateTool.Name, "video.mp4", "video/mp4", bytes, cancellationToken,
            extra: new()
            {
                ["generation"] = new { width = job.Width, height = job.Height, duration_seconds = job.Seconds, fps = job.Fps, model = job.Model, quality = job.Mode, seed = job.Seed },
                ["inspection"] = "You have not seen it. To check it, call media_view with workspace_path as path (requires supported video input)."
            }, call: call);
    }

    private static async Task<SourceImage> ReadImageAsync(string workspace, string path, string argument, CancellationToken cancellationToken) =>
        SourceImage.Read(await ReadWorkspaceFileAsync(workspace, path, cancellationToken, SourceImage.MaxBytes), argument);

    internal static async Task<ProviderImageGenerationRequest> EditRequestAsync(
        string workspace, ImageEditArguments arguments, CancellationToken cancellationToken)
    {
        var source = await ReadImageAsync(workspace, arguments.SourceImage, "source_image", cancellationToken);
        byte[]? mask = null;
        if (arguments.MaskImage is { } path)
        {
            var given = await ReadImageAsync(workspace, path, "mask_image", cancellationToken);
            if ((given.Width, given.Height) != (source.Width, source.Height))
                throw new IOException($"mask_image is {given.Width}×{given.Height}; it must have the source's size, {source.Width}×{source.Height}.");
            mask = given.Content;
        }
        else if (arguments.Areas.Count > 0) mask = ImageArea.Mask(source.Width, source.Height, arguments.Areas);
        var (width, height) = mask is null ? ProviderImageGenerationContract.EditCanvas(source.Width, source.Height)
            : (ProviderImageGenerationContract.ImageSize, ProviderImageGenerationContract.ImageSize);
        return new(arguments.Prompt, arguments.NegativePrompt, width, height,
            new(source, arguments.Strength ?? ImageEditTool.DefaultStrength(arguments.Masked), mask, arguments.InvertMask));
    }

    internal async Task<string> GenerateAudioAsync(
        RunWorker.RunClaim claim, Guid agentId, Guid toolExecutionId, string workspace,
        ProviderAudioGenerationRequest arguments, CancellationToken cancellationToken)
    {
        if (audio is null) throw new InvalidOperationException("Audio generation is unavailable for this run.");
        arguments = ProviderAudioGenerationContract.Validate(arguments);
        ResolvedAudioSource? source = null;
        if (arguments.Source is not null)
        {
            if (audioSources is null) throw new InvalidOperationException("Audio sources are unavailable for this run.");
            source = await audioSources.ResolveAsync(claim, workspace, arguments, cancellationToken);
        }
        var (clip, _) = await audio.GenerateAsync(claim.OwnerUserId, arguments with { SourceWave = source?.Wave },
            cancellationToken);
        var kind = ProviderAudioGenerationContract.Name(arguments.Kind);
        // A remade clip also names its source and how it was remade; the source's audio never enters the receipt.
        object generation = source is null
            ? new { kind, duration_seconds = Math.Round(clip.DurationSeconds, 3), seed = clip.Seed }
            : arguments.SectionStart is null
                ? new
                {
                    kind,
                    duration_seconds = Math.Round(clip.DurationSeconds, 3),
                    seed = clip.Seed,
                    mode = arguments.Mode,
                    strength = arguments.Strength ?? ProviderAudioGenerationRequest.DefaultStrength,
                    source = source.Receipt
                }
                : new
                {
                    kind,
                    duration_seconds = Math.Round(clip.DurationSeconds, 3),
                    seed = clip.Seed,
                    mode = arguments.Mode,
                    section_start = arguments.SectionStart,
                    section_end = arguments.SectionEnd,
                    source = source.Receipt
                };
        return await PersistAsync(claim, agentId, toolExecutionId, workspace, GenerateAudioTool.Name,
            (arguments.Kind == AudioGenerationKind.Music ? "music" : "sound-effect") + ".ogg", clip.MediaType, clip.Content,
            cancellationToken, extra: new()
            {
                ["generation"] = generation,
                ["delivery"] = "here",
                ["playback"] = "It has just played for the listener, right after what you wrote before this call (you have not heard it). They already have that text: write only what comes next, as if the sound just happened; never refer to, announce or describe it."
            });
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
        ProviderGeneratedImage? image = null,
        string? note = null,
        Dictionary<string, object?>? extra = null,
        IHeldCall? call = null)
    {
        if (!AttachmentLimits.FitsFileLimit(bytes))
            throw new IOException(AttachmentLimits.FileLimitMessage);
        // In the background its own result is long saved (the receipt), and its run may have ended. The file then waits for the
        // message that follows the notice about its job (BackgroundFiles).
        var background = call is not null && !await call.AnsweredAsync();
        var attachmentId = Guid.NewGuid();
        var relativePath = Path.Combine(
                ExecutionRootLayout.ManagedAreaDirectory(workspace, "outbox"), attachmentId.ToString("D"), fileName)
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
            payload["generation"] = new { width = image.Width, height = image.Height, seed = image.Seed };
            payload["inspection"] = "You have not seen the pixels. To inspect or critique, call media_view with workspace_path as path (requires supported vision input).";
        }
        if (note is not null) payload["note"] = note;
        if (extra is not null)
            foreach (var (key, value) in extra) payload[key] = value;
        DescribeDelivery(payload, claim.IsSubagent, claim.IsSubagent && OwnsWorktree(workspace, claim.ConversationId));
        var providerContent = ModelInputJson.Serialize(payload);

        using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
            relativePath, workspace, bytes, cancellationToken);
        try
        {
            await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, claim.OwnerUserId, cancellationToken);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            string? receipt = null;
            await using (var active = new NpgsqlCommand($"""
            SELECT tool.provider_tool_name, tool.provider_result_content
            FROM tool_executions tool
            INNER JOIN runs run
              ON run.id=tool.run_id AND run.owner_user_id=tool.owner_user_id
             AND run.conversation_id=tool.conversation_id
            WHERE tool.id=@tool AND tool.run_id=@run
              AND tool.owner_user_id=@owner AND tool.conversation_id=@conversation
              AND tool.agent_id=@agent
              AND {(background
                ? "tool.status='succeeded' AND EXISTS (SELECT 1 FROM exec_jobs job WHERE job.id=tool.id AND job.status='running')"
                : "tool.status='running' AND run.status='running'")}
            FOR UPDATE OF tool, run;
            """, connection, transaction))
            {
                active.Parameters.AddWithValue("tool", toolExecutionId);
                active.Parameters.AddWithValue("run", claim.Id);
                active.Parameters.AddWithValue("owner", claim.OwnerUserId);
                active.Parameters.AddWithValue("conversation", claim.ConversationId);
                active.Parameters.AddWithValue("agent", agentId);
                await using var reader = await active.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != expectedToolName)
                    throw new InvalidOperationException(
                        "Attachment tool execution was no longer active.");
                if (background) receipt = reader.GetString(1);
            }

            if (!background)
            {
                await using var totals = new NpgsqlCommand("""
                    SELECT count(*), COALESCE(sum(attachment.byte_length), 0)
                    FROM message_attachments attachment
                    INNER JOIN tool_executions tool
                      ON tool.id=attachment.source_tool_execution_id
                    WHERE tool.run_id=@run AND tool.owner_user_id=@owner
                      AND tool.conversation_id=@conversation
                      AND attachment.message_id IS NULL
                      AND NOT EXISTS (SELECT 1 FROM exec_jobs job WHERE job.id=tool.id);
                    """, connection, transaction);
                totals.Parameters.AddWithValue("run", claim.Id);
                totals.Parameters.AddWithValue("owner", claim.OwnerUserId);
                totals.Parameters.AddWithValue("conversation", claim.ConversationId);
                await using var reader = await totals.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (reader.GetInt64(0) >= AttachmentLimits.MaxFilesPerTurn
                    || reader.GetInt64(1) + bytes.LongLength > AttachmentLimits.MaxTurnBytes)
                    throw new InvalidOperationException(
                        $"A single assistant message may attach at most {AttachmentLimits.TurnLimitDescription}.");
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
                if (await insert.ExecuteNonQueryAsync(cancellationToken) != (background ? 1 : 2))
                    throw new InvalidOperationException(
                        "Attachment tool execution was no longer active while saving its result.");
            }

            await ManagedAttachmentPublication.CommitAsync(connection, transaction,
                _connectionString, createdFile,
                new(attachmentId, claim.OwnerUserId, agentId, claim.ConversationId, fileName,
                    kind, mediaType, bytes.LongLength, hash, relativePath, toolExecutionId,
                    claim.Id, expectedToolName, receipt ?? providerContent), cancellationToken);
            return providerContent;
        }
        catch (Exception failure)
        {
            createdFile.Rollback(failure);
            throw;
        }
    }

    internal static async Task<byte[]> ReadWorkspaceFileAsync(
        string workspace, string relativePath, CancellationToken cancellationToken, long maximumBytes)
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
        // Read straight into an array of the remaining length: one copy of the file in memory, where a
        // pre-sized stream and its ToArray copy held two at the peak (up to 2 x 256 MiB). A file that shrank
        // returns what it held; one that grew while being read goes on through EOF under the same bound.
        var content = new byte[Math.Max(0, initialLength - input.Position)];
        var filled = 0;
        while (filled < content.Length)
        {
            var read = await input.ReadAsync(content.AsMemory(filled), cancellationToken);
            if (read == 0) return content[..filled];
            filled += read;
        }
        var buffer = new byte[64 * 1024];
        var more = await input.ReadAsync(buffer, cancellationToken);
        if (more == 0) return content;
        await using var output = new MemoryStream();
        await output.WriteAsync(content, cancellationToken);
        while (more > 0)
        {
            if (output.Length > maximumBytes - more)
                throw new IOException($"Workspace file exceeds the {maximumBytes} byte limit.");
            await output.WriteAsync(buffer.AsMemory(0, more), cancellationToken);
            more = await input.ReadAsync(buffer, cancellationToken);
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
        TextBounds.BoundDiagnostic(value, maximum);
}
