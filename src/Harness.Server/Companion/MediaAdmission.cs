using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

internal sealed record MediaAdmissionRequest(Guid OwnerUserId, string Path, byte[] Bytes, EffectiveMediaLimits Limits, bool SupportsImages, bool SupportsVideos, bool SupportsAudio,
    RunWorker.RunClaim? Claim, Guid ExecutionId);

/// <summary>
/// Where a file meets a model's limit (specification 16.3). Selection can change after staging, so this
/// runs when media is about to be sent, never at upload. A file over the limit, or over the per-side and
/// megapixel limits that downscaling can fix, is compressed if the result is still usable; otherwise the
/// tool fails loudly. The stored original never changes, and nothing is dropped or truncated silently.
/// </summary>
internal sealed class MediaAdmission(WorkspaceSettings workspaces, IOwnerRuntimes owners, IConfiguration configuration,
    TimeProvider time, AssistantDeltaBroadcaster? broadcaster = null, MediaMemoryGate? memory = null, OwnerWorkFence? ownerWork = null)
{
    private readonly MediaMemoryGate _memory = memory ?? new();

    internal static readonly TimeSpan JobDeadline = TimeSpan.FromSeconds(120);
    // One compression at a time across the instance (spec 11.3): a guard inside each Pod could not bound them all.
    private readonly SemaphoreSlim _oneJob = new(1, 1);
    private static readonly TimeSpan SoundRefusalLifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<(Guid Provider, string Model), long> _refusesSound = new();
    private string Root(Guid owner) => Path.Combine(workspaces.OwnerRoot(owner), MediaStorage.RootDirectory);

    /// <summary>A turn to hold a file of this size in memory, before reading it, or a retryable refusal.</summary>
    internal async Task<MediaMemoryGate.Lease> ReserveMemoryAsync(string path, long bytes, CancellationToken cancellationToken) =>
        await _memory.AcquireAsync(bytes, MediaMemoryGate.ToolWait, cancellationToken)
        ?? throw new MediaRefusalException(NodeErrors.MediaBusy, _memory.BusyMessage(bytes), path, retryable: true);

    /// <summary>
    /// Some servers do not state whether their model takes sound, and only sending it some tells (RunWorker.AdmitMediaResultAsync). A refusal is
    /// remembered for a while, so later calls are refused before anything is read, and a changed model is noticed.
    /// </summary>
    internal void RememberRefusesSound(ProviderConfig provider) => _refusesSound[(provider.Id, provider.Model)] = time.GetTimestamp();

    internal bool RefusesSound(ProviderConfig provider) =>
        _refusesSound.TryGetValue((provider.Id, provider.Model), out var at) && time.GetElapsedTime(at) < SoundRefusalLifetime;

    internal async Task<HarnessToolResult> AdmitAsync(MediaAdmissionRequest request, CancellationToken cancellationToken)
    {
        var mediaType = MediaViewTool.ViewedMediaType(request.Bytes);
        // Compression cannot help a model with no path for the modality, so this comes first.
        if (MediaViewTool.ModalityRefusal(mediaType, request.SupportsImages, request.SupportsVideos, request.SupportsAudio) is { } refusal)
            throw new MediaRefusalException(NodeErrors.ModelLacksModality, refusal, request.Path);
        if (request.Bytes.LongLength > MediaLimits.CeilingBytes)
            throw new MediaRefusalException(NodeErrors.MediaOverCeiling,
                $"{request.Path} is {MediaLimits.Describe(request.Bytes.LongLength)}, over the {MediaLimits.Describe(MediaLimits.CeilingBytes)} deployment ceiling. It was not processed or sent.",
                request.Path, MediaLimits.CeilingBytes);
        var limit = request.Limits.SendableBytes(mediaType);
        if (mediaType != MediaViewTool.OggAudio && request.Bytes.LongLength <= limit)
        {
            try
            {
                return WithPreviewRule(await ReadAsync(request.Path, request.Bytes, request, cancellationToken));
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                // Over the per-side or megapixel limits, downscaling does not lose the file's meaning. A
                // file that is broken or over the duration limit stays refused with its original error.
                if (!await FixableByDownscalingAsync(request.Bytes, mediaType, cancellationToken)) throw;
            }
        }
        return await CompressAsync(request, mediaType, limit, cancellationToken);
    }

    private static Task<HarnessToolResult> ReadAsync(string path, byte[] bytes, MediaAdmissionRequest request, CancellationToken cancellationToken) =>
        MediaViewTool.ReadSnapshotAsync(path, bytes, request.SupportsImages, request.SupportsVideos, cancellationToken, request.SupportsAudio, MediaLimits.CeilingBytes);

    // A viewed file above the preview limit is not retained in PostgreSQL: the UI offers the file itself.
    internal static HarnessToolResult WithPreviewRule(HarnessToolResult result)
    {
        if (result.MediaPreview is not { } preview || preview.Content.LongLength <= MediaLimits.PreviewBytes) return result;
        var receipt = JsonNode.Parse(result.Content)!.AsObject();
        receipt["preview_saved"] = false;
        receipt["retention"] = $"This file is above the {MediaLimits.Describe(MediaLimits.PreviewBytes)} preview limit, so no preview was saved. The media is supplied live and is not replayed to the model; the user can open the file itself. Record your observations now.";
        return result with { Content = receipt.ToJsonString(ModelInputJson.Options), MediaPreview = null };
    }

    private async Task<bool> FixableByDownscalingAsync(byte[] bytes, string mediaType, CancellationToken cancellationToken)
    {
        MediaFacts facts;
        try { facts = await ProbeAsync(bytes, mediaType, cancellationToken); }
        catch (IOException) when (!cancellationToken.IsCancellationRequested) { return false; }
        return facts.Kind switch
        {
            MediaKind.Image => facts.Width > 8192 || facts.Height > 8192 || (long)facts.Width * facts.Height > 16_777_216,
            MediaKind.Video => facts.DurationSeconds <= VideoMediaReader.MaxDurationSeconds
                && (facts.Width > 4096 || facts.Height > 4096 || (long)facts.Width * facts.Height > 8_000_000),
            _ => false
        };
    }

    private static string FormatOf(string mediaType) => mediaType switch
    {
        "image/png" => "png_pipe",
        "image/jpeg" => "jpeg_pipe",
        "image/webp" => "webp_pipe",
        "video/mp4" => "mov",
        "audio/wav" => "wav",
        MediaViewTool.OggAudio => "ogg",
        _ => "matroska"
    };

    /// <summary>Reads facts without the model limits: a file over them is exactly what this is for.</summary>
    internal async Task<MediaFacts> ProbeAsync(byte[] bytes, string mediaType, CancellationToken cancellationToken)
    {
        if (mediaType.StartsWith("image/", StringComparison.Ordinal))
        {
            var (width, height) = GeneratedImageSanitizer.Inspect(bytes, mediaType, enforceLimits: false);
            return new(MediaKind.Image, width, height, 0, null, false, 0, 0, bytes.LongLength);
        }
        if (mediaType == "audio/wav")
        {
            var (channels, rate, seconds) = WavFacts(bytes);
            return new(MediaKind.Wav, 0, 0, seconds, null, false, channels, rate, bytes.LongLength);
        }
        if (mediaType == MediaViewTool.OggAudio)
        {
            var (channels, rate, seconds) = OggFacts(bytes);
            return new(MediaKind.Ogg, 0, 0, seconds, null, false, channels, rate, bytes.LongLength);
        }
        var metadata = await VideoMediaReader.ProbeBytesAsync(bytes, mediaType, enforceLimits: false, cancellationToken);
        return new(MediaKind.Video, metadata.Width, metadata.Height, metadata.Duration, metadata.FrameRate, metadata.AudioTracks > 0, 0, 0, bytes.LongLength);
    }

    internal static (int Channels, int SampleRate, double Seconds) WavFacts(ReadOnlySpan<byte> bytes)
    {
        var position = 12;
        int channels = 0, rate = 0, blockAlign = 0;
        long data = 0;
        while (position + 8 <= bytes.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(position + 4, 4));
            if (bytes.Slice(position, 4).SequenceEqual("fmt "u8) && position + 24 <= bytes.Length)
            {
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(position + 10, 2));
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(position + 12, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(position + 20, 2));
            }
            else if (bytes.Slice(position, 4).SequenceEqual("data"u8))
            {
                data = Math.Min(size, bytes.Length - position - 8L);
                break;
            }
            position = checked(position + 8 + (int)Math.Min(size + (size & 1), int.MaxValue - position - 8));
        }
        if (channels == 0 || rate <= 0 || blockAlign == 0) throw new IOException("The WAV header is missing or malformed.");
        return (channels, rate, (double)data / blockAlign / rate);
    }

    // Ogg (RFC 3533): the first page holds the codec's header, and the last page's position is the length in samples.
    internal static (int Channels, int SampleRate, double Seconds) OggFacts(ReadOnlySpan<byte> bytes)
    {
        const int pageHeader = 27;
        var last = bytes.LastIndexOf("OggS"u8);
        if (bytes.Length > pageHeader && last >= 0 && last + 14 <= bytes.Length)
        {
            var codec = bytes[Math.Min(bytes.Length, pageHeader + bytes[pageHeader - 1])..];
            var position = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(last + 6, 8));
            // Opus always counts at 48 kHz, from before the samples a decoder drops.
            var (channels, rate, dropped) = codec.Length >= 12 && codec.StartsWith("OpusHead"u8)
                ? (codec[9], 48_000, BinaryPrimitives.ReadUInt16LittleEndian(codec.Slice(10, 2)))
                : codec.Length >= 16 && codec.StartsWith("\u0001vorbis"u8)
                ? (codec[11], (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(codec.Slice(12, 4))), 0) : default;
            if (channels > 0 && rate is >= 1_000 and <= MediaCompressionRunner.MaximumSampleRate && position > dropped)
                return (channels, rate, (double)(position - dropped) / rate);
        }
        throw new IOException("It is not a complete Ogg file of Opus or Vorbis sound.");
    }

    private async Task<HarnessToolResult> CompressAsync(MediaAdmissionRequest request, string mediaType, long limit, CancellationToken cancellationToken)
    {
        MediaRefusalException Refuse(string reason, MediaKind? kind) => new(NodeErrors.MediaUnusableAfterCompression,
            $"{request.Path} could not be made to fit this model: {reason}. Limit {MediaLimits.Describe(limit)}{(kind is { } known ? "; floor " + MediaCompressionPlan.FloorDescription(known) : "")}. Nothing was sent. Tell the user; the stored file is unchanged.",
            request.Path, limit, kind is { } floor ? MediaCompressionPlan.FloorDescription(floor) : null);
        MediaFacts source;
        try { source = await ProbeAsync(request.Bytes, mediaType, cancellationToken); }
        catch (IOException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw Refuse($"it could not be inspected ({TextBounds.BoundDiagnostic(exception.Message, 200)})", null);
        }
        if (source.Kind == MediaKind.Video && source.DurationSeconds > VideoMediaReader.MaxDurationSeconds)
            throw Refuse($"it runs {source.DurationSeconds:0} seconds, over the {VideoMediaReader.MaxDurationSeconds}-second limit, and compression never trims", MediaKind.Video);
        if (source.Kind is MediaKind.Wav or MediaKind.Ogg && MediaCompressionPlan.FloorSampleBytes(source) > limit)
            throw Refuse($"it runs {source.DurationSeconds:0} seconds, too long even at the floor, and nothing trims it. View a shorter part", source.Kind);

        var digest = Convert.ToHexString(SHA256.HashData(request.Bytes)).ToLowerInvariant();
        // Under this owner: the digest and limit name a file only within one owner's tree, so no private result crosses owners.
        var root = Root(request.OwnerUserId);
        var derivedDirectory = Path.Combine(root, MediaStorage.DerivedDirectory);
        var extension = source.Kind == MediaKind.Video ? ".mp4" : source.Kind is MediaKind.Wav or MediaKind.Ogg ? ".wav" : mediaType == "image/jpeg" ? ".jpg" : ".webp";
        var derivedPath = Path.Combine(derivedDirectory, $"{digest}-{limit}{extension}");
        // The digest and limit are its key, and it is verified again on every use.
        if (await UseDerivedAsync(request, source, derivedPath, limit, cancellationToken) is { } cached) return cached;

        using var fenced = ownerWork?.Enter(request.OwnerUserId, cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fenced?.Token ?? cancellationToken);
        deadline.CancelAfter(JobDeadline);
        try
        {
            // Compression needs the owner's execution container, so it may start the Pod, and this lease pins it through publication.
            // Before the instance's turn: one owner's cold start must not hold up everyone else's compression.
            await using var lease = await owners.AcquireAsync(request.OwnerUserId, OwnerRuntimePurpose.Media, deadline.Token);
            // The wait counts against the deadline.
            await _oneJob.WaitAsync(deadline.Token);
            try
            {
                if (await UseDerivedAsync(request, source, derivedPath, limit, deadline.Token) is { } raced) return raced;
                workspaces.EnsureOwner(request.OwnerUserId);
                var jobId = Guid.NewGuid();
                var jobDirectory = Path.Combine(root, MediaStorage.JobsDirectory, jobId.ToString("D"));
                CreatePrivateDirectory(jobDirectory);
                try
                {
                    await File.WriteAllBytesAsync(Path.Combine(jobDirectory, MediaStorage.InputFile), request.Bytes, deadline.Token);
                    var format = FormatOf(mediaType);
                    long? lastBytes = null;
                    string reason = "no attempt was possible";
                    var started = time.GetTimestamp();
                    for (var attempt = 0; ; attempt++)
                    {
                        var remaining = JobDeadline - time.GetElapsedTime(started);
                        var plan = MediaCompressionPlan.Next(jobId, source, format, limit, attempt, lastBytes, Math.Max(1, (int)remaining.TotalSeconds));
                        if (plan is null) break;
                        Progress(request, source.Kind, attempt);
                        var outcome = await lease.Runtime.CompressMediaAsync(plan, deadline.Token);
                        if (!outcome.Succeeded)
                        {
                            reason = outcome.Error ?? "the compression job failed";
                            continue;
                        }
                        var outputPath = Path.Combine(jobDirectory, plan.OutputName);
                        var output = new FileInfo(outputPath);
                        if (!output.Exists || output.LinkTarget is not null) { reason = "the compression job produced no file"; continue; }
                        lastBytes = output.Length;
                        var verdict = await VerifyAsync(request, source, outputPath, limit, deadline.Token);
                        if (verdict.Reason is not null) { reason = verdict.Reason; continue; }
                        CreatePrivateDirectory(derivedDirectory);
                        File.Move(outputPath, derivedPath, overwrite: true);
                        return Receipt(verdict.Result!, source, verdict.Facts!, attempt + 1);
                    }
                    throw Refuse($"no attempt was usable ({reason})", source.Kind);
                }
                finally
                {
                    try { Directory.Delete(jobDirectory, recursive: true); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The retention service removes abandoned jobs. */ }
                }
            }
            finally { _oneJob.Release(); }
        }
        catch (OwnerRuntimeUnavailableException unavailable)
        {
            throw Refuse(unavailable.Message, source.Kind);
        }
        // The owner's fence, not the clock: the account was disabled or deleted while this ran.
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && fenced?.Token.IsCancellationRequested == true)
        {
            throw new MediaRefusalException(NodeErrors.AccountDisabled,
                $"Compressing {request.Path} stopped because this account can no longer run work. Nothing was sent.", request.Path, limit);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Refuse($"it did not finish within the {JobDeadline.TotalSeconds:0}-second deadline", source.Kind);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not MediaRefusalException
            && exception is HttpRequestException or NotSupportedException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            // Never the foreground stop-the-run path an agent command's uncertain settlement takes.
            throw Refuse($"the compression job failed ({TextBounds.BoundDiagnostic(exception.Message, 200)})", source.Kind);
        }
    }

    // The server and the execution containers run as one UID, and no agent command can reach beside the workspaces.
    private static void CreatePrivateDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void Progress(MediaAdmissionRequest request, MediaKind kind, int attempt)
    {
        if (request.Claim is { } claim)
            broadcaster?.PublishToolProgress(claim.OwnerUserId, claim.ConversationId, claim.Id, request.ExecutionId,
                new(attempt + 1, MediaCompressionPlan.MaxAttempts, $"{(kind == MediaKind.Ogg ? "Converting" : "Compressing")} {Path.GetFileName(request.Path)} for this model"));
    }

    private async Task<HarnessToolResult?> UseDerivedAsync(MediaAdmissionRequest request, MediaFacts source, string derivedPath, long limit, CancellationToken cancellationToken)
    {
        var info = new FileInfo(derivedPath);
        if (!info.Exists || info.LinkTarget is not null) return null;
        var verdict = await VerifyAsync(request, source, derivedPath, limit, cancellationToken);
        if (verdict.Reason is null) return Receipt(verdict.Result!, source, verdict.Facts!, 0);
        // A copy that no longer verifies is not used, and the next job replaces it.
        File.Delete(derivedPath);
        return null;
    }

    private async Task<(string? Reason, HarnessToolResult? Result, MediaFacts? Facts)> VerifyAsync(MediaAdmissionRequest request, MediaFacts source, string path, long limit, CancellationToken cancellationToken)
    {
        // A regular file only: this was written by a job that decodes hostile input, and opening a FIFO it
        // left behind would block, holding the one compression slot.
        await using var input = WorkspaceFileSystem.OpenFileForRead(Path.GetFileName(path), Path.GetDirectoryName(path)!);
        var length = input.Length;
        if (length > limit) return ($"it is still {MediaLimits.Describe(length)}", null, null);
        var bytes = new byte[length];
        await input.ReadExactlyAsync(bytes, cancellationToken);
        try
        {
            var type = MediaViewTool.DetectMediaType(bytes);
            // The existing inspection, and only then the floors.
            var result = await ReadAsync(request.Path, bytes, request, cancellationToken);
            var facts = await ProbeAsync(bytes, type, cancellationToken);
            return MediaCompressionPlan.Unusable(source, facts, limit) is { } unusable ? (unusable, null, null) : (null, result, facts);
        }
        catch (IOException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ($"its output failed inspection ({TextBounds.BoundDiagnostic(exception.Message, 200)})", null, null);
        }
    }

    // An honest receipt: the model knows it may be missing detail.
    private static HarnessToolResult Receipt(HarnessToolResult result, MediaFacts source, MediaFacts sent, int attempts)
    {
        var receipt = JsonNode.Parse(result.Content)!.AsObject();
        var sound = sent.Kind == MediaKind.Wav;
        if (sound)
            receipt["processing"] = $"Decoded to {sent.SampleRate} Hz, {sent.Channels}-channel PCM WAV; the source has {source.SampleRate} Hz, {source.Channels} channels. No speech transcription.";
        if (source.Kind == MediaKind.Ogg)
        {
            receipt["converted_from"] = MediaViewTool.OggAudio;
            if (sent.SampleRate == source.SampleRate && sent.Channels == source.Channels)
                return WithPreviewRule(result with { Content = receipt.ToJsonString(ModelInputJson.Options) });
        }
        receipt["compressed"] = true;
        receipt["compression"] = JsonSerializer.SerializeToNode(new
        {
            attempts,
            original_bytes = source.Bytes,
            sent_bytes = sent.Bytes,
            original_width = sound ? (int?)null : source.Width,
            original_height = sound ? (int?)null : source.Height,
            sent_width = sound ? (int?)null : sent.Width,
            sent_height = sound ? (int?)null : sent.Height,
            note = "A compressed copy was sent because the full one is over this model's limit. It may be missing detail. The stored file is unchanged."
        }, ModelInputJson.Options);
        return WithPreviewRule(result with { Content = receipt.ToJsonString(ModelInputJson.Options) });
    }

    /// <summary>Marks a device output directory for expiry (specification 16.4).</summary>
    internal async Task RecordDeviceOutputAsync(RunWorker.RunClaim claim, Guid agentId, Guid executionId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres"), claim.OwnerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO companion_device_outputs (tool_execution_id, owner_user_id, agent_id, conversation_id)
            VALUES (@tool, @owner, @agent, @conversation) ON CONFLICT (tool_execution_id) DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("tool", executionId);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// Expires device captures and their previews, and sweeps compressed copies by age and quota, oldest
/// first (specification 16.3, 16.4). Originals and other media are never touched.
/// </summary>
internal sealed class MediaRetentionService(IConfiguration configuration, WorkspaceSettings workspaces, ExecutionRootResolver roots,
    DatabaseInitializationReadiness readiness, TimeProvider time, ILogger<MediaRetentionService> logger, IRuntimeSettingsAccessor? settings = null) : BackgroundService
{
    internal const long DerivedQuotaBytes = 2L * 1024 * 1024 * 1024;
    internal static readonly TimeSpan DerivedRetention = TimeSpan.FromDays(7);
    internal static readonly TimeSpan AbandonedRetention = TimeSpan.FromDays(1);
    internal static readonly TimeSpan CallRecordRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        using var timer = new PeriodicTimer(SweepInterval, time);
        do
        {
            try { await SweepAsync(stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested
                && exception is NpgsqlException or IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or AggregateException)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Media retention sweep failed; it will run again");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Each owner's tree, so one owner's copies cannot push out another's: the quota below is per owner. One owner's storage
    // failure is that owner's: it is logged, the others are swept, device outputs expire for everyone, and it is reported after.
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var failures = new List<Exception>();
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            try
            {
                var root = Path.Combine(workspaces.OwnerRoot(owner), MediaStorage.RootDirectory);
                SweepDerived(Path.Combine(root, MediaStorage.DerivedDirectory), now);
                SweepAbandoned(Path.Combine(root, MediaStorage.JobsDirectory), now);
                SweepAbandoned(Path.Combine(root, MediaStorage.TransfersDirectory), now);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(exception);
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Media retention for account {AccountId} failed; it runs again next sweep", owner);
            }
        }
        await ExpireDeviceOutputsAsync(now, failures, cancellationToken);
        if (failures.Count > 0)
            throw new AggregateException("Media retention swept every account, but some of their storage failed.", failures);
    }

    internal static void SweepDerived(string directory, DateTimeOffset now)
    {
        if (!Directory.Exists(directory)) return;
        var files = new DirectoryInfo(directory).EnumerateFiles().OrderBy(file => file.LastWriteTimeUtc).ToList();
        var total = files.Sum(file => file.Length);
        foreach (var file in files)
        {
            if (now - file.LastWriteTimeUtc >= DerivedRetention || total > DerivedQuotaBytes)
            {
                total -= file.Length;
                file.Delete();
            }
        }
    }

    private static void SweepAbandoned(string directory, DateTimeOffset now)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var entry in new DirectoryInfo(directory).EnumerateDirectories())
            if (now - entry.LastWriteTimeUtc >= AbandonedRetention) entry.Delete(recursive: true);
    }

    // Retention follows every account in any state, one owner's transaction at a time, and holds none
    // across the filesystem work.
    private async Task ExpireDeviceOutputsAsync(DateTimeOffset now, List<Exception> failures, CancellationToken cancellationToken)
    {
        var days = settings is null ? RuntimeSettingsDefaults.DefaultDeviceCaptureRetentionDays
            : (await settings.GetAsync(cancellationToken)).DeviceCaptureRetentionDays;
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken))
        {
            var due = new List<(Guid Execution, Guid Agent, Guid Conversation)>();
            await using (var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken))
            await using (var read = new NpgsqlCommand("""
                SELECT tool_execution_id, agent_id, conversation_id FROM companion_device_outputs
                WHERE owner_user_id=@owner AND expired_at IS NULL AND created_at < @cutoff ORDER BY created_at LIMIT 500;
                """, scope.Connection, scope.Transaction))
            {
                read.Parameters.AddWithValue("owner", owner);
                read.Parameters.AddWithValue("cutoff", now.AddDays(-days).UtcDateTime);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) due.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            }
            foreach (var (execution, agent, conversation) in due)
            {
                // A missing root or directory has nothing left to expire. Anything else retries next sweep, and the
                // owner's other outputs and every other owner still expire.
                try
                {
                    var root = await roots.ResolveAsync(owner, agent, conversation, cancellationToken);
                    WorkspaceFileSystem.DeleteTreeIfExists(root.ServerPath, MediaStorage.DeviceOutputDirectory(execution));
                    // One of a conversation that moved into a project later: not carried yet, or left behind by a copy to a share.
                    if (root.Kind == ExecutionRootKind.Worktree)
                        WorkspaceFileSystem.DeleteTreeIfExists(root.AgentServerPath, MediaStorage.DeviceOutputDirectory(execution));
                }
                catch (ProjectStorageOfflineException) { continue; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(exception);
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Expiring device output {ExecutionId} failed; it runs again next sweep", execution);
                    continue;
                }
                await using var markScope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
                await using var mark = new NpgsqlCommand("""
                    DELETE FROM tool_media_previews WHERE tool_execution_id=@execution;
                    UPDATE companion_device_outputs SET expired_at=clock_timestamp() WHERE tool_execution_id=@execution AND owner_user_id=@owner;
                    """, markScope.Connection, markScope.Transaction);
                mark.Parameters.AddWithValue("execution", execution);
                mark.Parameters.AddWithValue("owner", owner);
                await mark.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var pruneScope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var prune = new NpgsqlCommand(
                "DELETE FROM companion_device_calls WHERE owner_user_id=@owner AND created_at < @cutoff AND admission_expires_at < clock_timestamp();",
                pruneScope.Connection, pruneScope.Transaction);
            prune.Parameters.AddWithValue("owner", owner);
            prune.Parameters.AddWithValue("cutoff", now.Subtract(CallRecordRetention).UtcDateTime);
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
