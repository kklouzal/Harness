using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ExecTool
{
    internal const string Name = "exec";
    internal const int MaxCommandLength = 16_384;
    internal const int MaxOutputBytes = 65_536;
    // Room for the omission marker, which names the file with the full output, and some text around it.
    internal const int MinOutputBytes = 1_024;
    internal const int MaxErrorLength = 1_000;
    internal const string DefaultLocale = "en_US.UTF-8";
    internal const string DefaultTimeZone = "America/Phoenix";
    internal const string LocaleEnvironmentVariable = "HARNESS_EXEC_LOCALE";
    internal const string TimeZoneEnvironmentVariable = "HARNESS_EXEC_TIME_ZONE";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(
        RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds);

    private const string BashPath = "/bin/bash";
    private const string BashInvocation = "/bin/bash --noprofile --norc -c";
    internal const string SystemPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private const string HomeDirectory = ".home";
    private const string OutputRoot = ".harness/exec-output";
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int SigStop = 19;
    private const int NoSuchProcessErrno = 3;
    private static readonly TimeSpan ProcessGroupShutdownGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReaderShutdownGrace = TimeSpan.FromSeconds(2);

    private static readonly string[] Properties =
        ["command", BackgroundStart.Background, BackgroundStart.Yield, "parallel", "steer_on_complete", "timeout_seconds", "max_output_bytes", OutputTokens.Property];

    // Another tool's name for the same limit (file_read), and the shorter name that models know from their own requests.
    internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["max_bytes"] = "max_output_bytes", ["max_tokens"] = OutputTokens.Property };

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Run builds/tests/installs or CLI/network in fresh workspace-root Bash. On PATH: esbuild, ffmpeg, ImageMagick, " +
        "Inkscape, blender -b (no GPU: render with Cycles); python3 has Pillow, OpenCV. " +
        "HOME=.home (git-ignored); cwd/vars reset; umask 002. Use $TMPDIR; /tmp is shared volatile 1 GiB tmpfs. " +
        "Limits: /sys/fs/cgroup/{cpu.max,memory.max}. Foreground processes left running (cmd &, nohup) are " +
        "killed and fail the call; run servers with background.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                command = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxCommandLength,
                    description = "set -e -o pipefail; check preconditions; assert final artifacts. Failures exit nonzero; changes persist. Stubs/booleans not full proof."
                },
                background = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Tracked job for servers/watchers/long work; returns job_id for exec_status/exec_cancel. Keep the server in this command's foreground (no &): exit stops children; restart interrupts."
                },
                yield = BackgroundStart.YieldSchema,
                parallel = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Independent foreground siblings concurrently; files/dependencies uncoordinated."
                },
                steer_on_complete = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Background: request native steering, else next safe boundary/follow-up."
                },
                // Keep the top-level type with the union: XML-parameter tool parsers
                // (Qwen format in TensorFold) type the parameter text from it alone.
                timeout_seconds = new
                {
                    type = "integer",
                    anyOf = new object[]
                    {
                        new { type = "integer", @const = -1 },
                        new
                        {
                            type = "integer",
                            minimum = RuntimeSettingsDefaults.MinimumExecTimeoutSeconds,
                            maximum = RuntimeSettingsDefaults.MaximumBackgroundExecTimeoutSeconds
                        }
                    },
                    description = "JSON integer, not string. Foreground 1..86400s; background 1..604800s or -1 (unlimited)."
                },
                max_output_bytes = new
                {
                    type = "integer",
                    minimum = MinOutputBytes,
                    maximum = MaxOutputBytes,
                    description = "Foreground: return at most this much of stdout and of stderr, start and end; the full output is saved to a file."
                },
                max_output_tokens = OutputTokens.Schema(MinOutputBytes, MaxOutputBytes)
            },
            required = new[] { "command" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static bool TryParseArguments(
        string argumentsJson,
        out string? command,
        out bool background,
        out bool parallel,
        out bool steerOnComplete,
        out int? timeoutSeconds,
        out int? maxOutputBytes,
        out bool yields,
        out string? error)
    {
        command = null;
        background = yields = false;
        parallel = false;
        steerOnComplete = false;
        timeoutSeconds = null;
        maxOutputBytes = null;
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
            var seenBackground = false;
            var seenYield = false;
            var seenParallel = false;
            var seenSteerOnComplete = false;
            var seenTimeout = false;
            int? outputBytes = null, outputTokenBytes = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is BackgroundStart.Background or BackgroundStart.Yield or "parallel" or "steer_on_complete")
                {
                    var duplicate = property.Name switch
                    {
                        BackgroundStart.Background => seenBackground,
                        BackgroundStart.Yield => seenYield,
                        "parallel" => seenParallel,
                        _ => seenSteerOnComplete
                    };
                    if (duplicate)
                    {
                        command = null;
                        error = $"Exec arguments contain duplicate property '{property.Name}'.";
                        return false;
                    }
                    if (property.Name == BackgroundStart.Background) seenBackground = true;
                    else if (property.Name == BackgroundStart.Yield) seenYield = true;
                    else if (property.Name == "parallel") seenParallel = true;
                    else seenSteerOnComplete = true;
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        command = null;
                        error = $"Exec argument '{property.Name}' must be a boolean.";
                        return false;
                    }
                    if (property.Name == BackgroundStart.Background) background = property.Value.GetBoolean();
                    else if (property.Name == BackgroundStart.Yield) yields = property.Value.GetBoolean();
                    else if (property.Name == "parallel") parallel = property.Value.GetBoolean();
                    else steerOnComplete = property.Value.GetBoolean();
                    continue;
                }

                if (property.Name == "timeout_seconds")
                {
                    if (seenTimeout)
                    {
                        command = null;
                        error = "Exec arguments contain duplicate property 'timeout_seconds'.";
                        return false;
                    }
                    seenTimeout = true;
                    if (property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out var value))
                    {
                        command = null;
                        error = "Exec argument 'timeout_seconds' must be a JSON integer (for example 60, not \"60\"); -1 is allowed only for background work. Use the advertised range or omit the optional field.";
                        return false;
                    }
                    timeoutSeconds = value;
                    continue;
                }

                if (property.Name is "max_output_bytes" or OutputTokens.Property)
                {
                    var inTokens = property.Name == OutputTokens.Property;
                    var bytes = 0;
                    if ((inTokens ? outputTokenBytes : outputBytes) is not null)
                        error = $"Exec arguments contain duplicate property '{property.Name}'.";
                    else if (inTokens)
                        error = OutputTokens.TryRead(property.Value, MinOutputBytes, MaxOutputBytes, out bytes) ? null
                            : OutputTokens.RangeError($"Exec argument '{OutputTokens.Property}'", MinOutputBytes, MaxOutputBytes);
                    else if (property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out bytes) || bytes is < MinOutputBytes or > MaxOutputBytes)
                        error = $"Exec argument 'max_output_bytes' must be a whole number from {MinOutputBytes} to {MaxOutputBytes}.";
                    if (error is not null)
                    {
                        command = null;
                        return false;
                    }
                    if (inTokens) outputTokenBytes = bytes;
                    else outputBytes = bytes;
                    continue;
                }

                if (property.Name != "command")
                {
                    command = null;
                    error = FileTools.UnsupportedPropertyError("Exec", property.Name, Properties);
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

            if (!TextBounds.IsPersistable(command))
            {
                command = null;
                error = "Exec argument 'command' must contain valid text without NUL.";
                return false;
            }

            if (command.Length > MaxCommandLength)
            {
                command = null;
                error = $"Exec argument 'command' exceeded {MaxCommandLength} characters. Write the commands to a workspace script with file_create and run it (for example 'bash scripts/task.sh').";
                return false;
            }

            if (yields && seenBackground && !background)
            {
                command = null;
                error = $"Exec argument {BackgroundStart.YieldNeedsBackground}";
                return false;
            }
            background |= yields;
            if (yields && timeoutSeconds == -1)
            {
                command = null;
                error = "Exec argument 'yield' waits for the command to end, and one with 'timeout_seconds' -1 need not. Give it a limit, or omit 'yield'.";
                return false;
            }

            if (timeoutSeconds == -1 && !background)
            {
                command = null;
                error = "Exec argument 'timeout_seconds' may be -1 only when 'background' is true.";
                return false;
            }

            if (steerOnComplete && !background)
            {
                command = null;
                error = "Exec argument 'steer_on_complete' is valid only when 'background' is true.";
                return false;
            }

            // Both given: the smaller one.
            maxOutputBytes = outputBytes < outputTokenBytes ? outputBytes : outputTokenBytes ?? outputBytes;
            if (maxOutputBytes is not null && background)
            {
                command = null;
                maxOutputBytes = null;
                error = $"Exec argument '{(outputBytes is null ? OutputTokens.Property : "max_output_bytes")}' is for foreground commands. A background job's output is read with exec_status, whose tail_bytes or max_output_tokens bounds it.";
                return false;
            }

            if (timeoutSeconds is int positiveTimeout && positiveTimeout != -1)
            {
                var valid = background
                    ? RuntimeSettingsDefaults.IsValidBackgroundExecTimeoutSeconds(positiveTimeout)
                    : RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(positiveTimeout);
                if (!valid)
                {
                    command = null;
                    error = background
                        ? "Exec argument 'timeout_seconds' must be -1 or from 1 to 604800 for background execution."
                        : "Exec argument 'timeout_seconds' must be from 1 to 86400 for foreground execution.";
                    return false;
                }
            }

            return true;
        }
        catch (JsonException exception)
        {
            error = $"Exec arguments were not valid JSON ({FileTools.JsonFailureReason(exception)}). Send one " +
                    "JSON object such as {\"command\":\"ls -la\"}; inside the command string escape quotes, " +
                    "backslashes and newlines (\\\", \\\\, \\n).";
            return false;
        }
        catch (InvalidOperationException)
        {
            command = null;
            background = yields = parallel = steerOnComplete = false;
            timeoutSeconds = maxOutputBytes = null;
            error = "Exec arguments must contain valid Unicode.";
            return false;
        }
    }

    internal static bool TryParseArguments(
        string argumentsJson,
        out string? command,
        out bool background,
        out bool parallel,
        out bool steerOnComplete,
        out int? timeoutSeconds,
        out string? error) =>
        TryParseArguments(
            argumentsJson, out command, out background, out parallel,
            out steerOnComplete, out timeoutSeconds, out _, out _, out error);

    internal static bool TryParseArguments(
        string argumentsJson,
        out string? command,
        out bool background,
        out bool parallel,
        out int? timeoutSeconds,
        out string? error) =>
        TryParseArguments(
            argumentsJson, out command, out background, out parallel,
            out _, out timeoutSeconds, out error);

    internal static bool TryParseArguments(
        string argumentsJson,
        out string? command,
        out bool background,
        out bool parallel,
        out string? error) =>
        TryParseArguments(
            argumentsJson, out command, out background, out parallel,
            out _, out _, out error);

    internal static bool TryParseArguments(
        string argumentsJson,
        out string? command,
        out bool background,
        out string? error) =>
        TryParseArguments(
            argumentsJson, out command, out background, out _, out _, out _, out error);

    internal static bool TryParseArguments(string argumentsJson, out string? command, out string? error) =>
        TryParseArguments(argumentsJson, out command, out _, out _, out _, out _, out error);

    internal static async Task<ExecResult> ExecuteAsync(
        string command,
        string workingDirectory,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Guid? executionId = null,
        bool useTrustedLauncher = false,
        FileProcessOwner? processOwner = null,
        ExecSandboxPolicy? policy = null,
        int maximumOutputBytes = MaxOutputBytes,
        MovableExecution? movable = null)
    {
        using var unmoved = movable is null ? new MovableExecution() : null;
        var execution = movable ?? unmoved!;
        var outputDirectory = $"{OutputRoot}/{(executionId ?? Guid.NewGuid()):N}";
        using var stdout = new BoundedUtf8Capture(
            maximumOutputBytes, workingDirectory, outputDirectory, "stdout.log");
        using var stderr = new BoundedUtf8Capture(
            maximumOutputBytes, workingDirectory, outputDirectory, "stderr.log");
        if (!File.Exists(BashPath))
        {
            return Failure($"Required shell '{BashPath}' was not found.");
        }

        ExecEnvironment? environment = null;
        try
        {
            using var localProcess = processOwner is null ? new Process
            {
                EnableRaisingEvents = true
            } : null;
            var process = localProcess ?? new Process { EnableRaisingEvents = true };
            var proofPath = processOwner?.Prepare(process, useTrustedLauncher);
            process.StartInfo = ExecSandbox.BuildStartInfo(workingDirectory, command, useTrustedLauncher, proofPath, policy);
            environment = ApplyEnvironment(process.StartInfo, workingDirectory, policy);
            using var readerShutdown = new CancellationTokenSource();
            execution.Begin(timeout ?? Timeout, stdout, stderr);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                execution.DeadlineToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (!(processOwner?.Start() ?? process.Start()))
            {
                return Failure("Process could not be started.", environment);
            }

            var processGroupId = process.Id;
            var stdoutTask = Task.CompletedTask;
            var stderrTask = Task.CompletedTask;

            try
            {
                process.StandardInput.Close();
                stdoutTask = stdout.CopyFromAsync(
                    process.StandardOutput.BaseStream, readerShutdown.Token);
                stderrTask = stderr.CopyFromAsync(
                    process.StandardError.BaseStream, readerShutdown.Token);
                await process.WaitForExitAsync(linked.Token);
                if (useTrustedLauncher && processOwner is not null && !processOwner.ConfirmSettlement())
                {
                    // A dead native supervisor cannot subsequently write proof.
                    // Its detached child may still hold the output pipes open;
                    // do not wait until the whole command timeout to contain it.
                    await FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
                    return await ResultAsync("execution_failed", null,
                        "Trusted supervisor exited without protected process-settlement proof. Owned children remain unconfirmed; controlled isolated-runtime recovery is required. No command was replayed.",
                        execution, stdout, stderr, environment, processOwner);
                }
                if (await TerminateRemainingProcessGroupAsync(processGroupId, useTrustedLauncher))
                {
                    await FinishReadersBestEffortAsync(
                        process, readerShutdown, stdoutTask, stderrTask);
                    return await ResultAsync(
                        "execution_failed", null,
                        Bound(
                            $"Command left background process(es) running in process group {processGroupId}; " +
                            "Harness terminated them. A foreground exec must not leave processes behind " +
                            "(for example `server &` or nohup): stop them before the command exits (kill $!), " +
                            "or run servers and other long-lived work with background: true, keeping the " +
                            "process in the foreground of that command.",
                            MaxErrorLength),
                        execution, stdout, stderr, environment, processOwner);
                }
                await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (execution.TimedOut
                                                     && !cancellationToken.IsCancellationRequested)
            {
                await TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
                await FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                return await ResultAsync(
                    "timed_out", null,
                    execution.Moved ? BackgroundTimeoutMessage(execution.Limit) : ForegroundTimeoutMessage(execution.Limit),
                    execution, stdout, stderr, environment, processOwner);
            }
            catch (OperationCanceledException)
            {
                await TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
                await FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                throw;
            }
            catch
            {
                await TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
                await FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                throw;
            }

            return await ResultAsync(
                process.ExitCode == 0 ? "succeeded" : "failed",
                process.ExitCode,
                null,
                execution, stdout, stderr, environment, processOwner);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failure($"Command execution failed: {exception.Message}", environment);
        }
    }

    internal static string WithConversationBrowserSession(string command, Guid conversationId)
    {
        if (conversationId == Guid.Empty)
            throw new ArgumentException("Conversation ID is required.", nameof(conversationId));
        if (string.IsNullOrWhiteSpace(command) || !TextBounds.IsPersistable(command)
            || command.Length > MaxCommandLength)
            throw new ArgumentException(
                $"Command must be nonblank and at most {MaxCommandLength} characters.",
                nameof(command));

        return $"export PLAYWRIGHT_CLI_SESSION=conversation-{conversationId:N}\n{command}";
    }

    internal static bool IsValidRuntimeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || !TextBounds.IsPersistable(command)) return false;
        if (command.Length <= MaxCommandLength) return true;

        const string prefix = "export PLAYWRIGHT_CLI_SESSION=conversation-";
        const int idLength = 32;
        var separator = prefix.Length + idLength;
        if (command.Length > separator + 1 + MaxCommandLength
            || !command.StartsWith(prefix, StringComparison.Ordinal)
            || command.Length <= separator
            || command[separator] != '\n'
            || !Guid.TryParseExact(command.AsSpan(prefix.Length, idLength), "N", out var conversationId)
            || conversationId == Guid.Empty)
            return false;
        return !string.IsNullOrWhiteSpace(command[(separator + 1)..]);
    }

    // Command output is model input, not HTML: keep <, >, &, quotes and non-ASCII literal.
    internal static string ProviderContent(ExecResult result) => ToProviderPayload(result).ToJsonString(ModelInputJson.Options);

    // Every result is model input the conversation keeps, so it carries what this command produced and nothing that is
    // the same for every command: counts and spill fields only for a stream that was cut or spilled, the settlement flag
    // only when settlement is unconfirmed, and the shell environment only when the command could not be run
    // (execution_failed, or exit 126/127: not executable, not found), where PATH and HOME explain the failure.
    internal static JsonObject ToProviderPayload(ExecResult result)
    {
        var payload = new JsonObject { ["status"] = result.Status };
        if (!result.ProcessSettlementConfirmed) payload["process_settlement_confirmed"] = false;
        if (result.ExitCode is { } exitCode) payload["exit_code"] = exitCode;
        payload["stdout"] = result.Stdout;
        payload["stderr"] = result.Stderr;
        AddStream(payload, "stdout", result.StdoutByteCount, result.StdoutTruncated, result.StdoutSpilled, result.StdoutSpillPath,
            result.StdoutSpillError);
        AddStream(payload, "stderr", result.StderrByteCount, result.StderrTruncated, result.StderrSpilled, result.StderrSpillPath,
            result.StderrSpillError);
        if (result.Environment is { } environment && (result.Status == "execution_failed" || result.ExitCode is 126 or 127))
        {
            payload["environment"] = new JsonObject
            {
                ["shell"] = environment.Shell,
                ["path"] = environment.Path,
                ["home"] = environment.Home,
                ["lang"] = environment.Lang,
                ["lc_all"] = environment.LcAll,
                ["tz"] = environment.TimeZone,
                ["debian_frontend"] = environment.DebianFrontend,
                ["tmpdir"] = environment.Tmpdir,
                ["tmux_tmpdir"] = environment.TmuxTmpdir
            };
            payload["execution"] = new JsonObject
            {
                ["shell"] = BashInvocation,
                ["initial_cwd"] = Path.GetDirectoryName(environment.Home),
                ["umask"] = "002",
                ["sourced_files"] = false
            };
        }
        if (result.Error is not null) payload["error"] = result.Error;
        return payload;

        static void AddStream(JsonObject payload, string stream, long bytes, bool truncated, bool spilled, string? spillPath, string? spillError)
        {
            if (!truncated && !spilled && spillError is null) return;
            payload[stream + "_bytes"] = bytes;
            payload[stream + "_truncated"] = truncated;
            payload[stream + "_spilled"] = spilled;
            if (spillPath is not null) payload[stream + "_spill_path"] = spillPath;
            if (spillError is not null) payload[stream + "_spill_error"] = spillError;
        }
    }

    // HOME/TMPDIR/.tools/bin are always inside the execution root (agent
    // workspace or worktree, D1.4); a policy root adds its own variables
    // (per-project dependency caches, D1.3).
    internal static ExecEnvironment ApplyEnvironment(
        ProcessStartInfo startInfo,
        string workingDirectory,
        ExecSandboxPolicy? policy = null)
    {
        var toolsBin = Path.Combine(workingDirectory, ".tools", "bin");
        var home = EnsureExecutionDirectories(workingDirectory);
        var temporary = Path.Combine(workingDirectory, ".tmp");
        var locale = ConfiguredLocale();
        var timeZone = ConfiguredTimeZone();
        var toolchain = LanguagePackToolchainEnvironment.ForExecution();
        var environment = new ExecEnvironment(
            BashPath,
            LanguagePackToolchainEnvironment.WithToolchainPath(toolsBin, SystemPath, toolchain.Path),
            home,
            locale,
            locale,
            timeZone,
            "noninteractive",
            temporary,
            temporary);
        startInfo.Environment.Clear();
        startInfo.Environment["SHELL"] = environment.Shell;
        startInfo.Environment["PATH"] = environment.Path;
        startInfo.Environment["HOME"] = environment.Home;
        startInfo.Environment["LANG"] = environment.Lang;
        startInfo.Environment["LC_ALL"] = environment.LcAll;
        startInfo.Environment["TZ"] = environment.TimeZone;
        startInfo.Environment["DEBIAN_FRONTEND"] = environment.DebianFrontend;
        startInfo.Environment["TMPDIR"] = environment.Tmpdir;
        startInfo.Environment["TMUX_TMPDIR"] = environment.TmuxTmpdir;
        // Installed language packs' toolchains (for example the .NET SDK; docs/language-packs.md),
        // then the root policy's variables (per-project dependency caches).
        foreach (var (name, value) in toolchain.Variables)
            startInfo.Environment[name] = value;
        foreach (var (name, value) in policy?.Environment ?? [])
            startInfo.Environment[name] = value;
        return environment;
    }

    internal static void ValidateConfiguredEnvironment()
    {
        _ = ConfiguredLocale();
        _ = ConfiguredTimeZone();
    }

    private static string ConfiguredLocale()
    {
        var value = Environment.GetEnvironmentVariable(LocaleEnvironmentVariable);
        if (string.IsNullOrEmpty(value)) return DefaultLocale;
        if (value.Length > 64 || value.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-' or '@')))
            throw new InvalidOperationException("Configured execution locale is invalid.");
        return value;
    }

    // The TZ commands get: the instance's zone (InstanceTimeZone: the variable when set, else this process's own zone),
    // or the execution image's default when that zone has no name to give them.
    internal static string ConfiguredTimeZone()
    {
        var value = InstanceTimeZone.Resolve(Environment.GetEnvironmentVariable(TimeZoneEnvironmentVariable), TimeZoneInfo.Local,
            ServerTimeZoneName.InstalledLinkTable, id => File.Exists(Path.Combine("/usr/share/zoneinfo", id))).Id ?? DefaultTimeZone;
        if (!File.Exists(Path.Combine("/usr/share/zoneinfo", value)))
            throw new InvalidOperationException("Configured execution time zone is unavailable.");
        return value;
    }

    internal static string EnsureExecutionDirectories(string workingDirectory)
    {
        Directory.CreateDirectory(Path.Combine(workingDirectory, ".tools", "bin"));
        Directory.CreateDirectory(Path.Combine(workingDirectory, ".tmp"));
        var home = Path.Combine(workingDirectory, HomeDirectory);
        if (File.Exists(home))
            throw new InvalidOperationException("Agent workspace home path points to a file.");
        Directory.CreateDirectory(home);
        return home;
    }

    private static ExecResult Failure(string error, ExecEnvironment? environment = null) => new(
        "execution_failed",
        "",
        "",
        null,
        Bound(error, MaxErrorLength),
        Environment: environment);

    internal static string ForegroundTimeoutMessage(TimeSpan timeout) =>
        $"Foreground command exceeded the configured {FormatTimeout(timeout)} timeout and was stopped. " +
        "Retry with a larger timeout_seconds (foreground maximum " +
        $"{RuntimeSettingsDefaults.MaximumForegroundExecTimeoutSeconds}), split the work, or run it with " +
        "background: true and follow it with exec_status.";

    internal static string BackgroundTimeoutMessage(TimeSpan timeout) =>
        $"Background command exceeded the configured {FormatTimeout(timeout)} timeout.";

    internal static string FormatTimeout(TimeSpan timeout) =>
        $"{Math.Ceiling(timeout.TotalSeconds):0} second" + (Math.Ceiling(timeout.TotalSeconds) == 1 ? "" : "s");

    private static async Task<ExecResult> ResultAsync(
        string status,
        int? exitCode,
        string? error,
        MovableExecution execution,
        BoundedUtf8Capture stdout,
        BoundedUtf8Capture stderr,
        ExecEnvironment environment,
        FileProcessOwner? processOwner = null)
    {
        await execution.EndAsync(); // A move still under way decides first where the output is.
        var stdoutResult = stdout.GetResult();
        var stderrResult = stderr.GetResult();
        return new ExecResult(
            status,
            stdoutResult.Preview,
            stderrResult.Preview,
            exitCode,
            error,
            stdoutResult.ByteCount,
            stdoutResult.Truncated,
            stdoutResult.Spilled,
            stdoutResult.SpillPath,
            stdoutResult.SpillError,
            stderrResult.ByteCount,
            stderrResult.Truncated,
            stderrResult.Spilled,
            stderrResult.SpillPath,
            stderrResult.SpillError,
            environment,
            ProcessSettlementConfirmed: processOwner?.ConfirmSettlement() == true);
    }

    private static async Task TerminateProcessGroupAsync(int processGroupId)
    {
        SignalProcessGroup(processGroupId, SigTerm);
        if (await WaitForProcessGroupExitAsync(processGroupId, ProcessGroupShutdownGrace))
        {
            return;
        }

        SignalProcessGroup(processGroupId, SigKill);
        if (!await WaitForProcessGroupExitAsync(processGroupId, ProcessGroupShutdownGrace))
            throw new IOException("Command cleanup could not confirm all process-group members exited.");
    }

    internal static async Task TerminateExecutionAsync(
        Process process, int processGroupId, bool supervised = false)
    {
        if (supervised)
        {
            await TerminateSupervisorAsync(process);
            return;
        }
        // Managed (development) sandbox: no supervisor owns the command's descendants, so its
        // process group is the only handle on them.
        try
        {
            await StopAsync(process);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                          or System.ComponentModel.Win32Exception
                                          or NotSupportedException)
        {
            // The process may already have exited; process-group cleanup below still
            // handles descendants that outlived it.
        }

        await TerminateProcessGroupAsync(processGroupId);
        // The kill returns before the runtime has seen the exit, and settlement asks for the exit. One that is not seen
        // in time leaves the settlement unconfirmed.
        using var exitDeadline = new CancellationTokenSource(ProcessGroupShutdownGrace);
        try { await process.WaitForExitAsync(exitDeadline.Token); }
        catch (OperationCanceledException) when (exitDeadline.IsCancellationRequested) { }
    }

    // Process.Kill(entireProcessTree) sends SIGSTOP and then lists the children without waiting for the stop. A child forked
    // in between is missed, and while the process leads no group of its own the group signal does not reach that child
    // either. A process that has not stopped in time is killed as it is.
    private static async Task StopAsync(Process process)
    {
        if (process.HasExited || kill(process.Id, SigStop) != 0) return;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        while (StartedProcessSignals.ReadProcFile($"/proc/{process.Id}/stat", 4096) is { } stat
            && TryReadProcessGroup(Encoding.UTF8.GetString(stat), out var state, out _) && state is not ('T' or 't' or 'Z' or 'X')
            && Stopwatch.GetTimestamp() < deadline)
            await Task.Delay(1);
    }

    // The trusted launcher owns every descendant (subreaper) and stops them itself, through
    // pinned process handles, before its settlement proof; the runtime signals only the launcher
    // and only through a proved handle. The launcher's own process group holds just the launcher
    // (the command runs in its own session), so a numeric group signal could reach nothing of
    // the command and, after the launcher exits, only an unrelated group reusing that number.
    private static async Task TerminateSupervisorAsync(Process process)
    {
        if (StartedProcessSignals.Signal(process, StartedProcessSignals.SigTerm) == StartedProcessSignals.Outcome.Delivered)
        {
            // Its native TERM/KILL budget for its descendants is four seconds.
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                await process.WaitForExitAsync(cleanupDeadline.Token);
                return;
            }
            catch (OperationCanceledException) when (cleanupDeadline.IsCancellationRequested)
            {
                // A stuck supervisor is killed; it then writes no settlement proof, so its
                // descendants stay unconfirmed and keep their ownership.
                _ = StartedProcessSignals.Signal(process, StartedProcessSignals.SigKill);
            }
        }
        using var exitDeadline = new CancellationTokenSource(ProcessGroupShutdownGrace);
        try { await process.WaitForExitAsync(exitDeadline.Token); }
        catch (OperationCanceledException) when (exitDeadline.IsCancellationRequested)
        {
            throw new IOException("Command cleanup could not confirm that the trusted supervisor exited.");
        }
    }

    /// <summary>
    /// After a managed-sandbox command exits, stops what it left in its process group; true when
    /// something was left. A supervised (trusted launcher) command never needs this: the launcher
    /// stopped its descendants and its settlement proof says whether that was confirmed.
    /// </summary>
    internal static async Task<bool> TerminateRemainingProcessGroupAsync(int processGroupId, bool supervised)
    {
        if (supervised) return false;
        if (GetLiveProcessGroupMembers(processGroupId).Count == 0)
            return false;
        await TerminateProcessGroupAsync(processGroupId);
        return true;
    }

    internal static bool ProcessGroupIsEmpty(int processGroupId) => GetLiveProcessGroupMembers(processGroupId).Count == 0;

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

    internal static async Task FinishReadersBestEffortAsync(
        Process process,
        CancellationTokenSource readerShutdown,
        Task stdoutTask,
        Task stderrTask)
    {
        var readers = Task.WhenAll(stdoutTask, stderrTask);
        if (await Task.WhenAny(readers, Task.Delay(ReaderShutdownGrace)) == readers)
        {
            await ObserveAsync(readers);
            return;
        }

        readerShutdown.Cancel();
        CloseRedirectedStreams(process);
        await ObserveAsync(readers);
    }

    private static void CloseRedirectedStreams(Process process)
    {
        try { process.StandardOutput.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
        try { process.StandardError.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (Exception exception) when (exception is IOException
                                          or ObjectDisposedException
                                          or OperationCanceledException)
        { }
    }

    internal static List<int> GetLiveProcessGroupMembers(int processGroupId, string procRoot = "/proc")
    {
        var members = new List<int>();
        foreach (var processDirectory in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(processDirectory), out var pid))
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText(Path.Combine(processDirectory, "stat"));
                if (!TryReadProcessGroup(stat, out var state, out var group))
                    throw new IOException("Process-group inspection returned an invalid process record.");
                if (group == processGroupId && state != 'Z')
                {
                    members.Add(pid);
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                || OperatingSystem.IsLinux() && exception is IOException { HResult: NoSuchProcessErrno })
            {
                // Linux procfs returns ESRCH if the task retires after open.
                // .NET Unix IO preserves that native errno in IOException.HResult.
                // Other IO failures and malformed records must still stop inspection.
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

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private static string Bound(string value, int length) => TextBounds.BoundDiagnostic(value, length);

    internal sealed record ExecResult(
        string Status,
        string Stdout,
        string Stderr,
        int? ExitCode,
        string? Error,
        long StdoutByteCount = 0,
        bool StdoutTruncated = false,
        bool StdoutSpilled = false,
        string? StdoutSpillPath = null,
        string? StdoutSpillError = null,
        long StderrByteCount = 0,
        bool StderrTruncated = false,
        bool StderrSpilled = false,
        string? StderrSpillPath = null,
        string? StderrSpillError = null,
        ExecEnvironment? Environment = null,
        [property: System.Text.Json.Serialization.JsonRequired] bool ProcessSettlementConfirmed = false,
        ExecFileFence? Fence = null,
        Guid? ExecutionId = null);

    internal sealed record ExecEnvironment(
        string Shell,
        string Path,
        string Home,
        string Lang,
        string LcAll,
        string TimeZone,
        string DebianFrontend,
        string Tmpdir,
        string TmuxTmpdir);

    internal sealed class BoundedUtf8Capture(
        int maxBytes,
        string workspace,
        string outputDirectory,
        string fileName,
        Func<WorkspaceFileSystem.DirectoryHandle, FileStream>? spillFactory = null) : IDisposable
    {
        // The head keeps the first maxBytes bytes (the whole stream when it fits). Once the
        // stream exceeds maxBytes, a ring of the same size keeps the latest bytes so the
        // preview can show both ends; the spill file remains the exact complete record.
        private readonly MemoryStream _bytes = new(maxBytes);
        private byte[]? _tail;
        private int _tailNext;
        private long _lineBreaks;
        private FileStream? _spill;
        private long _byteCount;
        private string? _spillError;
        private bool _previewSpillAttempted;
        private readonly SemaphoreSlim _writing = new(1, 1);
        private string _directory = outputDirectory;
        // A background job's output (RelocateAsync): complete in its file whatever its size, and readable while it grows.
        private bool _relocated;
        private bool _finished;

        private string RelativePath => $"{_directory}/{fileName}";

        /// <summary>
        /// Moves the complete output so far to a new file in <paramref name="directory"/>, where the rest will follow. The
        /// writer waits until the returned step ran: with true the new file stays, with false everything is as before.
        /// </summary>
        internal async Task<Func<bool, Task>> RelocateAsync(string directory)
        {
            await _writing.WaitAsync(CancellationToken.None);
            FileStream? created = null;
            var previous = RelativePath;
            var target = $"{directory}/{fileName}";
            var spilled = _byteCount > maxBytes;
            try
            {
                // The file must hold every byte, and these are gone.
                if (_spillError is not null) throw new IOException(_spillError);
                using var parent = WorkspaceFileSystem.OpenParent(workspace, target, createParents: true);
                if (spilled) Rename(previous, parent);
                else
                {
                    created = parent.CreateNewFile(parent.FileName, bufferSize: 8_192);
                    try
                    {
                        await created.WriteAsync(_bytes.GetBuffer().AsMemory(0, (int)_bytes.Length), CancellationToken.None);
                        await created.FlushAsync(CancellationToken.None);
                    }
                    catch
                    {
                        await created.DisposeAsync();
                        parent.TryDeleteFile(parent.FileName);
                        throw;
                    }
                }
            }
            catch
            {
                _writing.Release();
                throw;
            }
            return async keep =>
            {
                try
                {
                    if (keep) await KeepAsync();
                    else await UndoAsync();
                }
                finally { _writing.Release(); }
            };

            async Task KeepAsync()
            {
                _directory = directory;
                _relocated = true;
                if (created is not null && _finished) await created.DisposeAsync();
                else if (created is not null) _spill = created;
                if (_spill is null) return;
                try { await _spill.FlushAsync(CancellationToken.None); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The command goes on, and its result says that the file is not complete.
                    RecordSpillFailure("Full output preservation failed", exception, await CloseSpillAsync());
                }
            }

            async Task UndoAsync()
            {
                if (created is not null) await created.DisposeAsync();
                try
                {
                    using var parent = WorkspaceFileSystem.OpenParent(workspace, spilled ? previous : target, createParents: false);
                    if (spilled) Rename(target, parent);
                    else parent.TryDeleteFile(parent.FileName);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Complete all the same, only in the other place.
                    if (spilled) _directory = directory;
                }
            }

            void Rename(string from, WorkspaceFileSystem.DirectoryHandle to)
            {
                using var source = WorkspaceFileSystem.OpenParent(workspace, from, createParents: false);
                if (!source.TryMoveTo(to, "Could not move the command's output file"))
                    throw new IOException("The command's output file is gone.");
            }
        }

        internal async Task CopyFromAsync(
            Stream source,
            CancellationToken cancellationToken = default)
        {
            var buffer = new byte[8_192];
            Exception? copyFailure = null;
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                    {
                        return;
                    }

                    await _writing.WaitAsync(CancellationToken.None);
                    try { await CaptureAsync(buffer, read); }
                    finally { _writing.Release(); }
                }
            }
            catch (Exception exception)
            {
                copyFailure = exception;
                throw;
            }
            finally
            {
                await _writing.WaitAsync(CancellationToken.None);
                try { await FinishAsync(copyFailure); }
                finally { _writing.Release(); }
            }
        }

        private async Task CaptureAsync(byte[] buffer, int read)
        {
            _byteCount += read;
            _lineBreaks += buffer.AsSpan(0, read).Count((byte)'\n');
            var remaining = maxBytes - (int)_bytes.Length;
            if (remaining > 0)
            {
                _bytes.Write(buffer, 0, Math.Min(remaining, read));
            }

            if (_byteCount > maxBytes)
            {
                var headPart = Math.Clamp(remaining, 0, read);
                AppendTail(buffer.AsSpan(headPart, read - headPart));
            }

            if (_byteCount > maxBytes && _spill is null && _spillError is null && !_relocated)
            {
                try
                {
                    using var parent = WorkspaceFileSystem.OpenParent(
                        workspace, RelativePath, createParents: true);
                    _spill = CreateSpill(parent);
                    _bytes.Position = 0;
                    await _bytes.CopyToAsync(_spill, CancellationToken.None);
                    if (read > remaining)
                    {
                        await _spill.WriteAsync(
                            buffer.AsMemory(
                                Math.Max(remaining, 0),
                                read - Math.Max(remaining, 0)),
                            CancellationToken.None);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    RecordSpillFailure("Full output could not be preserved", exception,
                        await CloseSpillAsync());
                }
            }
            else if (_spill is not null)
            {
                try
                {
                    await _spill.WriteAsync(
                        buffer.AsMemory(0, read), CancellationToken.None);
                    if (_relocated) await _spill.FlushAsync(CancellationToken.None);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    RecordSpillFailure("Full output preservation failed", exception,
                        await CloseSpillAsync());
                }
            }
        }

        private async Task FinishAsync(Exception? copyFailure)
        {
            _finished = true;
            if (_spill is not null)
            {
                Exception? flushFailure = null;
                try
                {
                    await _spill.FlushAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    flushFailure = exception;
                }
                var closeFailure = await CloseSpillAsync();
                if (copyFailure is not null && (flushFailure is not null || closeFailure is not null))
                {
                    var failures = new List<Exception> { copyFailure };
                    if (flushFailure is not null) failures.Add(flushFailure);
                    if (closeFailure is not null) failures.Add(closeFailure);
                    throw new AggregateException("Output capture and spill finalization failed.", failures);
                }
                RecordSpillFailure("Full output finalization failed", flushFailure, closeFailure);
            }
        }

        internal StreamResult GetResult()
        {
            var bytes = _bytes.ToArray();
            if (_byteCount <= maxBytes)
            {
                var preview = DecodeUtf8Prefix(bytes, maxBytes, sourceComplete: true, out var consumed);
                if (consumed == bytes.Length)
                    return new StreamResult(preview, _byteCount, false, false, null, _relocated ? _spillError : null);

                // Invalid UTF-8 and NUL are displayed as U+FFFD. Their replacement
                // encoding can exceed the inline TEXT budget before the raw-byte
                // threshold is reached. Preserve those exact captured bytes too.
                if (!_previewSpillAttempted && !_relocated)
                {
                    _previewSpillAttempted = true;
                    Exception? writeFailure = null;
                    Exception? closeFailure = null;
                    FileStream? spill = null;
                    try
                    {
                        using var parent = WorkspaceFileSystem.OpenParent(
                            workspace, RelativePath, createParents: true);
                        spill = CreateSpill(parent);
                        spill.Write(bytes);
                        spill.Flush();
                    }
                    catch (Exception exception)
                    {
                        writeFailure = exception;
                    }
                    finally
                    {
                        try { spill?.Dispose(); }
                        catch (Exception exception) { closeFailure = exception; }
                    }
                    RecordSpillFailure("Full output could not be preserved", writeFailure, closeFailure);
                }
            }

            var spillPath = _spillError is null ? RelativePath : null;
            return new StreamResult(
                HeadAndTailPreview(bytes, spillPath),
                _byteCount,
                true,
                spillPath is not null,
                spillPath,
                _spillError);
        }

        public void Dispose()
        {
            _spill?.Dispose();
            _spill = null;
            _bytes.Dispose();
            _writing.Dispose();
        }

        private FileStream CreateSpill(WorkspaceFileSystem.DirectoryHandle parent) =>
            spillFactory is null
                ? parent.CreateNewFile(parent.FileName, bufferSize: 8_192)
                : spillFactory(parent);

        private async Task<Exception?> CloseSpillAsync()
        {
            var spill = _spill;
            _spill = null;
            if (spill is null) return null;
            try { await spill.DisposeAsync(); }
            catch (Exception exception) { return exception; }
            return null;
        }

        private void RecordSpillFailure(string context, Exception? primary, Exception? cleanup)
        {
            if (primary is null && cleanup is null) return;
            if ((primary is null or IOException or UnauthorizedAccessException)
                && (cleanup is null or IOException or UnauthorizedAccessException))
            {
                // Each stage gets its own diagnostic budget, so a long write/flush
                // failure cannot hide the independent close failure.
                var detail = primary is null ? "" : Bound(primary.Message, MaxErrorLength / 2);
                if (cleanup is not null)
                    detail += $"{(primary is null ? "" : "; ")}File close failed: {Bound(cleanup.Message, MaxErrorLength / 3)}";
                _spillError = Bound($"{context}: {detail}", MaxErrorLength);
                return;
            }
            if (primary is not null && cleanup is not null)
                throw new AggregateException("Output spill operation and file close failed.", primary, cleanup);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary ?? cleanup!).Throw();
        }

        private static string DecodeUtf8Prefix(
            ReadOnlySpan<byte> bytes,
            int utf8ByteBudget,
            bool sourceComplete,
            out int consumedBytes)
        {
            var builder = new StringBuilder(Math.Min(bytes.Length, utf8ByteBudget));
            var encodedBytes = 0;
            var offset = 0;
            while (offset < bytes.Length)
            {
                var status = Rune.DecodeFromUtf8(bytes[offset..], out var rune, out var consumed);
                if (status == OperationStatus.Done)
                {
                    // PostgreSQL text cannot store NUL; the spill stays byte-exact.
                    if (rune.Value == 0) rune = Rune.ReplacementChar;
                    if (encodedBytes + rune.Utf8SequenceLength > utf8ByteBudget)
                    {
                        break;
                    }

                    builder.Append(rune);
                    encodedBytes += rune.Utf8SequenceLength;
                    offset += consumed;
                    continue;
                }

                if (status == OperationStatus.NeedMoreData)
                {
                    if (sourceComplete && encodedBytes + Rune.ReplacementChar.Utf8SequenceLength <= utf8ByteBudget)
                    {
                        builder.Append(Rune.ReplacementChar);
                        offset = bytes.Length;
                    }

                    break;
                }

                if (encodedBytes + Rune.ReplacementChar.Utf8SequenceLength > utf8ByteBudget)
                {
                    break;
                }

                builder.Append(Rune.ReplacementChar);
                encodedBytes += Rune.ReplacementChar.Utf8SequenceLength;
                offset += Math.Max(consumed, 1);
            }

            consumedBytes = offset;
            return builder.ToString();
        }

        private void AppendTail(ReadOnlySpan<byte> overflow)
        {
            if (_tail is null)
            {
                // First overflow: the head holds exactly the first maxBytes bytes.
                _tail = new byte[maxBytes];
                _bytes.GetBuffer().AsSpan(0, maxBytes).CopyTo(_tail);
                _tailNext = 0;
            }

            if (overflow.Length >= maxBytes)
            {
                overflow[^maxBytes..].CopyTo(_tail);
                _tailNext = 0;
                return;
            }

            var first = Math.Min(maxBytes - _tailNext, overflow.Length);
            overflow[..first].CopyTo(_tail.AsSpan(_tailNext));
            overflow[first..].CopyTo(_tail);
            _tailNext = (_tailNext + overflow.Length) % maxBytes;
        }

        // Builds head + omitted-middle marker + tail within maxBytes UTF-8 bytes. Build
        // and test output usually ends with the decisive error or summary, so the tail
        // gets three quarters of the text budget; the head keeps the command's opening
        // context and the first reported failure. The marker reserve uses the widest
        // possible numbers, so the final marker can never push the preview over budget.
        private string HeadAndTailPreview(byte[] head, string? spillPath)
        {
            var (tail, tailOffset) = _tail is null
                ? (head, 0L)
                : (Linearize(_tail, _tailNext), _byteCount - maxBytes);
            var reserve = Encoding.UTF8.GetByteCount(
                OmissionMarker(_byteCount, _byteCount, _byteCount, spillPath));
            if (reserve >= maxBytes)
                throw new InvalidOperationException("Exec output marker exceeded the inline output limit.");

            var available = maxBytes - reserve;
            var headText = DecodeUtf8Prefix(head, available / 4, sourceComplete: false, out var headEnd);
            var tailText = DecodeUtf8Suffix(
                tail, available - Encoding.UTF8.GetByteCount(headText),
                alignStart: tailOffset > 0, out var tailIndex);
            var tailStart = tailOffset + tailIndex;
            if (tailStart < headEnd)
                throw new InvalidOperationException("Exec output head and tail previews overlapped.");

            var omittedLineBreaks = _lineBreaks
                - head.AsSpan(0, headEnd).Count((byte)'\n')
                - tail.AsSpan(tailIndex).Count((byte)'\n');
            return headText
                   + OmissionMarker(headEnd, tailStart - headEnd, omittedLineBreaks, spillPath)
                   + tailText;
        }

        private string OmissionMarker(long omittedFrom, long omittedBytes, long omittedLineBreaks, string? spillPath) =>
            $"\n[... {omittedBytes} bytes ({omittedLineBreaks} line breaks) omitted from byte offset {omittedFrom} " +
            $"of {_byteCount}; " +
            (spillPath is null
                ? "full output was not preserved ...]\n"
                : $"full output saved at {spillPath} ...]\n[HARNESS_SPILL path={spillPath} offset=0 total_bytes={_byteCount}]\n");

        private static byte[] Linearize(byte[] ring, int next)
        {
            var bytes = new byte[ring.Length];
            ring.AsSpan(next).CopyTo(bytes);
            ring.AsSpan(0, next).CopyTo(bytes.AsSpan(ring.Length - next));
            return bytes;
        }

        // Decodes the longest suffix whose readable UTF-8 encoding fits the budget. The
        // start skips at most three continuation bytes so a cut never splits a scalar;
        // invalid bytes, NUL and a truncated final sequence display as U+FFFD exactly as
        // in the head. Replacement can expand the display, so leading scalars are
        // dropped until the suffix fits.
        private static string DecodeUtf8Suffix(
            ReadOnlySpan<byte> bytes,
            int utf8ByteBudget,
            bool alignStart,
            out int startIndex)
        {
            var start = Math.Max(0, bytes.Length - utf8ByteBudget);
            if (alignStart || start > 0)
            {
                for (var skipped = 0; skipped < 3 && start < bytes.Length && (bytes[start] & 0xC0) == 0x80; skipped++)
                    start++;
            }

            var offsets = new List<int>();
            var sizes = new List<int>();
            var encodedBytes = 0;
            var offset = start;
            while (offset < bytes.Length)
            {
                var status = Rune.DecodeFromUtf8(bytes[offset..], out var rune, out var consumed);
                var size = status == OperationStatus.Done && rune.Value != 0
                    ? rune.Utf8SequenceLength
                    : Rune.ReplacementChar.Utf8SequenceLength;
                offsets.Add(offset);
                sizes.Add(size);
                encodedBytes += size;
                offset = status == OperationStatus.NeedMoreData ? bytes.Length : offset + Math.Max(consumed, 1);
            }

            var first = 0;
            while (encodedBytes > utf8ByteBudget)
                encodedBytes -= sizes[first++];
            startIndex = first < offsets.Count ? offsets[first] : bytes.Length;
            return DecodeUtf8Prefix(bytes[startIndex..], encodedBytes, sourceComplete: true, out _);
        }
    }

    internal sealed record StreamResult(
        string Preview,
        long ByteCount,
        bool Truncated,
        bool Spilled,
        string? SpillPath,
        string? SpillError);
}
