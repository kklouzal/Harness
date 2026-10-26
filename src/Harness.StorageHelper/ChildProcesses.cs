using System.Diagnostics;
using System.Text;

namespace Harness.StorageHelper;

/// <summary>
/// One child process: an absolute executable and its arguments (never a shell command line),
/// a deadline after which the whole process tree is killed, and optional extra environment.
/// </summary>
internal sealed record ChildProcessSpec(
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// <see cref="Exited"/> is false only when the child survived SIGKILL for the kill grace, which
/// happens when it is inside an uninterruptible kernel wait; <see cref="Lingering"/> then completes
/// when it finally exits, and callers must not start another child against the same mount.
/// </summary>
internal sealed record ChildProcessResult(
    int? ExitCode,
    bool TimedOut,
    bool Exited,
    string StandardOutput,
    string StandardError,
    long ElapsedMilliseconds,
    Task? Lingering = null)
{
    internal bool Succeeded => Exited && !TimedOut && ExitCode == 0;
}

internal interface IChildProcessRunner
{
    Task<ChildProcessResult> RunAsync(ChildProcessSpec spec, CancellationToken cancellationToken);
}

/// <summary>
/// Runs every mount, unmount and probe. Anything that touches a share runs here, in a separate,
/// killable process, so a stalled server can block a child but never a helper thread: NFS and
/// CIFS waits are TASK_KILLABLE, and SIGKILL ended a blocked statfs/umount in under 100 ms in the
/// stalled-share measurements (docs/remote-storage.md).
/// </summary>
internal sealed class BoundedChildProcessRunner(TimeSpan killGrace, int maximumOutputBytes = 16 * 1024) : IChildProcessRunner
{
    private static readonly UTF8Encoding Utf8 = new(false, false);

    public async Task<ChildProcessResult> RunAsync(ChildProcessSpec spec, CancellationToken cancellationToken)
    {
        if (spec.Arguments.Count == 0 || !Path.IsPathFullyQualified(spec.Arguments[0]))
            throw new ArgumentException("A child process needs an absolute executable path.", nameof(spec));
        var info = new ProcessStartInfo(spec.Arguments[0])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/"
        };
        foreach (var argument in spec.Arguments.Skip(1)) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        info.Environment["LC_ALL"] = "C";
        if (spec.Environment is not null)
            foreach (var (name, value) in spec.Environment) info.Environment[name] = value;

        var stopwatch = Stopwatch.StartNew();
        var process = Process.Start(info) ?? throw new InvalidOperationException($"{spec.Arguments[0]} did not start.");
        var disposeNow = true;
        try
        {
            process.StandardInput.Close();
            var output = ReadBoundedAsync(process.StandardOutput.BaseStream);
            var error = ReadBoundedAsync(process.StandardError.BaseStream);
            using var deadline = new CancellationTokenSource(spec.Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            var timedOut = false;
            try { await process.WaitForExitAsync(linked.Token); }
            catch (OperationCanceledException)
            {
                timedOut = deadline.IsCancellationRequested;
                Kill(process);
                if (!await ExitsWithinAsync(process, killGrace))
                {
                    // The child is in an uninterruptible wait. Keep its handle alive until it
                    // exits; the caller fences its mount instead of piling up more children.
                    disposeNow = false;
                    var lingering = process.WaitForExitAsync(CancellationToken.None)
                        .ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
                    return new(null, timedOut, false, "", "", stopwatch.ElapsedMilliseconds, lingering);
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            // A grandchild could hold the pipes open; output is diagnostics, so stop waiting.
            var streams = Task.WhenAll(output, error);
            await Task.WhenAny(streams, Task.Delay(killGrace, CancellationToken.None));
            return new(process.ExitCode, timedOut, true, Completed(output), Completed(error), stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (disposeNow) process.Dispose();
        }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // Already exited: nothing left to kill.
    }

    private static async Task<bool> ExitsWithinAsync(Process process, TimeSpan grace)
    {
        using var wait = new CancellationTokenSource(grace);
        try { await process.WaitForExitAsync(wait.Token); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private static string Completed(Task<string> read) => read.IsCompletedSuccessfully ? read.Result : "";

    private async Task<string> ReadBoundedAsync(Stream stream)
    {
        var buffer = new byte[maximumOutputBytes];
        var length = 0;
        var scratch = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(scratch)) > 0)
        {
            var copy = Math.Min(read, buffer.Length - length);
            Array.Copy(scratch, 0, buffer, length, copy);
            length += copy;
        }
        return Utf8.GetString(buffer, 0, length);
    }
}
