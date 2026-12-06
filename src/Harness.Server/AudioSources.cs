using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Npgsql;

/// <summary>Where a generation's source audio comes from (docs/media.md#audio-sources).</summary>
internal enum AudioSourceKind
{
    LastClip,
    File,
    Link,
    Played
}

/// <summary>
/// generate_audio's <c>source</c> as the agent wrote it: <c>last_clip</c> (the conversation's newest generate_audio clip:
/// no path to copy, which gemma4 got wrong in round 46), a workspace path, an http(s) link (accepted exactly when Cloak's
/// <c>/play</c> would play it), <c>played</c> or <c>played:N</c> (a track the bot played in this conversation's voice
/// room, newest first).
/// </summary>
internal sealed record AudioSourceReference(AudioSourceKind Kind, string Value, int Number = 1)
{
    internal const int MaxCharacters = 2_048;
    // voice-music.mjs MUSIC_PLAYED_KEPT.
    internal const int MaxPlayed = 10;

    internal string Text => Kind switch
    {
        AudioSourceKind.Played => Number == 1 ? "played" : $"played:{Number.ToString(CultureInfo.InvariantCulture)}",
        _ => Value
    };

    internal string KindName => Kind switch
    {
        AudioSourceKind.LastClip => "last_clip",
        AudioSourceKind.File => "file",
        AudioSourceKind.Link => "link",
        _ => "played"
    };

    internal static bool TryParse(string text, out AudioSourceReference? reference, out string? error)
    {
        reference = null;
        error = null;
        if (text.Length is 0 or > MaxCharacters || text.Any(char.IsControl) || !TextBounds.IsPersistable(text))
        {
            error = $"source must be 1–{MaxCharacters} characters without control characters. No audio was generated.";
            return false;
        }
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            reference = new(AudioSourceKind.Link, text);
        else if (text.Equals("last_clip", StringComparison.OrdinalIgnoreCase))
            reference = new(AudioSourceKind.LastClip, "last_clip");
        else if (text.Equals("played", StringComparison.OrdinalIgnoreCase))
            reference = new(AudioSourceKind.Played, "played");
        else if (text.StartsWith("played:", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(text.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number is < 1 or > MaxPlayed)
            {
                error = $"source played:N takes N from 1 (the latest track) to {MaxPlayed}. No audio was generated.";
                return false;
            }
            reference = new(AudioSourceKind.Played, "played", number);
        }
        else reference = new(AudioSourceKind.File, text);
        return true;
    }
}

/// <summary>A failure to read, fetch or fit a source: the agent's to correct, said in a sentence.</summary>
internal sealed class AudioSourceException(string message) : Exception(message + " No audio was generated.");

/// <summary>
/// A source decoded to what the Stable Audio servers take (a 44.1 kHz stereo 16-bit WAV, at most the clip's length), held
/// in memory only. <see cref="Receipt"/> names the source for the tool result, never audio.
/// </summary>
internal sealed record ResolvedAudioSource(ReadOnlyMemory<byte> Wave, double Seconds, Dictionary<string, object?> Receipt);

/// <summary>
/// Resolves generate_audio's source to a WAV in memory (docs/media.md#audio-sources). A workspace file is copied, and a
/// link or a played track downloaded by audio-source.mjs (the bridge's own /play rule and downloader, run as a process),
/// into a private directory under the server's temporary directory (memory-backed in the deployment) that is deleted as
/// soon as the source is decoded; ffmpeg decodes it to the servers' format cut to the clip's length, on its standard
/// output, so the decoded WAV needs no file and no cleanup after the call. At most two sources are resolved at once.
/// </summary>
internal sealed class AudioSourceResolver(
    IConfiguration configuration,
    CloakAdapterSettings? cloak = null,
    ICloakMediaTransport? transport = null)
{
    internal const int SampleRate = 44_100;
    internal const int Channels = 2;
    internal const int BytesPerSecond = SampleRate * Channels * 2;
    // A workspace file is read up to the media ceiling (256 MiB), as an upload of media may be.
    internal const long MaxFileBytes = AttachmentLimits.MediaCeilingBytes;
    // Download: voice-music.mjs (10 minutes, plus a playlist read for a playlist link); decoding: 2 minutes.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(13);
    private static readonly TimeSpan DecodeTimeout = TimeSpan.FromMinutes(2);
    private const int MaxFetcherOutputBytes = 16 * 1024;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly SemaphoreSlim _gate = new(2, 2);

    internal string FfmpegExecutable { get; init; } = GeneratedAudioEncoder.Executable;

    internal async Task<ResolvedAudioSource> ResolveAsync(RunWorker.RunClaim claim, string workspace,
        ProviderAudioGenerationRequest request, CancellationToken cancellationToken)
    {
        var source = request.Source ?? throw new ArgumentException("The request has no source.", nameof(request));
        await _gate.WaitAsync(cancellationToken);
        var directory = Path.Combine(Path.GetTempPath(), "harness-audio-source", Guid.NewGuid().ToString("N"));
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var receipt = new Dictionary<string, object?> { ["kind"] = source.KindName, ["reference"] = source.Text };
            var input = Path.Combine(directory, "input");
            switch (source.Kind)
            {
                case AudioSourceKind.LastClip:
                case AudioSourceKind.File:
                    var path = source.Kind == AudioSourceKind.LastClip
                        ? await ReadLastClipAsync(claim, cancellationToken)
                        : await ResolveFileNameAsync(claim, workspace, source.Value, cancellationToken);
                    if (path != source.Value) receipt["workspace_path"] = path;
                    await CopyWorkspaceFileAsync(workspace, path, input, cancellationToken);
                    break;
                case AudioSourceKind.Link:
                    input = await FetchAsync(directory, "link", source.Value, receipt, cancellationToken);
                    break;
                default:
                    var videoId = await ReadPlayedAsync(claim, source.Number, receipt, cancellationToken);
                    input = await FetchAsync(directory, "video", videoId, receipt, cancellationToken);
                    break;
            }
            var (wave, seconds) = await DecodeAsync(input, request.DurationSeconds, cancellationToken);
            Fit(request, seconds);
            receipt["seconds_used"] = Math.Round(seconds, 3);
            return new(wave, seconds, receipt);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { /* Never created. */ }
            finally { _gate.Release(); }
        }
    }

