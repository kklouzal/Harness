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
    Played,
    Speech
}

/// <summary>
/// generate_audio's <c>source</c> as the agent wrote it: <c>last_clip</c> (the conversation's newest generate_audio clip:
/// no path to copy, which gemma4 got wrong in round 46), a workspace path, an http(s) link (accepted exactly when Cloak's
/// <c>/play</c> would play it), <c>played</c> or <c>played:N</c> (a track the bot played in this conversation's voice
/// room, newest first), or <c>speech:NAME</c> (that speaker's last five minutes of utterances in the room).
/// </summary>
internal sealed record AudioSourceReference(AudioSourceKind Kind, string Value, int Number = 1)
{
    internal const int MaxCharacters = 2_048;
    // voice-music.mjs MUSIC_PLAYED_KEPT.
    internal const int MaxPlayed = 10;

    internal string Text => Kind switch
    {
        AudioSourceKind.Played => Number == 1 ? "played" : $"played:{Number.ToString(CultureInfo.InvariantCulture)}",
        AudioSourceKind.Speech => "speech:" + Value,
        _ => Value
    };

    internal string KindName => Kind switch
    {
        AudioSourceKind.LastClip => "last_clip",
        AudioSourceKind.File => "file",
        AudioSourceKind.Link => "link",
        AudioSourceKind.Played => "played",
        _ => "speech"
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
        else if (text.StartsWith("speech:", StringComparison.OrdinalIgnoreCase))
        {
            var name = ChannelSenderLabel.Sanitize(text[7..]);
            if (name is null)
            {
                error = "source speech:NAME needs the speaker's name as the conversation shows it. No audio was generated.";
                return false;
            }
            reference = new(AudioSourceKind.Speech, name);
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
/// soon as the source is decoded; recent speech is read from the live voice context's memory and never touches a file
/// (owner rule: speech audio stays in memory). ffmpeg decodes either, from the file or from its standard input, to the
/// servers' format cut to the clip's length, on its standard output. At most two sources are resolved at once.
/// </summary>
internal sealed class AudioSourceResolver(
    IConfiguration configuration,
    CloakAdapterSettings? cloak = null,
    ICloakMediaTransport? transport = null,
    ChannelVoiceContextStore? voice = null)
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
        // Speech needs no directory: it never touches a file.
        var directory = source.Kind == AudioSourceKind.Speech ? null
            : Path.Combine(Path.GetTempPath(), "harness-audio-source", Guid.NewGuid().ToString("N"));
        try
        {
            if (directory is null) { }
            else if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var receipt = new Dictionary<string, object?> { ["kind"] = source.KindName, ["reference"] = source.Text };
            var input = directory is null ? null : Path.Combine(directory, "input");
            byte[]? speech = null;
            switch (source.Kind)
            {
                case AudioSourceKind.LastClip:
                case AudioSourceKind.File:
                    var path = source.Kind == AudioSourceKind.LastClip
                        ? await ReadLastClipAsync(claim, cancellationToken)
                        : await ResolveFileNameAsync(claim, workspace, source.Value, cancellationToken);
                    if (path != source.Value) receipt["workspace_path"] = path;
                    await CopyWorkspaceFileAsync(workspace, path, input!, cancellationToken);
                    break;
                case AudioSourceKind.Link:
                    input = await FetchAsync(directory!, "link", source.Value, receipt, cancellationToken);
                    break;
                case AudioSourceKind.Played:
                    var videoId = await ReadPlayedAsync(claim, source.Number, receipt, cancellationToken);
                    input = await FetchAsync(directory!, "video", videoId, receipt, cancellationToken);
                    break;
                default:
                    speech = await ReadSpeechAsync(claim, source.Value, request.DurationSeconds, receipt, cancellationToken);
                    break;
            }
            var (wave, seconds) = await DecodeAsync(input, speech, request.DurationSeconds, cancellationToken);
            Fit(request, seconds, speech is not null);
            receipt["seconds_used"] = Math.Round(seconds, 3);
            return new(wave, seconds, receipt);
        }
        finally
        {
            try
            {
                if (directory is not null) Directory.Delete(directory, recursive: true);
            }
            catch (DirectoryNotFoundException) { /* Never created. */ }
            finally { _gate.Release(); }
        }
    }

    /// <summary>
    /// The source must cover what the generation keeps of it: a variation remakes the whole clip, so the source is at least
    /// its length; a section keeps the source outside the section, so the source reaches the section's start and, when
    /// the section ends before the clip does, the clip's end.
    /// </summary>
    internal static void Fit(ProviderAudioGenerationRequest request, double seconds, bool speech = false)
    {
        var tolerance = ProviderAudioGenerationContract.SourceToleranceSeconds;
        var have = GenerateAudioTool.Seconds(seconds);
        var what = speech ? "That speech is" : "The source is";
        if (request.SectionStart is not { } start)
        {
            if (seconds < request.DurationSeconds - tolerance)
                throw new AudioSourceException($"{what} only {have} s long: ask for duration_seconds {have} or less, or keep it " +
                    $"and continue it from section_start {have}.");
            return;
        }
        if (seconds < start - tolerance)
            throw new AudioSourceException($"{what} only {have} s long, so the section cannot start at " +
                $"{GenerateAudioTool.Seconds(start)} s: use section_start {have} or less.");
        if (request.SectionEnd < request.DurationSeconds - tolerance && seconds < request.DurationSeconds - tolerance)
            throw new AudioSourceException($"{what} only {have} s long, so it cannot fill the clip after the section: end " +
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
        using var stdout = new MemoryStream();
        var (exit, _, _) = await RunAsync(start, null, stdout, MaxFetcherOutputBytes, timeout.Token, cancellationToken,
            "The download took too long.");
        var output = System.Text.Encoding.UTF8.GetString(stdout.GetBuffer(), 0, (int)stdout.Length);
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

    // The newest `seconds` of the speaker's retained utterances, joined in order, as one WAV in memory.
    private async Task<byte[]> ReadSpeechAsync(RunWorker.RunClaim claim, string name, double seconds,
        Dictionary<string, object?> receipt, CancellationToken cancellationToken)
    {
        if (voice is null || !await ChannelOwners.IsEligibleAsync(_connectionString, claim.OwnerUserId, cancellationToken))
            throw new AudioSourceException("speech needs this conversation's Cloak voice channel.");
        var rooms = await ReadVoiceRoutesAsync(claim, cancellationToken);
        if (rooms.Count == 0) throw new AudioSourceException("speech needs this conversation's Cloak voice channel.");
        var speakers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        ChannelVoiceSpeechAudio? found = null;
        foreach (var room in rooms)
        {
            var audio = voice.ReadSpeechAudio(room.AccountId, room.StateNamespace, room.Target, room.Route, name);
            if (audio is null) continue;
            speakers.UnionWith(audio.Speakers);
            if (audio.Ambiguous)
                throw new AudioSourceException($"More than one person in the voice room is called {name}; their speech cannot be told apart.");
            if (audio.Pcm is not null)
            {
                if (found is not null)
                    throw new AudioSourceException($"More than one person in the voice rooms is called {name}; their speech cannot be told apart.");
                found = audio;
            }
        }
        if (found is null)
            throw new AudioSourceException(speakers.Count == 0
                ? "No one's speech is held right now: it is kept for 5 minutes, only while the speaker is in the voice room."
                : $"No recent speech from {name} is held. Speech is held for: {string.Join(", ", speakers)}.");
        var frame = 2 * found.Channels;
        var limit = (long)Math.Ceiling(seconds * found.SampleRate) * frame;
        var pieces = new List<byte[]>();
        long total = 0;
        for (var index = found.Pcm!.Count - 1; index >= 0 && total < limit; index--)
        {
            pieces.Add(found.Pcm[index]);
            total += found.Pcm[index].Length;
        }
        pieces.Reverse();
        var skip = Math.Max(0, total - limit);
        var length = total - skip;
        var wave = new byte[44 + length];
        WriteWaveHeader(wave, found.SampleRate, found.Channels, (uint)length);
        var at = 44;
        foreach (var piece in pieces)
        {
            var offset = (int)Math.Min(skip, piece.Length);
            skip -= offset;
            piece.AsSpan(offset).CopyTo(wave.AsSpan(at));
            at += piece.Length - offset;
        }
        receipt["speaker"] = found.Name;
        return wave;
    }

    // The canonical 44-byte header of a 16-bit PCM WAV.
    internal static void WriteWaveHeader(Span<byte> header, int sampleRate, int channels, uint dataLength)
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

    internal sealed record VoiceRoute(Guid AccountId, Guid StateNamespace, ChannelVoiceTarget Target, ChannelVoiceContextRoute Route);

    // The conversation's enabled Cloak voice bindings, each with the route its speech was captured for.
    private async Task<IReadOnlyList<VoiceRoute>> ReadVoiceRoutesAsync(RunWorker.RunClaim claim, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT a.id, a.state_namespace, b.native_scope_id, b.native_conversation_id, b.id, b.route_generation
            FROM channel_bindings b
            JOIN channel_accounts a ON a.id=b.account_id
            JOIN users owner_account ON owner_account.id=b.owner_user_id
              AND owner_account.role='Administrator' AND owner_account.state='active'
            WHERE b.owner_user_id=@owner AND b.conversation_id=@conversation AND b.channel_mode='voice'
              AND b.routing_mode='single' AND b.enabled AND b.native_available AND b.native_scope_id IS NOT NULL
              AND a.type='cloak' AND a.enabled AND a.authentication_state='authenticated'
            ORDER BY b.id LIMIT 64
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        var routes = new List<VoiceRoute>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            routes.Add(new(reader.GetGuid(0), reader.GetGuid(1), new(reader.GetString(2), reader.GetString(3)),
                new(reader.GetGuid(4), reader.GetInt64(5))));
        return routes;
    }

    /// <summary>
    /// Decodes the first <paramref name="seconds"/> of any audio (or video's first audio stream) ffmpeg reads, from the file
    /// <paramref name="input"/> or else from <paramref name="pipe"/> on its standard input, into a 44.1 kHz stereo 16-bit
    /// WAV in memory read from its standard output, and returns it with its length. Only the input's own protocol is
    /// allowed (file, or pipe), so a playlist or reference file cannot make ffmpeg open anything else.
    /// </summary>
    internal async Task<(ReadOnlyMemory<byte> Wave, double Seconds)> DecodeAsync(string? input, byte[]? pipe, double seconds,
        CancellationToken cancellationToken)
    {
        if ((input is null) == (pipe is null)) throw new ArgumentException("Decode reads either a file or its standard input.");
        var start = new ProcessStartInfo(FfmpegExecutable)
        {
            UseShellExecute = false,
            RedirectStandardInput = pipe is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-v", "error", "-protocol_whitelist", pipe is null ? "file" : "pipe", "-i",
            input ?? "pipe:0", "-map", "0:a:0", "-vn", "-sn", "-dn", "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-ac", Channels.ToString(CultureInfo.InvariantCulture), "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1" })
            start.ArgumentList.Add(argument);
        if (pipe is null) start.ArgumentList.Insert(2, "-nostdin");
        // The PCM, behind room for its header; one second over the cut is a bound ffmpeg never reaches.
        var bound = 44 + (long)Math.Ceiling(seconds * SampleRate) * 2 * Channels + BytesPerSecond;
        using var output = new MemoryStream(checked((int)bound));
        output.Write(new byte[44]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DecodeTimeout);
        var (exit, overflow, errors) = await RunAsync(start, pipe, output, (int)bound, timeout.Token, cancellationToken,
            "Decoding the source took too long.");
        if (exit != 0)
            throw new AudioSourceException("The source has no audio ffmpeg can read" +
                (errors.Length > 0 ? ": " + TextBounds.BoundDiagnostic(errors.Trim().Split('\n')[^1], 200) : "") + ".");
        var data = output.Length - 44;
        if (overflow || data % (2 * Channels) != 0)
            throw new InvalidOperationException("Harness could not decode the source: ffmpeg wrote unexpected PCM.");
        if (data == 0) throw new AudioSourceException("The source has no audio.");
        var wave = output.GetBuffer().AsMemory(0, (int)output.Length);
        WriteWaveHeader(wave.Span, SampleRate, Channels, (uint)data);
        return (wave, (double)data / BytesPerSecond);
    }

    // Runs a child to its end: exit code, its standard output copied into output up to maxOutput bytes (overflow says
    // whether it wrote more), and the tail of standard error; input, when given, is written to its standard input.
    // Cancellation or the deadline kills the process tree and waits for it.
    private static async Task<(int Exit, bool Overflow, string Errors)> RunAsync(ProcessStartInfo start, byte[]? input,
        Stream output, int maxOutput, CancellationToken deadline, CancellationToken cancellationToken, string timeoutMessage)
    {
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Harness could not start {Path.GetFileName(start.FileName)}.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException($"Harness could not start {Path.GetFileName(start.FileName)}: {exception.Message}", exception);
        }
        var writing = input is null ? Task.CompletedTask : WriteInputAsync(process.StandardInput.BaseStream, input, deadline);
        var reading = CopyBoundedAsync(process.StandardOutput.BaseStream, output, maxOutput);
        var errors = ReadTailAsync(process.StandardError, 4096);
        try
        {
            await process.WaitForExitAsync(deadline);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* It exited concurrently. */ }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(writing, reading, errors);
            cancellationToken.ThrowIfCancellationRequested();
            throw new AudioSourceException(timeoutMessage);
        }
        await writing;
        return (process.ExitCode, await reading, await errors);
    }

    // A child that stops reading (it failed, or needs no more) ends the write; its exit code tells what happened.
    private static async Task WriteInputAsync(Stream stdin, byte[] input, CancellationToken deadline)
    {
        try
        {
            await using (stdin) await stdin.WriteAsync(input, deadline);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<bool> CopyBoundedAsync(Stream source, Stream destination, int maximum)
    {
        var buffer = new byte[81_920];
        var overflow = false;
        while (await source.ReadAsync(buffer) is var read and > 0)
        {
            var keep = (int)Math.Min(read, Math.Max(0, maximum - destination.Length));
            if (keep < read) overflow = true;
            if (keep > 0) destination.Write(buffer, 0, keep);
        }
        return overflow;
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, int maximum)
    {
        var buffer = new char[4096];
        var text = new System.Text.StringBuilder();
        while (await reader.ReadAsync(buffer) is var read and > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > maximum) text.Remove(0, text.Length - maximum);
        }
        return text.ToString();
    }
}
