using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class ExecTool
{
    internal const string Name = "exec";
    internal const int MaxCommandLength = 16_384;
    internal const int MaxOutputBytes = 65_536;
    internal const int MaxErrorLength = 1_000;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(300);

    private const string SetsidPath = "/usr/bin/setsid";
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private static readonly TimeSpan ProcessGroupShutdownGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReaderShutdownGrace = TimeSpan.FromSeconds(2);

    internal static readonly object Definition = new
    {
        type = "function",
        function = new
        {
            name = Name,
            description = "Execute one shell command in this agent's persistent workspace.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    command = new
                    {
                        type = "string",
                        minLength = 1,
                        maxLength = MaxCommandLength,
                        description = "Nonblank command to execute through /bin/sh."
                    }
                },
                required = new[] { "command" },
                additionalProperties = false
            }
        }
    };

    internal static bool TryParseArguments(string argumentsJson, out string? command, out string? error)
    {
        command = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Exec arguments must be a JSON object.";
                return false;
            }

            var seenCommand = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name != "command")
                {
                    command = null;
                    error = $"Exec arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                    return false;
                }

                if (seenCommand)
                {
                    command = null;
                    error = "Exec arguments contain duplicate property 'command'.";
                    return false;
                }

                seenCommand = true;
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    command = null;
                    error = "Exec argument 'command' must be a string.";
                    return false;
                }

                command = property.Value.GetString();
            }

            if (!seenCommand || string.IsNullOrWhiteSpace(command))
            {
                command = null;
                error = "Exec argument 'command' is required and must be nonblank.";
                return false;
            }

            if (command.Length > MaxCommandLength)
            {
                command = null;
                error = $"Exec argument 'command' exceeded {MaxCommandLength} characters.";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = "Exec arguments were not valid JSON.";
            return false;
        }
    }

    internal static async Task<ExecResult> ExecuteAsync(
        string command,
        string workingDirectory,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var stdout = new BoundedUtf8Capture(MaxOutputBytes);
        var stderr = new BoundedUtf8Capture(MaxOutputBytes);
        if (!File.Exists(SetsidPath))
        {
            return Failure($"Required process-session helper '{SetsidPath}' was not found.");
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = SetsidPath,
                    WorkingDirectory = workingDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                },
                EnableRaisingEvents = true
            };
            process.StartInfo.ArgumentList.Add("/bin/sh");
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add(command);

            if (!process.Start())
            {
                return Failure("Process could not be started.");
            }

            var processGroupId = process.Id;
            process.StandardInput.Close();
            var stdoutTask = stdout.CopyFromAsync(process.StandardOutput.BaseStream);
            var stderrTask = stderr.CopyFromAsync(process.StandardError.BaseStream);
            using var timeoutSource = new CancellationTokenSource(timeout ?? Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

            try
            {
                await process.WaitForExitAsync(linked.Token);
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                     && !cancellationToken.IsCancellationRequested)
            {
                await TerminateProcessGroupAsync(processGroupId);
                await FinishReadersBestEffortAsync(process, stdoutTask, stderrTask);
                return new ExecResult(
                    "timed_out",
                    stdout.GetText(),
                    stderr.GetText(),
                    null,
                    null);
            }
            catch (OperationCanceledException)
            {
                await TerminateProcessGroupAsync(processGroupId);
                await FinishReadersBestEffortAsync(process, stdoutTask, stderrTask);
                throw;
            }

            var remaining = GetLiveProcessGroupMembers(processGroupId);
            if (remaining.Count > 0)
            {
                await TerminateProcessGroupAsync(processGroupId);
                return new ExecResult(
                    "execution_failed",
                    stdout.GetText(),
                    stderr.GetText(),
                    null,
                    Bound(
                        $"Command left background process(es) running in process group {processGroupId}; Harness terminated them.",
                        MaxErrorLength));
            }

            return new ExecResult(
                process.ExitCode == 0 ? "succeeded" : "failed",
                stdout.GetText(),
                stderr.GetText(),
                process.ExitCode,
                null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure($"Command execution failed: {exception.Message}");
        }
    }

    internal static object ToProviderPayload(ExecResult result) => new
    {
        status = result.Status,
        exit_code = result.ExitCode,
        stdout = result.Stdout,
        stderr = result.Stderr,
        error = result.Error
    };

    private static ExecResult Failure(string error) => new(
        "execution_failed",
        "",
        "",
        null,
        Bound(error, MaxErrorLength));

    private static async Task TerminateProcessGroupAsync(int processGroupId)
    {
        SignalProcessGroup(processGroupId, SigTerm);
        if (await WaitForProcessGroupExitAsync(processGroupId, ProcessGroupShutdownGrace))
        {
            return;
        }

        SignalProcessGroup(processGroupId, SigKill);
        await WaitForProcessGroupExitAsync(processGroupId, ProcessGroupShutdownGrace);
    }

    private static async Task<bool> WaitForProcessGroupExitAsync(int processGroupId, TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        if (GetLiveProcessGroupMembers(processGroupId).Count == 0)
        {
            return true;
        }

        while (Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25));
            if (GetLiveProcessGroupMembers(processGroupId).Count == 0)
            {
                return true;
            }
        }

        return GetLiveProcessGroupMembers(processGroupId).Count == 0;
    }

    private static async Task FinishReadersBestEffortAsync(Process process, Task stdoutTask, Task stderrTask)
    {
        var readers = Task.WhenAll(stdoutTask, stderrTask);
        if (await Task.WhenAny(readers, Task.Delay(ReaderShutdownGrace)) == readers)
        {
            await ObserveAsync(readers);
            return;
        }

        CloseRedirectedStreams(process);
        await Task.WhenAny(readers, Task.Delay(ReaderShutdownGrace));
        await ObserveAsync(readers);
    }

    private static void CloseRedirectedStreams(Process process)
    {
        try { process.StandardOutput.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        try { process.StandardError.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private static async Task ObserveAsync(Task task)
    {
        if (!task.IsCompleted)
        {
            return;
        }

        try { await task; }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
    }

    private static IReadOnlyList<int> GetLiveProcessGroupMembers(int processGroupId)
    {
        var members = new List<int>();
        foreach (var processDirectory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(processDirectory), out var pid))
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText(Path.Combine(processDirectory, "stat"));
                if (TryReadProcessGroup(stat, out var state, out var group) && group == processGroupId && state != 'Z')
                {
                    members.Add(pid);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                // Processes can exit while /proc is being scanned.
            }
        }

        return members;
    }

    private static bool TryReadProcessGroup(string stat, out char state, out int processGroupId)
    {
        state = '\0';
        processGroupId = 0;
        var endCommand = stat.LastIndexOf(") ", StringComparison.Ordinal);
        if (endCommand < 0 || endCommand + 2 >= stat.Length)
        {
            return false;
        }

        var fields = stat[(endCommand + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3 || fields[0].Length != 1 || !int.TryParse(fields[2], out processGroupId))
        {
            return false;
        }

        state = fields[0][0];
        return true;
    }

    private static void SignalProcessGroup(int processGroupId, int signal)
    {
        if (processGroupId <= 0)
        {
            return;
        }

        _ = kill(-processGroupId, signal);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private static string Bound(string value, int length) => value.Length <= length ? value : value[..length];

    internal sealed record ExecResult(
        string Status,
        string Stdout,
        string Stderr,
        int? ExitCode,
        string? Error);

    private sealed class BoundedUtf8Capture(int maxBytes)
    {
        private readonly MemoryStream _bytes = new(maxBytes);
        private bool _truncated;

        internal async Task CopyFromAsync(Stream source)
        {
            var buffer = new byte[8_192];
            while (true)
            {
                var read = await source.ReadAsync(buffer);
                if (read == 0)
                {
                    return;
                }

                var remaining = maxBytes - (int)_bytes.Length;
                if (remaining > 0)
                {
                    _bytes.Write(buffer, 0, Math.Min(remaining, read));
                }

                if (read > remaining)
                {
                    _truncated = true;
                }
            }
        }

        internal string GetText()
        {
            var bytes = _bytes.ToArray();
            var text = new UTF8Encoding(false, false).GetString(bytes);
            return _truncated ? text + "\n[output truncated]" : text;
        }
    }
}
