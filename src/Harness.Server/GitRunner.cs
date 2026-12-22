using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;

/// <summary>
/// Exec control protocol v3 <c>POST /v1/git</c> request. Every local git operation runs in the
/// owner's execution container under its root's sandbox policy (PHASE2-DESIGN D1.1): the server sends a root
/// descriptor and an argv whose first element is an allowlisted subcommand, never a shell, a path
/// to a repository or a global git option.
/// </summary>
internal sealed record GitRunRequest(
    ExecRootDescriptor Root,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment,
    byte[]? Stdin,
    int TimeoutSeconds,
    Guid ExecutionId,
    ExecFileFence? FileFence = null)
{
    internal const int MaximumArguments = 512;
    internal const int MaximumArgumentLength = 4096;
    internal const int MaximumArgumentCharacters = 131_072;
    internal const int MaximumStdinBytes = 4 * 1024 * 1024;
    internal const int MaximumTimeoutSeconds = 900;
    internal const int MaximumEnvironmentValueLength = 256;

    // The subcommands the server issues (GitEngine and its coding-mode callers) plus read-only
    // inspection. Transports (clone/fetch/pull/push/remote/ls-remote/submodule/archive --remote),
    // credential helpers, daemons and interactive tools are not reachable through this runner, nor
    // is any writer the server does not issue (patch, stash, tag, notes, checkout, history-rewrite,
    // index-flag or repository-maintenance commands such as maintenance, repack and prune).
    internal static readonly FrozenSet<string> Subcommands = new[]
    {
        // Issued by the server.
        "add", "branch", "cat-file", "cherry-pick", "clean", "commit", "commit-tree", "config", "diff", "diff-tree", "for-each-ref",
        "gc", "grep", "hash-object", "init", "ls-files", "ls-tree", "merge", "merge-base", "merge-tree", "mktree", "read-tree",
        "rebase", "reset", "restore", "rev-list", "rev-parse", "show", "status", "symbolic-ref", "update-ref",
        "worktree", "write-tree",
        // Inspection, read-only (fsck writes only with --lost-found).
        "blame", "check-attr", "check-ignore", "cherry", "count-objects", "describe", "diff-files", "diff-index",
        "fsck", "log", "name-rev", "shortlog", "show-ref", "verify-pack", "version"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal const string IndexFileVariable = "GIT_INDEX_FILE";

    internal static readonly FrozenSet<string> EnvironmentNames = new[]
    {
        IndexFileVariable, "GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL", "GIT_AUTHOR_DATE",
        "GIT_COMMITTER_NAME", "GIT_COMMITTER_EMAIL", "GIT_COMMITTER_DATE"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Boundary validation shared by the server client (fail before transport) and the execution container
    /// (which never trusts the server's shape). The fence is checked by the execution-container endpoint.
    /// </summary>
    internal static void Validate(GitRunRequest? request)
    {
        if (request is null) throw new ArgumentException("Git request is required.");
        ExecRootDescriptor.Validate(request.Root, allowAgent: false, allowWorktree: true, allowProject: true);
        if (request.ExecutionId == Guid.Empty) throw new ArgumentException("Git execution ID is required.");
        if (request.TimeoutSeconds is < 1 or > MaximumTimeoutSeconds)
            throw new ArgumentException("Git timeout is outside the supported range.");
        var arguments = request.Arguments;
        if (arguments is null || arguments.Count is < 1 or > MaximumArguments)
            throw new ArgumentException("Git arguments are missing or exceed the supported count.");
        var characters = 0;
        foreach (var argument in arguments)
        {
            if (argument is null || argument.Length > MaximumArgumentLength
                || argument.Length != 0 && !TextBounds.IsPersistable(argument))
                throw new ArgumentException("Git argument is invalid or exceeds the supported length.");
            characters += argument.Length;
        }
        if (characters > MaximumArgumentCharacters)
            throw new ArgumentException("Git arguments exceed the supported total length.");
        if (!Subcommands.Contains(arguments[0]))
            throw new ArgumentException("Git subcommand is not supported by the sandboxed runner.");
        if (request.Stdin is { Length: > MaximumStdinBytes })
            throw new ArgumentException("Git input exceeds the supported size.");
        foreach (var (name, value) in request.Environment ?? FrozenDictionary<string, string>.Empty)
        {
            if (!EnvironmentNames.Contains(name))
                throw new ArgumentException("Git environment variable is not supported by the sandboxed runner.");
            if (value is null || value.Length is < 1 or > MaximumEnvironmentValueLength
                || !TextBounds.IsPersistable(value) || value.Any(char.IsControl))
                throw new ArgumentException("Git environment value is invalid.");
            // The index stays inside the root's own git directory: a relative
            // path of plain components, resolved by the execution container.
            if (name == IndexFileVariable && (value[0] == '/' || value.EndsWith('/')
                || value.Split('/').Any(segment => segment is "" or "." or "..")))
                throw new ArgumentException("GIT_INDEX_FILE must be a relative path inside the root's git directory.");
        }
    }
}

internal sealed record GitRunResult(
    string Status,
    int? ExitCode,
    byte[] Stdout,
    byte[] Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    long DurationMilliseconds,
    string? Error = null,
    bool ProcessSettlementConfirmed = false,
    ExecFileFence? Fence = null,
    Guid? ExecutionId = null)
{
    // Base64 stdout+stderr stay below the client's 1 MiB control reply bound.
    internal const int MaximumStdoutBytes = 512 * 1024;
    internal const int MaximumStderrBytes = 64 * 1024;

    internal static void Validate(GitRunResult? result, ExecFileFence fence, Guid executionId)
    {
        if (result is null || result.Fence != fence || result.ExecutionId != executionId
            || result.Status is not ("succeeded" or "failed" or "cancelled" or "timed_out" or "execution_failed")
            || (result.Status is "succeeded" or "failed") != (result.ExitCode is not null)
            || result.Status == "succeeded" && result.ExitCode != 0 || result.Status == "failed" && result.ExitCode == 0
            || result.Stdout is null || result.Stderr is null
            || result.Stdout.Length > MaximumStdoutBytes || result.Stderr.Length > MaximumStderrBytes
            || result.DurationMilliseconds < 0
            || result.Error is not null && (result.Error.Length > ExecTool.MaxErrorLength || !TextBounds.IsPersistable(result.Error)))
            throw new JsonException("Git execution did not return a valid owned result.");
        if (!result.ProcessSettlementConfirmed)
            throw new InvalidOperationException(
                "Git process settlement is unconfirmed; its repository effects are unknown. No command was replayed.");
    }
}

/// <summary>Execution-container side: hardened argv/environment and bounded, cancellable execution.</summary>
internal static class GitRunner
{
    // No user/XDG configuration, attributes or ignore files: HOME points at a
    // path that never exists, and the global config is the empty device.
    internal const string IsolatedHome = "/nonexistent";

    // Also the prefix of the server's network git (UpstreamGitRunner), which then allows its one transport.
    // Patches and stats name files as they are, not with octal escapes for every non-ASCII byte.
    internal static readonly string[] HardenedConfiguration =
    [
        "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "gc.auto=0",
        "-c", "maintenance.auto=false", "-c", "core.quotePath=false", "-c", "protocol.allow=never"
    ];

    private static readonly FrozenSet<string> DiffSubcommands = new[]
    {
        "diff", "diff-files", "diff-index", "diff-tree", "log", "show"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Hardened global options, then the subcommand, then (for diff output) no external drivers.</summary>
    internal static List<string> BuildArguments(IReadOnlyList<string> arguments)
    {
        var built = new List<string>(HardenedConfiguration.Length + arguments.Count + 2);
        built.AddRange(HardenedConfiguration);
        built.Add(arguments[0]);
        if (DiffSubcommands.Contains(arguments[0])) built.AddRange(["--no-ext-diff", "--no-textconv"]);
        else if (arguments[0] == "blame") built.Add("--no-textconv");
        for (var index = 1; index < arguments.Count; index++) built.Add(arguments[index]);
        return built;
    }

    internal static void ApplyEnvironment(ProcessStartInfo startInfo, PreparedSandboxRoot root,
        IReadOnlyDictionary<string, string>? overlay)
    {
        if (root.GitDirectory is null)
            throw new InvalidOperationException("Git execution requires a project or worktree root.");
        var environment = startInfo.Environment;
        ApplyIsolatedEnvironment(environment);
        // Dates in log/show output follow the execution time zone (validated against the image's zoneinfo).
        environment["TZ"] = ExecTool.ConfiguredTimeZone();
        // Explicit repository identity; git never discovers one from the cwd
        // or follows an agent-writable gitdir/commondir file.
        environment["GIT_DIR"] = root.GitDirectory;
        if (root.GitCommonDirectory is not null) environment["GIT_COMMON_DIR"] = root.GitCommonDirectory;
        if (root.GitWorkTree is not null) environment["GIT_WORK_TREE"] = root.GitWorkTree;
        foreach (var (name, value) in overlay ?? FrozenDictionary<string, string>.Empty)
            environment[name] = name == GitRunRequest.IndexFileVariable
                ? Path.Combine(root.GitDirectory, value)
                : value;
    }

    /// <summary>
    /// The environment every Harness-run git process starts from, built from scratch: no system,
    /// global or user configuration, attributes or replace refs, no prompts, editors or pagers, no
    /// optional locks. The caller adds the repository identity (and the server's network runner
    /// its credential).
    /// </summary>
    internal static void ApplyIsolatedEnvironment(IDictionary<string, string?> environment)
    {
        environment.Clear();
        environment["PATH"] = ExecTool.SystemPath;
        environment["HOME"] = IsolatedHome;
        environment["XDG_CONFIG_HOME"] = IsolatedHome;
        environment["LANG"] = "C";
        environment["LC_ALL"] = "C";
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        environment["GIT_ATTR_NOSYSTEM"] = "1";
        environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_EDITOR"] = ":";
        environment["GIT_SEQUENCE_EDITOR"] = ":";
        environment["GIT_PAGER"] = "cat";
        environment["PAGER"] = "cat";
    }

    internal static async Task<GitRunResult> ExecuteAsync(
        PreparedSandboxRoot root,
        GitRunRequest request,
        CancellationToken cancellationToken,
        bool useTrustedLauncher,
        FileProcessOwner? processOwner = null)
    {
        // The execution-container endpoint validated the request (GitRunRequest.Validate).
        if (root.Policy is null)
            throw new InvalidOperationException("Git execution requires a sandbox policy root.");
        using var localOwner = processOwner is null ? new FileProcessOwner() : null;
        var owner = processOwner ?? localOwner!;
        // The process owner keeps this Process for settlement retries after
        // return, as for every tracked execution; it is not disposed here.
        var process = new Process { EnableRaisingEvents = true };
        var proofPath = owner.Prepare(process, useTrustedLauncher);
        process.StartInfo = ExecSandbox.BuildGitStartInfo(root.WorkingDirectory, BuildArguments(request.Arguments),
            root.Policy, useTrustedLauncher, proofPath);
        ApplyEnvironment(process.StartInfo, root, request.Environment);
        return await RunPreparedAsync(process, owner, request.Stdin, request.TimeoutSeconds, useTrustedLauncher,
            cancellationToken);
    }

    /// <summary>
    /// Bounded, cancellable execution of a git process whose start information (sandbox, argv and
    /// environment) the caller built and whose owner it prepared. Shared by the execution container's runner and
    /// the server's credentialed network runner (<see cref="UpstreamGitRunner"/>): one capture,
    /// timeout, termination and settlement policy for every Harness-run git process.
    /// </summary>
    internal static async Task<GitRunResult> RunPreparedAsync(
        Process process,
        FileProcessOwner owner,
        byte[]? stdinBytes,
        int timeoutSeconds,
        bool useTrustedLauncher,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var readerShutdown = new CancellationTokenSource();
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        cancellationToken.ThrowIfCancellationRequested();
        owner.Starting();
        var started = process.Start();
        owner.Started(started);
        if (!started)
            return new("execution_failed", null, [], [], false, false, stopwatch.ElapsedMilliseconds,
                "Git process could not be started.", true);
        var processGroupId = process.Id;
        var stdout = new BoundedCapture(GitRunResult.MaximumStdoutBytes);
        var stderr = new BoundedCapture(GitRunResult.MaximumStderrBytes);
        var stdoutTask = Task.CompletedTask;
        var stderrTask = Task.CompletedTask;
        Task<bool> stdinTask = Task.FromResult(true);
        try
        {
            stdoutTask = stdout.DrainAsync(process.StandardOutput.BaseStream, readerShutdown.Token);
            stderrTask = stderr.DrainAsync(process.StandardError.BaseStream, readerShutdown.Token);
            stdinTask = WriteInputAsync(process.StandardInput.BaseStream, stdinBytes, linked.Token);
            await process.WaitForExitAsync(linked.Token);
            if (useTrustedLauncher && !owner.ConfirmSettlement())
            {
                await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
                return Result("execution_failed", null,
                    "Trusted supervisor exited without protected process-settlement proof; owned git children remain unconfirmed. No command was replayed.");
            }
            if (await ExecTool.TerminateRemainingProcessGroupAsync(processGroupId, useTrustedLauncher))
            {
                await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
                return Result("execution_failed", null, "Git left background processes running; Harness terminated them.");
            }
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (
            timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
            return Result("timed_out", null, $"Git exceeded its {timeoutSeconds}-second timeout and was stopped.");
        }
        catch (OperationCanceledException)
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
            return Result("cancelled", null, "Git execution was cancelled.");
        }
        catch
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
            throw;
        }

        var exitCode = process.ExitCode;
        // A successful exit that left input unread means the operation did not
        // see what the caller sent; it is not reported as success.
        if (exitCode == 0 && !await stdinTask)
            return Result("execution_failed", null, "Git exited successfully without reading its complete input.");
        return Result(exitCode == 0 ? "succeeded" : "failed", exitCode, null);

        GitRunResult Result(string status, int? code, string? error) => new(status, code,
            stdout.ToArray(), stderr.ToArray(), stdout.Truncated, stderr.Truncated, stopwatch.ElapsedMilliseconds,
            error, owner.ConfirmSettlement());
    }

    // Input is written concurrently with output draining so neither pipe can
    // deadlock. A child that exits before reading everything closes the pipe;
    // that is reported (false), never treated as delivered input.
    private static async Task<bool> WriteInputAsync(Stream input, byte[]? bytes, CancellationToken token)
    {
        try
        {
            if (bytes is { Length: > 0 }) await input.WriteAsync(bytes, token);
            await input.DisposeAsync();
            return true;
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class BoundedCapture(int limit)
    {
        private readonly byte[] _buffer = new byte[limit];
        private int _length;

        internal bool Truncated { get; private set; }

        // Keeps draining past the bound so a large output cannot block git on
        // a full pipe; only the first `limit` bytes are retained.
        internal async Task DrainAsync(Stream stream, CancellationToken token)
        {
            var chunk = new byte[16_384];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, token);
                if (read == 0) return;
                var keep = Math.Min(read, limit - _length);
                chunk.AsSpan(0, keep).CopyTo(_buffer.AsSpan(_length));
                _length += keep;
                if (keep < read) Truncated = true;
            }
        }

        internal byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();
    }
}

/// <summary>
/// Server-side typed client for sandboxed git (used by the git engine). Requests are validated
/// before transport with the execution container's own rules; a result is returned only with confirmed
/// process settlement. The owner comes from the root. Each call holds its own short lease, which
/// may start the owner's Pod; a root marked <see cref="ExecRootDescriptor.IfRunning"/> never does.
/// </summary>
internal sealed class GitRunnerClient(IOwnerRuntimes owners)
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    internal async Task<GitRunResult> RunAsync(
        ExecRootDescriptor root,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        ReadOnlyMemory<byte> stdin = default,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var seconds = Math.Ceiling((timeout ?? DefaultTimeout).TotalSeconds);
        if (seconds is < 1 or > GitRunRequest.MaximumTimeoutSeconds)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Git timeout is outside the supported range.");
        var request = new GitRunRequest(root, arguments.ToArray(), environment?.ToDictionary(StringComparer.Ordinal),
            stdin.IsEmpty ? null : stdin.ToArray(), (int)seconds, Guid.NewGuid());
        GitRunRequest.Validate(request);
        if (root.OwnerUserId == Guid.Empty) throw new ArgumentException("Git needs the root's owner; no command was sent.", nameof(root));
        if (root.RunningOnly)
        {
            var running = owners.TryRunning(root.OwnerUserId) ?? throw OwnerRuntimeUnavailableException.NotRunning();
            return await running.RunGitAsync(request, cancellationToken);
        }
        await using var lease = await owners.AcquireAsync(root.OwnerUserId, OwnerRuntimePurpose.Git, cancellationToken);
        return await lease.Runtime.RunGitAsync(request, cancellationToken);
    }
}
