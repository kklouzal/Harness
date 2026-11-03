using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record HarnessVideoInput(string DataUrl);

internal static class VideoMediaReader
{
    internal const int MaxDurationSeconds = 120;

    internal static async Task<HarnessToolResult> ReadAsync(
        string path, byte[] bytes, string mediaType, CancellationToken token,
        bool supportsVideo = true, bool supportsAudio = false)
    {
        var temporary = Directory.CreateTempSubdirectory("harness-video-view-");
        Exception? failure = null;
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var snapshot = Path.Combine(temporary.FullName, "video");
            await File.WriteAllBytesAsync(snapshot, bytes, token);
            var metadata = await ProbeAsync(snapshot, mediaType == "video/mp4" ? "mov" : "matroska", token);
            token.ThrowIfCancellationRequested();
            HarnessAudioInput? audioInput = null;
            Exception? audioPreparationFailure = null;
            if (supportsAudio && metadata.AudioTracks > 0)
            {
                try
                {
                    if (metadata.AudioTracks != 1)
                        throw new IOException("Raw video audio inspection requires one chosen audio track; select the intended track into a separate PCM/float WAV explicitly.");
                    var wav = await ExtractAudioAsync(snapshot, mediaType == "video/mp4" ? "mov" : "matroska",
                        metadata.AudioSampleFormat, token);
                    audioInput = AudioMediaReader.Read(path, wav).Audio;
                }
                catch (IOException exception) when (supportsVideo && !token.IsCancellationRequested)
                {
                    // Audio preparation cannot suppress an otherwise valid
                    // visual snapshot. Processes have joined before extraction
                    // reports an IO failure; final snapshot cleanup still runs.
                    audioPreparationFailure = exception;
                }
            }
            if (!supportsVideo && audioInput is null)
                throw new InvalidOperationException("The current model cannot accept video, and this container has no supported audio to inspect.");
            var hash = SHA256.HashData(bytes);
            var receipt = JsonSerializer.Serialize(new
            {
                status = supportsVideo ? "native_video_input" : "raw_audio_input",
                model_video_input = supportsVideo,
                model_audio_input = audioInput is not null,
                audio_preparation = audioPreparationFailure is null ? null : new
                {
                    status = metadata.AudioTracks > 1 ? "ambiguous_audio_tracks" : "unavailable",
                    error_type = audioPreparationFailure.GetType().Name,
                    error = TextBounds.BoundDiagnostic(audioPreparationFailure.Message, 500),
                    remedy = "Inspect the retained video, or prepare the intended audio track as a bounded PCM/float WAV explicitly. No track was silently selected or mixed."
                },
                workspace_path = path,
                media_type = mediaType,
                width = metadata.Width,
                height = metadata.Height,
                duration_seconds = metadata.Duration,
                byte_length = bytes.Length,
                sha256 = Convert.ToHexString(hash).ToLowerInvariant(),
                audio = audioInput is not null
                    ? "Decoded WAV audio is supplied separately without resampling or channel mixing; no transcript substitutes for sound."
                    : audioPreparationFailure is not null ? "Audio preparation did not complete; see audio_preparation. This does not establish that the model lacks audio support."
                    : metadata.AudioTracks > 0 ? "Audio is present but the current model/provider cannot accept raw audio input." : "No audio track is present.",
                processing = "Original container bytes; provider/model video preprocessing controls frame sampling. Not a guarantee that every frame is seen.",
                retention = "Video bytes are supplied live and are not replayed to the model. A separate UI preview is saved with this tool call. Record observations now; call media_view again when needed. The workspace file may have changed."
            });
            return new(receipt, true, Video: supportsVideo ? new($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}") : null,
                Audio: audioInput, MediaPreview: new(bytes, mediaType, hash));
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try { temporary.Delete(true); }
            catch (Exception cleanupFailure) when (failure is not null)
            {
                // Preserve cancellation/the original failure if cleanup also fails.
                failure.Data["VideoSnapshotCleanupFailure"] = cleanupFailure;
            }
        }
    }

    internal sealed record Metadata(int Width, int Height, double Duration, int AudioTracks = 0, string? AudioSampleFormat = null, double? FrameRate = null);

    /// <summary>Probes a snapshot for compression: enforceLimits false reads what is over the model limits.</summary>
    internal static async Task<Metadata> ProbeBytesAsync(byte[] bytes, string mediaType, bool enforceLimits, CancellationToken token)
    {
        var temporary = Directory.CreateTempSubdirectory("harness-video-probe-");
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var snapshot = Path.Combine(temporary.FullName, "video");
            await File.WriteAllBytesAsync(snapshot, bytes, token);
            return await ProbeAsync(snapshot, mediaType == "video/mp4" ? "mov" : "matroska", token, enforceLimits);
        }
        finally
        {
            try { temporary.Delete(true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* A temporary directory; the OS owns it next. */ }
        }
    }

    internal static Metadata ParseMetadata(ReadOnlyMemory<byte> json, bool enforceLimits = true)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var streams = root.GetProperty("streams");
            // An attached picture (cover art) is a still image carried beside the video, not
            // video: it is neither chosen nor counted. Only a file of covers alone is refused.
            var visualStreams = streams.EnumerateArray().Where(stream => stream.TryGetProperty("width", out _)).ToArray();
            var videoStreams = visualStreams.Where(stream => !IsAttachedPicture(stream)).ToArray();
            if (videoStreams.Length == 0 && visualStreams.Length != 0)
                throw new IOException("An attached cover image is not a video stream.");
            if (videoStreams.Length != 1)
                throw new IOException("media_view requires exactly one video stream.");
            var audioStreams = streams.EnumerateArray().Where(stream => stream.TryGetProperty("codec_type", out var kind)
                && kind.GetString() == "audio").ToArray();
            var stream = videoStreams[0];
            var width = stream.GetProperty("width").GetInt32();
            var height = stream.GetProperty("height").GetInt32();
            if (width <= 0 || height <= 0 || enforceLimits && (width > 4096 || height > 4096 || (long)width * height > 8_000_000))
                throw new IOException("media_view requires dimensions at most 4096 per side and 8 megapixels.");
            if (stream.GetProperty("disposition").GetProperty("attached_pic").GetInt32() != 0)
                throw new IOException("An attached cover image is not a video stream.");
            if (!double.TryParse(root.GetProperty("format").GetProperty("duration").GetString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                || !double.IsFinite(duration) || duration <= 0 || enforceLimits && duration > MaxDurationSeconds)
                throw new IOException($"media_view requires a known positive duration of at most {MaxDurationSeconds} seconds. Prepare a shorter clip explicitly.");
            return new(width, height, duration, audioStreams.Length,
                audioStreams.Length == 1 && audioStreams[0].TryGetProperty("sample_fmt", out var sampleFormat) ? sampleFormat.GetString() : null,
                stream.TryGetProperty("avg_frame_rate", out var frameRate) ? ParseFrameRate(frameRate.GetString()) : null);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new IOException("Video container metadata is missing or malformed.", exception);
        }
    }

    private static double? ParseFrameRate(string? text)
    {
        var parts = text?.Split('/');
        return parts is [var top, var bottom]
            && double.TryParse(top, NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            && double.TryParse(bottom, NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            && denominator > 0 && numerator > 0 ? numerator / denominator : null;
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition)
        && disposition.TryGetProperty("attached_pic", out var attached)
        && attached.ValueKind == JsonValueKind.Number && attached.GetInt32() == 1;

    private static async Task<Metadata> ProbeAsync(string snapshot, string format, CancellationToken token, bool enforceLimits = true)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("ffprobe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // Force a self-contained demuxer, disable network protocols and external
        // MOV data references. No user path or argument enters executable syntax.
        foreach (var argument in new[] { "-v", "error", "-max_alloc", "33554432", "-protocol_whitelist", "file",
            "-f", format, "-threads", "1", "-probesize", MediaViewTool.MaxBytes.ToString(CultureInfo.InvariantCulture),
            "-analyzeduration", "5000000" }) start.ArgumentList.Add(argument);
        if (format == "mov")
            foreach (var argument in new[] { "-enable_drefs", "0", "-use_absolute_path", "0" }) start.ArgumentList.Add(argument);
        foreach (var argument in new[] { "-show_entries",
            "stream=codec_type,width,height,sample_fmt,avg_frame_rate:stream_disposition=attached_pic:format=duration", "-of", "json", snapshot }) start.ArgumentList.Add(argument);
        return ParseMetadata(await RunAsync(start, 16 * 1024, token), enforceLimits);
    }

    private static Task<byte[]> ExtractAudioAsync(string snapshot, string format, string? sampleFormat, CancellationToken token)
    {
        // Preserve the decoder's sample representation, rate and channels.
        // No lossy PCM conversion, implicit resampling or downmixing is selected.
        var codec = sampleFormat switch
        {
            "u8" or "u8p" => "pcm_u8",
            "s16" or "s16p" => "pcm_s16le",
            "s32" or "s32p" => "pcm_s32le",
            "flt" or "fltp" => "pcm_f32le",
            "dbl" or "dblp" => "pcm_f64le",
            _ => throw new IOException("This audio decoder sample format has no supported lossless WAV representation; prepare a supported WAV explicitly.")
        };
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-max_alloc", "33554432", "-protocol_whitelist", "file",
            "-f", format, "-threads", "1", "-probesize", MediaViewTool.MaxBytes.ToString(CultureInfo.InvariantCulture),
            "-analyzeduration", "5000000" }) start.ArgumentList.Add(argument);
        if (format == "mov")
            foreach (var argument in new[] { "-enable_drefs", "0", "-use_absolute_path", "0" }) start.ArgumentList.Add(argument);
        foreach (var argument in new[] { "-i", snapshot, "-map", "0:a:0", "-vn", "-c:a", codec, "-threads", "1", "-f", "wav", "pipe:1" })
            start.ArgumentList.Add(argument);
        return RunAsync(start, (int)MediaLimits.CeilingBytes, token);
    }

    private static async Task<byte[]> RunAsync(ProcessStartInfo start, int maximumOutputBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException("Could not start media preparation.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new IOException($"media_view requires {start.FileName} in the Harness server image.", exception);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        Exception? terminationFailure = null;
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Process exited concurrently. */ }
            catch (System.ComponentModel.Win32Exception exception)
            {
                // Never throw on the cancellation timer thread. Retry termination
                // of the direct child when process-tree enumeration is unavailable.
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { /* Process exited concurrently. */ }
                catch (System.ComponentModel.Win32Exception retry)
                { Interlocked.Exchange(ref terminationFailure, new IOException("Could not terminate video metadata inspection.", new AggregateException(exception, retry))); }
            }
        });
        // Always drain and join before deleting the private snapshot. Capture is
        // bounded even when malformed input produces excessive diagnostics.
        var output = ReadBoundedAsync(process.StandardOutput.BaseStream, maximumOutputBytes, deadline);
        var errors = ReadBoundedAsync(process.StandardError.BaseStream, 16 * 1024, deadline);
        await Task.WhenAll(output, errors, process.WaitForExitAsync(CancellationToken.None));
        if (Volatile.Read(ref terminationFailure) is { } terminationError) throw terminationError;
        token.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) throw new IOException("Media preparation exceeded its 10-second deadline.");
        if (process.ExitCode != 0) throw new IOException("Media preparation failed; the container or audio decoder may be malformed or unsupported.");
        return await output;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationTokenSource lifetime)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        var exceeded = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            if (output.Length + read <= maximum) output.Write(buffer, 0, read);
            else
            {
                exceeded = true;
                await lifetime.CancelAsync();
            }
        }
        if (exceeded) throw new IOException("Media decoding output exceeded its bounded safety limit.");
        return output.ToArray();
    }
}
