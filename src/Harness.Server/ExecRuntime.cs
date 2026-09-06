using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal interface IExecRuntime
{
    // Optional metadata; older/test runtimes must not substitute host resources.
    Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ExecutionResourceBudget.Unknown);

    Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken) =>
        Task.FromResult<RuntimeLifecycleSnapshot?>(null);

    Task AcknowledgeLifecycleAsync(Guid instanceId, long through, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task<ExecTool.ExecResult> ExecuteAsync(
        Guid agentId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        CancellationToken cancellationToken);

    Task<ExecFileResult> ExecuteToFilesAsync(
        Guid agentId,
        string command,
        string stdoutRelativePath,
        string stderrRelativePath,
        TimeSpan? timeout,
        CancellationToken cancellationToken);

    Task<InteractiveResult> ExecuteInteractiveAsync(
        Guid agentId,
        Guid runId,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken);

    Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken);

    Task<InteractiveResult> ReadInteractiveAsync(
        Guid agentId,
        Guid runId,
        Guid sessionId,
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken);

    Task CloseInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken);

    Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken);
}

internal sealed class ExecRuntimeClient : IExecRuntime, IDisposable
{
    internal const string DefaultSocketPath = "/run/harness-exec/runtime.sock";
    internal const string DefaultTokenPath = "/run/harness-exec/token";
    private readonly HttpClient _client;
    private readonly string _tokenPath;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private volatile bool _tokenLoaded;

