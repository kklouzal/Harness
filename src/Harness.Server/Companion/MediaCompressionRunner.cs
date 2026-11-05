using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>
/// The sidecar side of compression (specification 16.3). It takes numbers and enumerated names only, and
/// builds the ffmpeg argv here, so a job can never name a path. The launcher's media root confines the
/// process to one job directory, with no network and bounded memory.
/// </summary>
internal static class MediaCompressionRunner
{
    internal const string MediaArgument = "--media-scratch";
    private const string FfmpegPath = "/usr/bin/ffmpeg";
    private const int MaximumStderrBytes = 4 * 1024;
    private const int Threads = 2;
    private static readonly SemaphoreSlim OneJob = new(1, 1);

    internal static bool IsRunning => OneJob.CurrentCount == 0;

    internal static async Task<MediaCompressionOutcome> RunAsync(string workspaceRoot, MediaCompressionAttempt attempt, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(workspaceRoot, MediaStorage.RootDirectory, MediaStorage.JobsDirectory, attempt.JobId.ToString("D"));
        var arguments = Arguments(attempt);
        var launcher = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        if (!string.Equals(launcher, ExecSandbox.TrustedLauncherPath, StringComparison.Ordinal) || !File.Exists(ExecSandbox.TrustedLauncherPath))
            return new(false, "The compression sandbox is unavailable.");
        if (!Directory.Exists(directory)) throw new ArgumentException("The media job directory does not exist.");
        await OneJob.WaitAsync(cancellationToken);
        try
        {
            var start = new ProcessStartInfo(ExecSandbox.TrustedLauncherPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                WorkingDirectory = directory
            };
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            foreach (var argument in new[] { ExecSandbox.IdentityArgument, Guid.NewGuid().ToString("N"), ExecSandboxPolicy.NoNetworkArgument, MediaArgument, "--exec", directory, FfmpegPath })
                start.ArgumentList.Add(argument);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) return new(false, "The compression job could not start.");
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(attempt.TimeoutSeconds));
            var stderr = ReadBoundedAsync(process.StandardError.BaseStream);
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                await StopAsync(process);
                await Task.WhenAll(stderr, stdout);
                if (cancellationToken.IsCancellationRequested) throw;
                return new(false, "The compression attempt reached its deadline.");
            }
            await Task.WhenAll(stderr, stdout);
            return process.ExitCode == 0
                ? new(true, null)
                : new(false, $"ffmpeg exited {process.ExitCode}: {TextBounds.BoundDiagnostic((await stderr).ReplaceLineEndings(" "), 300)}");
        }
        finally { OneJob.Release(); }
    }

    private static async Task<string> ReadBoundedAsync(Stream stream)
    {
        var buffer = new byte[MaximumStderrBytes];
        var total = 0;
        var discard = new byte[4096];
        while (true)
        {
            // Keep draining past the bound, or a chatty decoder would block on its pipe.
            var read = total < buffer.Length
                ? await stream.ReadAsync(buffer.AsMemory(total))
                : await stream.ReadAsync(discard);
            if (read == 0) break;
            if (total < buffer.Length) total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    // The launcher's supervisor takes the whole session down on SIGTERM; a stuck one is killed.
    private static async Task StopAsync(Process process)
    {
        try
        {
            if (kill(process.Id, 15) != 0 && Marshal.GetLastPInvokeError() != 3) process.Kill(entireProcessTree: true);
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(CompanionProtocol.CancelGraceSeconds));
            try { await process.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch (InvalidOperationException)
        {
            // It already exited.
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);

    internal const int MaximumFramesPerSecond = 240;
    internal const int MaximumSampleRate = 384_000;

    /// <summary>Validated argv. Everything variable is a bounded number or a value from a fixed set.</summary>
    internal static IReadOnlyList<string> Arguments(MediaCompressionAttempt attempt)
    {
        if (attempt.JobId == Guid.Empty) throw new ArgumentException("A media job needs an ID.");
        if (attempt.TimeoutSeconds is < 1 or > 120) throw new ArgumentException("A media job's timeout is out of range.");
        if (attempt.SourceFormat is not ("png_pipe" or "jpeg_pipe" or "webp_pipe" or "mov" or "matroska" or "wav"))
            throw new ArgumentException("A media job's source format is not supported.");
        var output = attempt.OutputName;
        if (output is not ("output.jpg" or "output.webp" or "output.mp4" or "output.wav"))
            throw new ArgumentException("A media job's output name is not supported.");
        // -protocol_whitelist file, as VideoMediaReader uses, and no external references in MOV.
        var argv = new List<string> { "-nostdin", "-v", "error", "-y", "-max_alloc", Int(512L * 1024 * 1024), "-protocol_whitelist", "file", "-f", attempt.SourceFormat };
        if (attempt.SourceFormat == "mov") argv.AddRange(["-enable_drefs", "0", "-use_absolute_path", "0"]);
        argv.AddRange(["-threads", Int(Threads), "-i", MediaStorage.InputFile, "-map_metadata", "-1", "-threads", Int(Threads)]);
        switch (attempt.Kind)
        {
            case "image":
                RequireDimensions(attempt, 16_384);
                if (attempt.Quality is not (>= 1 and <= 100)) throw new ArgumentException("An image job's quality is out of range.");
                argv.AddRange(["-frames:v", "1", "-vf", $"scale={Int(attempt.Width!.Value)}:{Int(attempt.Height!.Value)}:flags=lanczos"]);
                if (output == "output.jpg")
                    argv.AddRange(["-c:v", "mjpeg", "-q:v", Int(Math.Clamp(31 - attempt.Quality.Value * 29 / 100, 2, 31)), "-f", "image2"]);
                else
                    argv.AddRange(["-c:v", "libwebp", "-quality", Int(attempt.Quality.Value), "-f", "webp"]);
                break;
            case "video":
                RequireDimensions(attempt, 8_192);
                if (attempt.VideoBitsPerSecond is not (>= 1_000 and <= 1_000_000_000)) throw new ArgumentException("A video job's bitrate is out of range.");
                if (attempt.FramesPerSecond is not (>= 1 and <= MaximumFramesPerSecond)) throw new ArgumentException("A video job's frame rate is out of range.");
                var bits = attempt.VideoBitsPerSecond.Value;
                argv.AddRange(["-map", "0:v:0", "-vf", $"scale={Int(attempt.Width!.Value)}:{Int(attempt.Height!.Value)}:flags=bicubic,fps={Int(attempt.FramesPerSecond.Value)}",
                    "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-b:v", Int(bits), "-maxrate", Int(bits), "-bufsize", Int(bits * 2)]);
                if (attempt.HasAudio) argv.AddRange(["-map", "0:a:0", "-c:a", "aac", "-b:a", "64000", "-ac", "1"]);
                argv.AddRange(["-movflags", "+faststart", "-f", "mp4"]);
                break;
            case "wav":
                if (attempt.SampleRate is not (>= 1_000 and <= MaximumSampleRate)) throw new ArgumentException("A WAV job's sample rate is out of range.");
                argv.AddRange(["-map", "0:a:0", "-vn"]);
                if (attempt.Mono) argv.AddRange(["-ac", "1"]);
                argv.AddRange(["-ar", Int(attempt.SampleRate.Value), "-c:a", "pcm_s16le", "-f", "wav"]);
                break;
            default:
                throw new ArgumentException("A media job's kind is not supported.");
        }
        argv.Add(output);
        return argv;
    }

    private static void RequireDimensions(MediaCompressionAttempt attempt, int maximum)
    {
        if (attempt.Width is not { } width || attempt.Height is not { } height || width < 1 || height < 1 || width > maximum || height > maximum)
            throw new ArgumentException("A media job's dimensions are out of range.");
    }
}