    /// <summary>
    /// The source must cover what the generation keeps of it: a variation remakes the whole clip, so the source is at least
    /// its length; a section keeps the source outside the section, so the source reaches the section's start and, when
    /// the section ends before the clip does, the clip's end.
    /// </summary>
    internal static void Fit(ProviderAudioGenerationRequest request, double seconds)
    {
        var tolerance = ProviderAudioGenerationContract.SourceToleranceSeconds;
        var have = GenerateAudioTool.Seconds(seconds);
        if (request.SectionStart is not { } start)
        {
            if (seconds < request.DurationSeconds - tolerance)
                throw new AudioSourceException($"The source is only {have} s long: ask for duration_seconds {have} or less, or keep it " +
                    $"and continue it from section_start {have}.");
            return;
        }
        if (seconds < start - tolerance)
            throw new AudioSourceException($"The source is only {have} s long, so the section cannot start at " +
                $"{GenerateAudioTool.Seconds(start)} s: use section_start {have} or less.");
        if (request.SectionEnd < request.DurationSeconds - tolerance && seconds < request.DurationSeconds - tolerance)
            throw new AudioSourceException($"The source is only {have} s long, so it cannot fill the clip after the section: end " +
                $"the section at duration_seconds, or ask for duration_seconds {have} or less.");
    }