    public ExecRuntimeClient(IConfiguration configuration)
    {
        var socketPath = configuration["ExecutionRuntime:SocketPath"] ?? DefaultSocketPath;
        if (!Path.IsPathFullyQualified(socketPath))
            throw new InvalidOperationException("Execution runtime socket path must be absolute.");
        var tokenPath = configuration["ExecutionRuntime:TokenPath"] ?? DefaultTokenPath;
        if (!Path.IsPathFullyQualified(tokenPath))
            throw new InvalidOperationException("Execution runtime token path must be absolute.");
        _tokenPath = tokenPath;

        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        _client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://harness-exec-runtime/"),
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1_048_576
        };
    }

    internal ExecRuntimeClient(HttpClient client, string tokenPath)
    {
        _client = client;
        _tokenPath = tokenPath;
    }

    public async Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken)
    {
        // No readiness polling: this optional snapshot has its own short caller deadline.
        await EnsureTokenAsync(cancellationToken);
        using var response = await _client.GetAsync("v1/resources",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4_096, cancellationToken);
        var budget = await response.Content.ReadFromJsonAsync<ExecutionResourceBudget>(cancellationToken)
            ?? throw new JsonException("Execution runtime returned no resource budget.");
        if (!budget.IsValid)
            throw new JsonException("Execution runtime returned an invalid resource budget.");
        return budget;
    }

    public async Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);
        using var response = await _client.GetAsync("v1/lifecycle",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // Rolling upgrade.
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(262_144, cancellationToken);
        var snapshot = await response.Content.ReadFromJsonAsync<RuntimeLifecycleSnapshot>(cancellationToken);
        if (snapshot?.Runtime is null || snapshot.Runtime.InstanceId == Guid.Empty
            || snapshot.Events is null || snapshot.Events.Length > RuntimeLifecycleJournal.Capacity
            || snapshot.DroppedOldest < 0)
            throw new JsonException("Invalid runtime lifecycle snapshot.");
        long previous = 0;
        foreach (var item in snapshot.Events)
        {
            if (item is null || item.Id == Guid.Empty || item.AgentId == Guid.Empty || item.ConversationId == Guid.Empty
                || item.Sequence <= previous || item.Reason is not ("idle" or "runtime_shutdown")
                || string.IsNullOrEmpty(item.Session) || item.Session.Length > 100)
                throw new JsonException("Invalid runtime lifecycle event.");
            previous = item.Sequence;
        }
        return snapshot;
    }

    public async Task AcknowledgeLifecycleAsync(Guid instanceId, long through, CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);
        using var response = await _client.PostAsJsonAsync("v1/lifecycle/ack",
            new RuntimeLifecycleAcknowledgement(instanceId, through), cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public Task<ExecTool.ExecResult> ExecuteAsync(
        Guid agentId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        CancellationToken cancellationToken) =>
        PostAsync<ExecTool.ExecResult>(new ExecRuntimeRequest(
            agentId,
            command,
            checked((int)Math.Ceiling(timeout.TotalSeconds)),
            executionId,
            null,
            null), cancellationToken);

    public Task<ExecFileResult> ExecuteToFilesAsync(
        Guid agentId,
        string command,
        string stdoutRelativePath,
        string stderrRelativePath,
        TimeSpan? timeout,
        CancellationToken cancellationToken) =>
        PostAsync<ExecFileResult>(new ExecRuntimeRequest(
            agentId,
            command,
            timeout is null ? null : checked((int)Math.Ceiling(timeout.Value.TotalSeconds)),
            null,
            stdoutRelativePath,
            stderrRelativePath), cancellationToken);

    public Task<InteractiveResult> ExecuteInteractiveAsync(
        Guid agentId,
        Guid runId,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken) =>
        PostJsonAsync<InteractiveResult>("v1/interactive", new InteractiveRuntimeRequest(
            arguments.Action,
            agentId,
            runId,
            arguments.Command,
            arguments.SessionId,
            arguments.Input,
            arguments.InputHex,
            arguments.Input is null ? null : arguments.Raw,
            null,
            arguments.Action == "close" ? null : arguments.WaitSeconds,
            arguments.Rows,
            arguments.Columns,
            activeSessionLimit), cancellationToken);

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken) =>
        PostJsonAsync<PlaywrightPageResult>("v1/playwright", new PlaywrightRuntimeRequest(
            agentId, conversationId, arguments), cancellationToken);

    public Task<InteractiveResult> ReadInteractiveAsync(
        Guid agentId,
        Guid runId,
        Guid sessionId,
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken) =>
        PostJsonAsync<InteractiveResult>("v1/interactive", new InteractiveRuntimeRequest(
            "read", agentId, runId, null, sessionId, null, null, null,
            offset, waitSeconds, null, null, null),
            cancellationToken,
            waitForAvailability: false);

    public async Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken) =>
        await PostJsonAsync<InteractiveSessionSummary[]>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "list", agentId, runId, null, null, null, null, null,
                null, null, null, null, null),
            cancellationToken);

    public async Task CloseInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken) =>
        _ = await PostJsonAsync<InteractiveCloseResponse>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "close_run", agentId, runId, null, null, null, null, null,
                null, null, null, null, null),
            cancellationToken);

    public async Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        _ = await PostJsonAsync<InteractiveCloseResponse>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "close_all", Guid.Empty, Guid.Empty, null, null, null, null, null,
                null, null, null, null, null),
            cancellationToken);

    private async Task<T> PostAsync<T>(ExecRuntimeRequest request, CancellationToken cancellationToken)
        => await PostJsonAsync<T>("v1/execute", request, cancellationToken);

    private async Task<T> PostJsonAsync<T>(
        string path,
        object request,
        CancellationToken cancellationToken,
        bool waitForAvailability = true)
    {
        if (waitForAvailability)
            await WaitUntilAvailableAsync(cancellationToken);
        else
            await EnsureTokenAsync(cancellationToken);
        using var response = await _client.PostAsJsonAsync(path, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            if (detail.Length > ExecTool.MaxErrorLength) detail = detail[..ExecTool.MaxErrorLength];
            throw new InvalidOperationException(
                $"Execution runtime returned HTTP {(int)response.StatusCode}: {detail}");
        }

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
               ?? throw new InvalidOperationException("Execution runtime returned an empty response.");
    }

    private async Task WaitUntilAvailableAsync(CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await _client.GetAsync("health/live", cancellationToken);
                if (response.IsSuccessStatusCode) return;
                throw new InvalidOperationException(
                    $"Execution runtime health check returned HTTP {(int)response.StatusCode}.");
            }
            catch (HttpRequestException) when (attempt < 40)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }
    }

    private async Task EnsureTokenAsync(CancellationToken cancellationToken)
    {
        if (_tokenLoaded) return;
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (_tokenLoaded) return;
            var token = File.ReadAllText(_tokenPath).Trim();
            if (token.Length < 32)
                throw new InvalidOperationException("Execution runtime control token is invalid.");
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _tokenLoaded = true;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _tokenGate.Dispose();
    }
}

internal static class ExecRuntimeHost
{
    private static readonly JsonSerializerOptions InteractiveJsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal const string InvocationArgument = "--harness-exec-runtime";
    internal const string DefaultWorkspaceRoot = "/workspaces";

