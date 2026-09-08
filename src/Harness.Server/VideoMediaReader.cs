using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record HarnessVideoInput(string DataUrl);

internal static class VideoMediaReader
{
    internal const int MaxDurationSeconds = 120;

    internal static async Task<HarnessToolResult> ReadAsync(
        string path, byte[] bytes, string mediaType, CancellationToken token)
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
            var hash = SHA256.HashData(bytes);
            var receipt = JsonSerializer.Serialize(new
            {
                status = "native_video_input",
                workspace_path = path,
                media_type = mediaType,
                width = metadata.Width,
                height = metadata.Height,
                duration_seconds = metadata.Duration,
                byte_length = bytes.Length,
                sha256 = Convert.ToHexString(hash).ToLowerInvariant(),
                audio = "Not interpreted by this visual input path.",
                processing = "Original container bytes; provider/model video preprocessing controls frame sampling. Not a guarantee that every frame is seen.",
                retention = "Video bytes are supplied live and are not replayed to the model. A separate UI preview is saved with this tool call. Record observations now; call media_view again when needed. The workspace file may have changed."
            });
            return new(receipt, true, Video: new($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}"),
                MediaPreview: new(bytes, mediaType, hash));
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try { temporary.Delete(true); }
            catch (Exception) when (failure is not null)
            {
                // Preserve cancellation/the original failure if cleanup also fails.
                failure.Data["VideoSnapshotCleanupFailed"] = true;
            }
        }
    }

    internal sealed record Metadata(int Width, int Height, double Duration);

    internal static Metadata ParseMetadata(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var streams = root.GetProperty("streams");
            if (streams.GetArrayLength() != 1)
                throw new IOException("media_view requires exactly one video stream.");
            var stream = streams[0];
            var width = stream.GetProperty("width").GetInt32();
            var height = stream.GetProperty("height").GetInt32();
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || (long)width * height > 8_000_000)
                throw new IOException("media_view requires dimensions at most 4096 per side and 8 megapixels.");
            if (stream.GetProperty("disposition").GetProperty("attached_pic").GetInt32() != 0)
                throw new IOException("An attached cover image is not a video stream.");
            if (!double.TryParse(root.GetProperty("format").GetProperty("duration").GetString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                || !double.IsFinite(duration) || duration <= 0 || duration > MaxDurationSeconds)
                throw new IOException($"media_view requires a known positive duration of at most {MaxDurationSeconds} seconds. Prepare a shorter clip explicitly.");
            return new(width, height, duration);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new IOException("Video container metadata is missing or malformed.", exception);
        }
    }

    private static async Task<Metadata> ProbeAsync(string snapshot, string format, CancellationToken token)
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
        foreach (var argument in new[] { "-select_streams", "v", "-show_entries",
            "stream=width,height:stream_disposition=attached_pic:format=duration", "-of", "json", snapshot }) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException("Could not start video metadata inspection.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new IOException("media_view requires ffprobe in the Harness server image.", exception);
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
        var output = ReadBoundedAsync(process.StandardOutput.BaseStream);
        var errors = ReadBoundedAsync(process.StandardError.BaseStream);
        await Task.WhenAll(output, errors, process.WaitForExitAsync(CancellationToken.None));
        if (Volatile.Read(ref terminationFailure) is { } terminationError) throw terminationError;
        token.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) throw new IOException("Video metadata inspection exceeded its 10-second deadline.");
        if (process.ExitCode != 0) throw new IOException("Video metadata inspection failed; the container may be malformed or unsupported.");
        return ParseMetadata(await output);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream)
    {
        const int maximum = 16 * 1024;
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        var exceeded = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            if (output.Length + read <= maximum) output.Write(buffer, 0, read);
            else exceeded = true;
        }
        if (exceeded) throw new IOException("Video metadata inspection output exceeded its safety limit.");
        return output.ToArray();
    }
}