    // The conversation's newest generate_audio clip (its outbox copy): "a new version of that track".
    private async Task<string> ReadLastClipAsync(RunWorker.RunClaim claim, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($$"""
            SELECT a.workspace_relative_path FROM message_attachments a
            JOIN tool_executions t ON t.id=a.source_tool_execution_id AND t.owner_user_id=a.owner_user_id
            WHERE a.owner_user_id=@owner AND a.conversation_id=@conversation AND a.kind='audio'
              AND t.provider_tool_name='{{GenerateAudioTool.Name}}'
            ORDER BY a.created_at DESC, a.id DESC LIMIT 1
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        return await command.ExecuteScalarAsync(cancellationToken) as string
            ?? throw new AudioSourceException("No clip has been made in this conversation yet.");
    }

    /// <summary>
    /// A bare file name that is not a file at the workspace's root names the conversation's newest attachment of that
    /// name (an upload, a channel file or a tool's file such as generate_audio's music.ogg): the model often gives a
    /// receipt's file_name instead of its workspace_path (GB10 gemma4, round 46). Anything else is the path as given.
    /// </summary>
    private async Task<string> ResolveFileNameAsync(RunWorker.RunClaim claim, string workspace, string value,
        CancellationToken cancellationToken)
    {
        if (value.Contains('/') || value.Contains('\\') || File.Exists(Path.Combine(workspace, value))) return value;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT workspace_relative_path FROM message_attachments
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND original_file_name=@name
            ORDER BY created_at DESC, id DESC LIMIT 1
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("name", value);
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? value;
    }

    private static async Task CopyWorkspaceFileAsync(string workspace, string requested, string destination,
        CancellationToken cancellationToken)
    {
        var path = WorkspacePathNormalization.Normalize(requested, workspace, out _);
        if (Path.IsPathFullyQualified(path))
            throw new AudioSourceException(WorkspacePathNormalization.OutsideWorkspaceMessage(workspace));
        FileStream input;
        try { input = WorkspaceFileSystem.OpenFileForRead(path, workspace); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AudioSourceException($"The source file {path} could not be read: {exception.Message}");
        }
        await using (input)
        {
            if (!input.CanSeek || input.Length > MaxFileBytes)
                throw new AudioSourceException($"The source must be a regular workspace file of at most {MaxFileBytes / (1024 * 1024)} MiB.");
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81_920,
                FileOptions.Asynchronous);
            var buffer = new byte[81_920];
            long copied = 0;
            while (await input.ReadAsync(buffer, cancellationToken) is var read and > 0)
            {
                if ((copied += read) > MaxFileBytes)
                    throw new AudioSourceException($"The source must be a regular workspace file of at most {MaxFileBytes / (1024 * 1024)} MiB.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
    }

    // audio-source.mjs: { path, title, duration, videoId } or { error }. Only a file it reports inside the directory is used.
    private async Task<string> FetchAsync(string directory, string kind, string value, Dictionary<string, object?> receipt,
        CancellationToken cancellationToken)
    {
        if (cloak is null) throw new AudioSourceException("Link and played sources are unavailable on this server.");
        var script = Path.Combine(Path.GetDirectoryName(cloak.BridgeScriptPath)!, "audio-source.mjs");
        var start = new ProcessStartInfo(cloak.NodeExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(script)!
        };
        foreach (var argument in new[] { script, directory, kind, value }) start.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FetchTimeout);
        var (exit, stdout, overflow, _) = await RunAsync(start, MaxFetcherOutputBytes, timeout.Token, cancellationToken,
            "The download took too long.");
        if (overflow) throw new AudioSourceException("The download returned an oversized response.");
        var output = System.Text.Encoding.UTF8.GetString(stdout.Span);
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        JsonDocument document;
        try { document = JsonDocument.Parse(line ?? "", new JsonDocumentOptions { MaxDepth = 4 }); }
        catch (JsonException) { throw new AudioSourceException("The download failed without saying why."); }
        using (document)
        {
            var root = document.RootElement;
            if (exit != 0 || root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("path", out var path)
                || path.ValueKind != JsonValueKind.String)
                throw new AudioSourceException("The download failed: " + (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? TextBounds.BoundDiagnostic(error.GetString()!, 300) : "yt-dlp failed") + ".");
            var file = path.GetString()!;
            if (!string.Equals(Path.GetDirectoryName(file), directory, StringComparison.Ordinal) || !File.Exists(file))
                throw new AudioSourceException("The download reported an unexpected file.");
            if (kind == "link")
            {
                if (root.TryGetProperty("videoId", out var id) && id.ValueKind == JsonValueKind.String)
                    receipt["url"] = "https://www.youtube.com/watch?v=" + id.GetString();
                if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                    receipt["title"] = TextBounds.BoundDiagnostic(title.GetString()!, 200);
            }
            return file;
        }
    }

    // The bridge's record of the tracks that started in this conversation's voice rooms (cloak_music's
    // recently_played); the bot need not be there now.
    private async Task<string> ReadPlayedAsync(RunWorker.RunClaim claim, int number, Dictionary<string, object?> receipt,
        CancellationToken cancellationToken)
    {
        if (transport is null || !await ChannelOwners.IsEligibleAsync(_connectionString, claim.OwnerUserId, cancellationToken))
            throw new AudioSourceException("played needs this conversation's Cloak voice channel.");
        var voice = (await CloakToolService.ReadBindingsAsync(_connectionString, claim.OwnerUserId, claim.ConversationId, cancellationToken))
            .Where(item => item.Mode == "voice" && item.ScopeId is not null).ToArray();
        if (voice.Length == 0) throw new AudioSourceException("played needs this conversation's Cloak voice channel.");
        if (voice.Select(item => (item.AccountId, item.ScopeId)).Distinct().Count() > 1)
            throw new AudioSourceException("This conversation is bound to voice channels in several Cloak servers; played cannot tell which one is meant.");
        JsonElement result;
        try
        {
            result = await transport.MusicAsync(voice[0].AccountId, voice[0].ScopeId!,
                voice.Select(item => item.ConversationId).Distinct(StringComparer.Ordinal).ToArray(),
                claim.OwnerUserId.ToString("N"), new CloakToolArguments(MusicAction: "played", Number: number), null, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ChannelAuthenticationUnavailableException
            or ChannelProtocolException)
        {
            throw new AudioSourceException(exception.Message.TrimEnd('.') + ".");
        }
        if (!result.TryGetProperty("video_id", out var id) || id.ValueKind != JsonValueKind.String
            || id.GetString() is not { Length: 11 } videoId || !videoId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new AudioSourceException("Cloak returned an invalid played track.");
        foreach (var name in new[] { "title", "url", "requested_by" })
            if (result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                receipt[name] = TextBounds.BoundDiagnostic(value.GetString()!, 200);
        return videoId;
    }

    // The canonical 44-byte header of a 16-bit PCM WAV.
    private static void WriteWaveHeader(Span<byte> header, int sampleRate, int channels, uint dataLength)
    {
        var frame = 2 * channels;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 36 + dataLength);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)(sampleRate * frame));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], (ushort)frame);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], dataLength);
    }

    /// <summary>
    /// Decodes the first <paramref name="seconds"/> of any audio (or video's first audio stream) ffmpeg reads from the file
    /// <paramref name="input"/> into a 44.1 kHz stereo 16-bit WAV in memory, read from its standard output, and returns it
    /// with its length. Only the file protocol is allowed for the input, so a playlist or reference file cannot make
    /// ffmpeg open anything else.
    /// </summary>
    internal async Task<(ReadOnlyMemory<byte> Wave, double Seconds)> DecodeAsync(string input, double seconds,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(FfmpegExecutable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-protocol_whitelist", "file", "-i", input, "-map", "0:a:0", "-vn", "-sn", "-dn", "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-ac", Channels.ToString(CultureInfo.InvariantCulture), "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1" })
            start.ArgumentList.Add(argument);
        // The PCM, behind room for its header; one second over the cut is a bound ffmpeg never reaches.
        var bound = checked((int)(44 + (long)Math.Ceiling(seconds * SampleRate) * 2 * Channels + BytesPerSecond));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DecodeTimeout);
        var (exit, wave, overflow, errors) = await RunAsync(start, bound, timeout.Token, cancellationToken,
            "Decoding the source took too long.", outputPrefixBytes: 44);
        if (exit != 0)
            throw new AudioSourceException("The source has no audio ffmpeg can read" +
                (errors.Length > 0 ? ": " + TextBounds.BoundDiagnostic(errors.Trim().Split('\n')[^1], 200) : "") + ".");
        var data = wave.Length - 44;
        if (overflow || data % (2 * Channels) != 0)
            throw new InvalidOperationException("Harness could not decode the source: ffmpeg wrote unexpected PCM.");
        if (data == 0) throw new AudioSourceException("The source has no audio.");
        WriteWaveHeader(wave.Span, SampleRate, Channels, (uint)data);
        return (wave, (double)data / BytesPerSecond);
    }

    // Stream EOF can lag process exit when a descendant inherits the pipes. The operation deadline applies to both.
    private static async Task<(int Exit, Memory<byte> Output, bool Overflow, string Errors)> RunAsync(
        ProcessStartInfo start, int maxOutput, CancellationToken deadline, CancellationToken cancellationToken,
        string timeoutMessage, int outputPrefixBytes = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Harness could not start {Path.GetFileName(start.FileName)}.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException($"Harness could not start {Path.GetFileName(start.FileName)}: {exception.Message}", exception);
        }
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var reading = ReadOutputAsync(stdout.BaseStream, maxOutput, outputPrefixBytes, deadline);
        var errors = ReadTailAsync(stderr, 4096, deadline);
        var exited = process.WaitForExitAsync();
        var settled = Task.WhenAll(exited, reading, errors);
        try
        {
            await settled.WaitAsync(deadline);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!exited.IsCompleted)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { /* It exited concurrently. */ }
            }
            try { await settled.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (settled.IsCanceled) { }
            catch (TimeoutException)
            {
                // The outstanding reads own their buffers. Closing the pipes cannot race with caller storage.
                _ = settled.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                const string pending = "The audio subprocess did not settle during cleanup.";
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(pending, cancellationToken);
                throw new AudioSourceException($"{timeoutMessage} {pending}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new AudioSourceException(timeoutMessage);
        }
        var (output, overflow) = await reading;
        return (process.ExitCode, output, overflow, await errors);
    }

    private static async Task<(Memory<byte> Output, bool Overflow)> ReadOutputAsync(Stream source, int maximum,
        int prefixBytes, CancellationToken cancellationToken)
    {
        using var destination = prefixBytes == 0 ? new MemoryStream() : new MemoryStream(maximum);
        destination.SetLength(prefixBytes);
        destination.Position = prefixBytes;
        var buffer = new byte[81_920];
        var overflow = false;
        while (await source.ReadAsync(buffer, cancellationToken) is var read and > 0)
        {
            var keep = (int)Math.Min(read, Math.Max(0, maximum - destination.Length));
            if (keep < read) overflow = true;
            if (keep > 0) destination.Write(buffer, 0, keep);
        }
        return (destination.GetBuffer().AsMemory(0, (int)destination.Length), overflow);
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, int maximum, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var text = new System.Text.StringBuilder();
        while (await reader.ReadAsync(buffer, cancellationToken) is var read and > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > maximum) text.Remove(0, text.Length - maximum);
        }
        return text.ToString();
    }
}