    internal static async Task RunAsync(string[] args)
    {
        var socketPath = Environment.GetEnvironmentVariable("HARNESS_EXEC_RUNTIME_SOCKET")
                         ?? ExecRuntimeClient.DefaultSocketPath;
        var workspaceRoot = Environment.GetEnvironmentVariable("HARNESS_EXEC_WORKSPACE_ROOT")
                            ?? DefaultWorkspaceRoot;
        var tokenPath = Environment.GetEnvironmentVariable("HARNESS_EXEC_CONTROL_FILE")
                        ?? ExecRuntimeClient.DefaultTokenPath;
        var launcherPath = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        if (!Path.IsPathFullyQualified(socketPath) || !Path.IsPathFullyQualified(workspaceRoot))
            throw new InvalidOperationException("Execution runtime paths must be absolute.");
        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot)),
                DefaultWorkspaceRoot,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Execution runtime workspace root must be '{DefaultWorkspaceRoot}'.");
        if (!string.Equals(Path.GetFullPath(socketPath), ExecRuntimeClient.DefaultSocketPath, StringComparison.Ordinal)
            || !string.Equals(Path.GetFullPath(tokenPath), ExecRuntimeClient.DefaultTokenPath, StringComparison.Ordinal))
            throw new InvalidOperationException("Execution runtime control paths do not match the isolated image layout.");
        if (!string.Equals(launcherPath, ExecSandbox.TrustedLauncherPath, StringComparison.Ordinal)
            || !File.Exists(ExecSandbox.TrustedLauncherPath))
            throw new InvalidOperationException("Execution runtime trusted launcher is unavailable.");
        ExecTool.ValidateConfiguredEnvironment();
        var controlToken = File.ReadAllText(tokenPath).Trim();
        if (controlToken.Length < 32)
            throw new InvalidOperationException("Execution runtime control token is invalid.");
        var expectedAuthorization = Encoding.UTF8.GetBytes($"Bearer {controlToken}");

        Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
        if (File.Exists(socketPath)) File.Delete(socketPath);
        var workspaces = new WorkspaceSettings(Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspaceRoot)));

        var builder = WebApplication.CreateSlimBuilder(args[1..]);
        builder.WebHost.ConfigureKestrel(options =>
            options.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http1));
        var app = builder.Build();
        var lifecycle = new RuntimeLifecycleJournal();
        await using var interactiveSessions = new InteractiveSessionManager();
        await using var playwrightSessions = new PlaywrightSessionManager(
            workspaces, logger: app.Logger, sessionClosed: lifecycle.Add);
        app.Use(async (context, next) =>
        {
            if (!context.Request.Headers.TryGetValue("Authorization", out var authorization))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            var suppliedAuthorization = Encoding.UTF8.GetBytes(authorization.ToString());
            if (suppliedAuthorization.Length != expectedAuthorization.Length
                || !CryptographicOperations.FixedTimeEquals(
                    suppliedAuthorization, expectedAuthorization))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.MapGet("/health/live", () => Results.Ok(new { status = "live", runtime = RuntimeIdentity.Current }));
        app.MapGet("/v1/resources", () => Results.Ok(ExecutionResourceBudget.Read() with { Runtime = RuntimeIdentity.Current }));
        app.MapGet("/v1/lifecycle", () => Results.Ok(lifecycle.Read()));
        app.MapPost("/v1/lifecycle/ack", (RuntimeLifecycleAcknowledgement acknowledgement) =>
        {
            try { lifecycle.Acknowledge(acknowledgement.InstanceId, acknowledgement.Through); return Results.NoContent(); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        app.MapPost("/v1/execute", async (
            ExecRuntimeRequest request,
            HttpContext context) =>
        {
            using var executionLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, app.Lifetime.ApplicationStopping);
            try
            {
                Validate(request);
                var workspace = workspaces.EnsureAgentWorkspace(request.AgentId);
                if (request.StdoutRelativePath is null)
                {
                    var result = await ExecTool.ExecuteAsync(
                        request.Command,
                        workspace,
                        TimeSpan.FromSeconds(request.TimeoutSeconds!.Value),
                        executionLifetime.Token,
                        request.ExecutionId,
                        useTrustedLauncher: true);
                    return Results.Ok(result);
                }

                var fileResult = await ExecFileExecution.ExecuteAsync(
                    request.Command,
                    workspace,
                    request.StdoutRelativePath,
                    request.StderrRelativePath!,
                    request.TimeoutSeconds is null
                        ? null
                        : TimeSpan.FromSeconds(request.TimeoutSeconds.Value),
                    executionLifetime.Token,
                    useTrustedLauncher: true);
                return Results.Ok(fileResult);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });
        app.MapPost("/v1/interactive", async (
            InteractiveRuntimeRequest request,
            HttpContext context) =>
        {
            try
            {
                var arguments = ValidateInteractive(request);
                if (request.Action == "close_all")
                    return Results.Ok(new InteractiveCloseResponse(
                        await interactiveSessions.CloseAllAsync()));

                if (request.Action == "list")
                    return Results.Ok(interactiveSessions.List(request.AgentId, request.RunId));
                if (request.Action == "close_run")
                    return Results.Ok(new InteractiveCloseResponse(
                        await interactiveSessions.CloseRunAsync(request.AgentId, request.RunId)));
                if (request.Action == "read")
                    return Results.Ok(await interactiveSessions.ReadAsync(
                        request.AgentId,
                        request.RunId,
                        request.SessionId!.Value,
                        request.Offset!.Value,
                        request.WaitSeconds!.Value,
                        context.RequestAborted));

                var workspace = workspaces.EnsureAgentWorkspace(request.AgentId);
                return Results.Ok(await interactiveSessions.ExecuteAsync(
                    request.AgentId,
                    request.RunId,
                    workspace,
                    arguments!,
                    request.ActiveSessionLimit,
                    context.RequestAborted));
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });
        app.MapPost("/v1/playwright", async (
            PlaywrightRuntimeRequest request,
            HttpContext context) =>
        {
            try
            {
                ValidatePlaywright(request);
                return Results.Ok(await playwrightSessions.ExecuteAsync(
                    request.AgentId,
                    request.ConversationId,
                    request.Arguments,
                    context.RequestAborted));
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        });

        await app.StartAsync();
#pragma warning disable CA1416
        File.SetUnixFileMode(socketPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
#pragma warning restore CA1416
        await app.WaitForShutdownAsync();
    }

    private static void Validate(ExecRuntimeRequest request)
    {
        if (request.AgentId == Guid.Empty)
            throw new ArgumentException("Agent ID is required.");
        if (!ExecTool.IsValidRuntimeCommand(request.Command))
            throw new ArgumentException("Command is missing or exceeds the supported length.");
        if (request.TimeoutSeconds is <= 0 or > RuntimeSettingsDefaults.MaximumBackgroundExecTimeoutSeconds)
            throw new ArgumentException("Execution timeout is outside the supported range.");

        var foreground = request.StdoutRelativePath is null && request.StderrRelativePath is null;
        if (foreground)
        {
            if (request.ExecutionId is null || request.ExecutionId == Guid.Empty
                || request.TimeoutSeconds is null
                || !RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(
                    request.TimeoutSeconds.Value))
                throw new ArgumentException("Foreground execution metadata is incomplete.");
            return;
        }

        if (request.ExecutionId is not null
            || request.StdoutRelativePath is null
            || request.StderrRelativePath is null)
            throw new ArgumentException("File execution metadata is incomplete.");
    }

    internal static ExecInteractiveTool.Arguments? ValidateInteractive(
        InteractiveRuntimeRequest request)
    {
        if (request.Action == "close_all")
            return null;
        if (request.AgentId == Guid.Empty || request.RunId == Guid.Empty)
            throw new ArgumentException("Interactive agent and run IDs are required.");
        if (request.Action is "list" or "close_run")
            return null;
        if (request.Action == "read")
        {
            if (request.SessionId is null || request.SessionId == Guid.Empty
                || request.Offset is < 0 or > ExecInteractiveTool.MaxSessionOutputBytes
                || request.WaitSeconds is < 0 or > ExecInteractiveTool.MaximumWaitSeconds
                || request.Offset is null || request.WaitSeconds is null
                || request.Command is not null || request.Input is not null
                || request.InputHex is not null || request.Raw is not null
                || request.Rows is not null || request.Columns is not null
                || request.ActiveSessionLimit is not null)
                throw new ArgumentException("Interactive read metadata is invalid.");
            return null;
        }

        if (request.Action == "start")
        {
            if (request.ActiveSessionLimit is not int limit
                || !RuntimeSettingsDefaults.IsValidInteractiveSessionLimit(limit))
                throw new ArgumentException("Interactive session limit is invalid.");
        }
        else if (request.ActiveSessionLimit is not null)
        {
            throw new ArgumentException(
                "Interactive session limit is accepted only when starting a session.");
        }

        var serialized = JsonSerializer.Serialize(new
        {
            action = request.Action,
            command = request.Command,
            session_id = request.SessionId,
            input = request.Input,
            input_hex = request.InputHex,
            raw = request.Raw,
            wait_seconds = request.WaitSeconds,
            rows = request.Rows,
            columns = request.Columns
        }, InteractiveJsonOptions);
        if (!ExecInteractiveTool.TryParseArguments(
                serialized, out var arguments, out var error))
            throw new ArgumentException(error);
        return arguments;
    }

    internal static void ValidatePlaywright(PlaywrightRuntimeRequest request)
    {
        if (request.AgentId == Guid.Empty || request.ConversationId == Guid.Empty
            || request.Arguments is null)
            throw new ArgumentException("Playwright agent, conversation, and arguments are required.");

        var serialized = JsonSerializer.Serialize(
            PlaywrightPageTool.ToValidationPayload(request.Arguments));
        if (!PlaywrightPageTool.TryParseArguments(serialized, out var normalized, out var error)
            || !PlaywrightPageTool.Equivalent(normalized!, request.Arguments))
            throw new ArgumentException(error ?? "Playwright runtime arguments are not normalized.");
    }
}

internal sealed record ExecRuntimeRequest(
    Guid AgentId,
    string Command,
    int? TimeoutSeconds,
    Guid? ExecutionId,
    string? StdoutRelativePath,
    string? StderrRelativePath);

internal sealed record ExecFileResult(
    string Status,
    int? ExitCode,
    string? Error,
    long StdoutBytes,
    long StderrBytes);

internal static class ExecFileExecution
{
    internal static async Task<ExecFileResult> ExecuteAsync(
        string command,
        string workspace,
        string stdoutRelativePath,
        string stderrRelativePath,
        TimeSpan? timeout,
        CancellationToken cancellationToken,
        bool useTrustedLauncher)
    {
        // Disable FileStream's user-space buffer so status readers can observe each pipe write
        // while the process is still running. The OS page cache still batches physical I/O.
        using var stdoutParent = WorkspaceFileSystem.OpenParent(
            workspace, stdoutRelativePath, createParents: true);
        using var stderrParent = WorkspaceFileSystem.OpenParent(
            workspace, stderrRelativePath, createParents: true);
        await using var stdout = stdoutParent.CreateNewFile(
            stdoutParent.FileName, bufferSize: 1);
        await using var stderr = stderrParent.CreateNewFile(
            stderrParent.FileName, bufferSize: 1);
        using var process = new Process
        {
            StartInfo = ExecSandbox.BuildStartInfo(workspace, command, useTrustedLauncher),
            EnableRaisingEvents = true
        };
        ExecTool.ApplyEnvironment(process.StartInfo, workspace);
        using var readerShutdown = new CancellationTokenSource();
        using var timeoutSource = timeout is null ? null : new CancellationTokenSource(timeout.Value);
        using var linked = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Start())
            return new ExecFileResult("execution_failed", null, "Process could not be started.", 0, 0);
        var processGroupId = process.Id;
        var stdoutTask = Task.CompletedTask;
        var stderrTask = Task.CompletedTask;

        try
        {
            process.StandardInput.Close();
            stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(
                stdout, readerShutdown.Token);
            stderrTask = process.StandardError.BaseStream.CopyToAsync(
                stderr, readerShutdown.Token);
            await process.WaitForExitAsync(linked.Token);
            if (await ExecTool.TerminateRemainingProcessGroupAsync(processGroupId))
            {
                await ExecTool.FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                await stdout.FlushAsync(CancellationToken.None);
                await stderr.FlushAsync(CancellationToken.None);
                return Result(
                    "execution_failed",
                    null,
                    "Command left background processes running; Harness terminated them.",
                    stdout,
                    stderr);
            }
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (
            timeoutSource?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(
                process, readerShutdown, stdoutTask, stderrTask);
            await stdout.FlushAsync(CancellationToken.None);
            await stderr.FlushAsync(CancellationToken.None);
            return Result(
                "timed_out",
                null,
                $"Background command exceeded the configured {ExecTool.FormatTimeout(timeout!.Value)} timeout.",
                stdout,
                stderr);
        }
        catch (OperationCanceledException)
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(
                process, readerShutdown, stdoutTask, stderrTask);
            throw;
        }
        catch
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(
                process, readerShutdown, stdoutTask, stderrTask);
            throw;
        }

        return Result(
            process.ExitCode == 0 ? "succeeded" : "failed",
            process.ExitCode,
            null,
            stdout,
            stderr);
    }

    private static ExecFileResult Result(
        string status,
        int? exitCode,
        string? error,
        FileStream stdout,
        FileStream stderr) =>
        new(status, exitCode, error, stdout.Length, stderr.Length);

}
