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
    ExecFileFence? FileExecutionFence => null;
    Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token) =>
        Task.FromResult(new ExecFileControlResult(new(Guid.Empty, 0), false, Error: "Runtime does not implement confirmed background settlement."));
    Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
        Task.FromResult(new ExecFileControlResult(fence, false, id, "Runtime does not implement confirmed background cancellation."));
    Task<ExecFileResult> ExecuteBackgroundAsync(Guid agentId, Guid executionId, ExecFileFence fence,
        string command, string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token) =>
        throw new NotSupportedException("Runtime does not implement fenced background execution; no command was sent.");
    // Optional metadata; older/test runtimes must not substitute host resources.
    Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ExecutionResourceBudget.Unknown);

    Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken) =>
        Task.FromResult<RuntimeLifecycleSnapshot?>(null);

    Task AcknowledgeLifecycleAsync(Guid instanceId, long through, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task<ExecTool.ExecResult> ExecuteAsync(
        Guid agentId,
        Guid runId,
        string command,
        TimeSpan timeout,
        Guid executionId,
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
    private ExecFileFence? _fileFence;
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    internal static readonly TimeSpan MetadataResponseTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RuntimeResponseGrace = TimeSpan.FromSeconds(20);
    // Native registry joins allow 20s, plus 5s to observe their receipt. Startup
    // additionally permits 10s of socket availability polling and a 5s snapshot.
    internal static readonly TimeSpan FileControlResponseTimeout = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan RecoveryResponseTimeout = TimeSpan.FromSeconds(40);
    internal static readonly TimeSpan ScopeCloseResponseTimeout = TimeSpan.FromSeconds(35);
    internal const int MaximumFileControlResponseBytes = 4096;
    internal const int MaximumRuntimeResponseBytes = 1_048_576;
    private static readonly JsonSerializerOptions RuntimeJson = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    private static readonly UTF8Encoding FileControlUtf8 = new(false, true);
    public ExecFileFence? FileExecutionFence => Volatile.Read(ref _fileFence);

    public async Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token)
        => await WithinDeadlineAsync(RecoverFileExecutionsCoreAsync, RecoveryResponseTimeout, token);

    private async Task<ExecFileControlResult> RecoverFileExecutionsCoreAsync(CancellationToken token)
    {
        Volatile.Write(ref _fileFence, null);
        await EnsureTokenAsync(token);
        using var response = await GetFileRuntimeStateAsync(token);
        var state = await ReadFileControlAsync<ExecFileRuntimeState>(response, token);
        if (state.Fence is null || state.Fence.RuntimeInstanceId == Guid.Empty || state.Fence.Generation < 0
            || state.Fence.Generation == long.MaxValue || state.Capacity is < 1 or > 65_536
            || state.Occupied is < 0 or > TrackedFileExecutionRegistry.MaximumOccupied
            || state.Retained < state.Occupied || state.Retained > state.Capacity)
            throw new JsonException("Background runtime state is outside its supported bounds.");
        var proof = await PostFileControlAsync<ExecFileControlResult>("v1/file-executions/reset", new ExecFileControlRequest(state.Fence), token);
        if (proof.Fence is null || proof.Fence.RuntimeInstanceId != state.Fence.RuntimeInstanceId || proof.ExecutionId is not null
            || (state.Resetting ? proof.Fence.Generation < state.Fence.Generation : proof.Fence.Generation != state.Fence.Generation + 1)
            || proof.Fence.Generation > state.Fence.Generation + 1)
            throw new JsonException("Background recovery proof does not match its runtime/generation.");
        if (proof.SettlementConfirmed) Volatile.Write(ref _fileFence, proof.Fence);
        return proof;
    }

    private async Task<HttpResponseMessage> GetFileRuntimeStateAsync(CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await _client.GetAsync("v1/file-executions/state", HttpCompletionOption.ResponseHeadersRead, token);
            }
            catch (HttpRequestException) when (attempt < 40)
            {
                // Startup availability only. No malformed/status reply or
                // mutating reset/dispatch/cancel request is retried.
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
        }
    }

    public async Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token)
    {
        var proof = await WithinDeadlineAsync(
            deadline => PostFileControlAsync<ExecFileControlResult>("v1/file-executions/cancel", new ExecFileControlRequest(fence, id), deadline),
            FileControlResponseTimeout, token);
        if (proof.Fence != fence || proof.ExecutionId != id)
            throw new JsonException("Background cancellation proof does not match its execution fence.");
        return proof;
    }

    public async Task<ExecFileResult> ExecuteBackgroundAsync(Guid agentId, Guid executionId, ExecFileFence fence,
        string command, string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token)
    {
        var seconds = timeout is null ? (int?)null : checked((int)Math.Ceiling(timeout.Value.TotalSeconds));
        var request = new ExecRuntimeRequest(agentId, command, seconds, executionId, stdoutPath, stderrPath, fence);
        // Unlimited services intentionally keep observing until their owner is
        // cancelled. Finite jobs cannot hold a worker on a stalled reply forever.
        var result = seconds is null
            ? await PostFileControlAsync<ExecFileResult>("v1/execute", request, token)
            : await WithinDeadlineAsync(deadline => PostFileControlAsync<ExecFileResult>("v1/execute", request, deadline),
                TimeSpan.FromSeconds(seconds.Value) + RuntimeResponseGrace, token);
        if (result.Fence != fence || result.ExecutionId != executionId || result.StdoutBytes < 0 || result.StderrBytes < 0
            || result.Status is not ("succeeded" or "failed" or "cancelled" or "timed_out" or "execution_failed")
            || (result.Status is "succeeded" or "failed") != (result.ExitCode is not null)
            || result.Status == "succeeded" && result.ExitCode != 0 || result.Status == "failed" && result.ExitCode == 0)
            throw new JsonException("Background execution result has an invalid identity or result contract.");
        return result;
    }

    private async Task<T> PostFileControlAsync<T>(string path, object request, CancellationToken token)
    {
        await EnsureTokenAsync(token);
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(request) };
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        return await ReadFileControlAsync<T>(response, token);
    }

    private static async Task<T> ReadFileControlAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Background runtime control returned HTTP {(int)response.StatusCode}; no replay or settlement is being claimed.");
        if (response.Content.Headers.ContentLength > MaximumFileControlResponseBytes)
            throw new JsonException("Background runtime control response exceeded its byte limit.");
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[MaximumFileControlResponseBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length), token);
            if (read == 0) break;
            length += read;
        }
        if (length > MaximumFileControlResponseBytes)
            throw new JsonException("Background runtime control response exceeded its byte limit.");
        string json;
        try { json = FileControlUtf8.GetString(bytes, 0, length); }
        catch (DecoderFallbackException) { throw new JsonException("Background runtime control response is not valid UTF-8."); }
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        ValidateFileControlProperties(document.RootElement);
        string[] required = typeof(T) == typeof(ExecFileRuntimeState)
            ? ["fence", "resetting", "occupied", "retained", "capacity"]
            : typeof(T) == typeof(ExecFileControlResult) ? ["fence", "settlementConfirmed"]
            : ["status", "stdoutBytes", "stderrBytes", "processSettlementConfirmed", "outputDrainConfirmed", "fence", "executionId"];
        foreach (var name in required) RequireFileControlProperty(document.RootElement, name);
        var fence = RequireFileControlProperty(document.RootElement, "fence");
        RequireFileControlProperty(fence, "runtimeInstanceId");
        RequireFileControlProperty(fence, "generation");
        return document.RootElement.Deserialize<T>(RuntimeJson)
            ?? throw new JsonException("Background runtime control response is null.");
    }

    private static JsonElement RequireFileControlProperty(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new JsonException("Background runtime control response is missing required metadata.");
    }

    private static void ValidateFileControlProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException("Background runtime control response contains duplicate metadata.");
                ValidateFileControlProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateFileControlProperties(item);
    }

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
            MaxResponseContentBufferSize = MaximumRuntimeResponseBytes
        };
    }

    internal ExecRuntimeClient(HttpClient client, string tokenPath, TimeProvider? timeProvider = null)
    {
        _client = client;
        _tokenPath = tokenPath;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken)
    {
        // No readiness polling: this optional snapshot has its own short caller deadline.
        await EnsureTokenAsync(cancellationToken);
        using var response = await _client.GetAsync("v1/resources",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4_096, cancellationToken);
        var budget = await response.Content.ReadFromJsonAsync<ExecutionResourceBudget>(RuntimeJson, cancellationToken)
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
        var snapshot = await response.Content.ReadFromJsonAsync<RuntimeLifecycleSnapshot>(RuntimeJson, cancellationToken);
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

    public async Task<ExecTool.ExecResult> ExecuteAsync(
        Guid agentId,
        Guid runId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        CancellationToken cancellationToken)
    {
        var fence = FileExecutionFence ?? throw new ForegroundSettlementException(
            "Foreground execution is unavailable until fenced runtime recovery completes; no command was sent.");
        try
        {
            var result = await PostWithinDeadlineAsync<ExecTool.ExecResult>("v1/execute", new ExecRuntimeRequest(
                agentId, command, checked((int)Math.Ceiling(timeout.TotalSeconds)),
                executionId, null, null, fence, runId),
                TimeSpan.FromSeconds(Math.Ceiling(timeout.TotalSeconds)) + RuntimeResponseGrace, cancellationToken);
            if (result.Fence != fence || result.ExecutionId != executionId
                || !result.ProcessSettlementConfirmed
                || result.Status is not ("succeeded" or "failed" or "cancelled" or "timed_out" or "execution_failed")
                || result.Stdout is null || result.Stderr is null
                || !TextBounds.IsPersistable(result.Stdout) || !TextBounds.IsPersistable(result.Stderr)
                || Encoding.UTF8.GetByteCount(result.Stdout) > ExecTool.MaxOutputBytes
                || Encoding.UTF8.GetByteCount(result.Stderr) > ExecTool.MaxOutputBytes
                || result.StdoutByteCount < 0 || result.StderrByteCount < 0
                || (result.Status is "succeeded" or "failed") != (result.ExitCode is not null)
                || result.Status == "succeeded" && result.ExitCode != 0 || result.Status == "failed" && result.ExitCode == 0)
                throw new JsonException("Foreground execution did not return a valid owned settlement receipt.");
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException
            or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            // The request may have reached the runtime. Stop this run; its finally
            // path closes/fences/joins the exact scope before releasing execution.
            throw new ForegroundSettlementException(
                "Foreground execution acknowledgement or settlement is uncertain; stop this run and join its owned scope. No command was replayed.", exception);
        }
    }

    public Task<InteractiveResult> ExecuteInteractiveAsync(
        Guid agentId,
        Guid runId,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken)
    {
        var fence = arguments.Action == "start"
            ? FileExecutionFence ?? throw new InvalidOperationException(
                "Interactive execution is unavailable until fenced runtime recovery completes; no command was sent.")
            : null;
        return PostWithinDeadlineAsync<InteractiveResult>("v1/interactive", new InteractiveRuntimeRequest(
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
            activeSessionLimit, fence), TimeSpan.FromSeconds(arguments.WaitSeconds) + RuntimeResponseGrace, cancellationToken);
    }

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken) =>
        PostWithinDeadlineAsync<PlaywrightPageResult>("v1/playwright", new PlaywrightRuntimeRequest(
            agentId, conversationId, arguments), PlaywrightPageTool.Timeout + RuntimeResponseGrace, cancellationToken);

    public Task<InteractiveResult> ReadInteractiveAsync(
        Guid agentId,
        Guid runId,
        Guid sessionId,
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken) =>
        PostWithinDeadlineAsync<InteractiveResult>("v1/interactive", new InteractiveRuntimeRequest(
            "read", agentId, runId, null, sessionId, null, null, null,
            offset, waitSeconds, null, null, null),
            TimeSpan.FromSeconds(waitSeconds) + MetadataResponseTimeout, cancellationToken,
            waitForAvailability: false);

    public async Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken) =>
        await PostWithinDeadlineAsync<InteractiveSessionSummary[]>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "list", agentId, runId, null, null, null, null, null,
                null, null, null, null, null),
            MetadataResponseTimeout, cancellationToken);

    public async Task CloseInteractiveSessionsAsync(
        Guid agentId,
        Guid runId,
        CancellationToken cancellationToken) =>
        ValidateCloseResponse(await PostWithinDeadlineAsync<InteractiveCloseResponse>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "close_run", agentId, runId, null, null, null, null, null,
                null, null, null, null, null),
            ScopeCloseResponseTimeout, cancellationToken));

    public async Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        ValidateCloseResponse(await PostWithinDeadlineAsync<InteractiveCloseResponse>(
            "v1/interactive",
            new InteractiveRuntimeRequest(
                "close_all", Guid.Empty, Guid.Empty, null, null, null, null, null,
                null, null, null, null, null),
            ScopeCloseResponseTimeout, cancellationToken));

    private static void ValidateCloseResponse(InteractiveCloseResponse response)
    {
        if (response.Closed is < 0 or > ExecInteractiveTool.MaxTotalSessions)
            throw new JsonException("Execution runtime returned invalid interactive cleanup metadata.");
        if (!response.ForegroundSettlementConfirmed || response.ForegroundClosed is < 0 or > 65_536)
            throw new JsonException("Execution runtime did not confirm foreground scope settlement.");
    }

    private Task<T> PostWithinDeadlineAsync<T>(string path, object request, TimeSpan budget,
        CancellationToken caller, bool waitForAvailability = true)
        => WithinDeadlineAsync(token => PostJsonAsync<T>(path, request, token, waitForAvailability), budget, caller);

    private async Task<T> WithinDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, TimeSpan budget,
        CancellationToken caller)
    {
        using var deadline = new CancellationTokenSource(budget, _timeProvider);
        using var owned = new OwnedCancellationSignal(deadline.Token, caller);
        try { return await operation(owned.Token); }
        catch (OperationCanceledException exception) when (caller.IsCancellationRequested)
        { throw new OperationCanceledException(exception.Message, exception, caller); }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            // A POST may have reached its owner. Cancellation bounds transport
            // observation; it neither proves absence of effects nor replays them.
            throw new TimeoutException("Execution runtime reply exceeded its operation/transport deadline. The request may have been received; no action was replayed or settlement inferred.", exception);
        }
    }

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
        // Enforce the private wire bound even with an injected HttpClient. More
        // importantly, duplicate case aliases cannot turn conflicting cleanup
        // metadata into last-property-wins proof of physical settlement.
        await response.Content.LoadIntoBufferAsync(MaximumRuntimeResponseBytes, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            if (detail.Length > ExecTool.MaxErrorLength) detail = detail[..ExecTool.MaxErrorLength];
            throw new InvalidOperationException(
                $"Execution runtime returned HTTP {(int)response.StatusCode}: {detail}");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        ValidateFileControlProperties(document.RootElement);
        return document.RootElement.Deserialize<T>(RuntimeJson)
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
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
        builder.WebHost.ConfigureKestrel(options =>
            options.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http1));
        var app = builder.Build();
        if (Environment.ProcessId != 1)
            throw new InvalidOperationException("The isolated execution runtime must own PID 1 of its container lifetime.");
        ExecSandbox.ProtectRuntimeOwner();
        FileProcessOwner.InitializeProofRoot();
        await using var fileExecutions = new TrackedFileExecutionRegistry(RuntimeIdentity.Current.InstanceId);
        var lifecycle = new RuntimeLifecycleJournal();
        await using var interactiveSessions = new InteractiveSessionManager(fileExecutions);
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
            try
            {
                Validate(request);
                var workspace = workspaces.EnsureAgentWorkspace(request.AgentId);
                if (request.StdoutRelativePath is null)
                {
                    ExecTool.ExecResult? foreground = null;
                    var receipt = await fileExecutions.DispatchAsync(request.FileFence!, request.ExecutionId!.Value,
                        async (owner, token) =>
                        {
                            foreground = await ExecTool.ExecuteAsync(request.Command, workspace,
                                TimeSpan.FromSeconds(request.TimeoutSeconds!.Value), token, request.ExecutionId,
                                useTrustedLauncher: true, processOwner: owner);
                            return new ExecFileResult(foreground.Status, foreground.ExitCode, foreground.Error,
                                foreground.StdoutByteCount, foreground.StderrByteCount);
                        }, app.Lifetime.ApplicationStopping,
                        new ForegroundExecutionScope(request.AgentId, request.RunId!.Value), context.RequestAborted);
                    foreground ??= new(receipt.Status, "", "", receipt.ExitCode, receipt.Error);
                    return Results.Ok(foreground with
                    {
                        Status = receipt.Status,
                        ExitCode = receipt.ExitCode,
                        Error = receipt.Error,
                        ProcessSettlementConfirmed = receipt.ProcessSettlementConfirmed,
                        Fence = receipt.Fence,
                        ExecutionId = receipt.ExecutionId
                    });
                }

                if (request.FileFence is null || request.ExecutionId is null || request.ExecutionId == Guid.Empty)
                    return Results.BadRequest(new { error = "Tracked file execution requires a runtime fence and execution ID." });
                var fileResult = await fileExecutions.DispatchAsync(request.FileFence, request.ExecutionId.Value,
                    (owner, token) => ExecFileExecution.ExecuteAsync(request.Command, workspace,
                        request.StdoutRelativePath, request.StderrRelativePath!,
                        request.TimeoutSeconds is null ? null : TimeSpan.FromSeconds(request.TimeoutSeconds.Value),
                        token, useTrustedLauncher: true, processOwner: owner), app.Lifetime.ApplicationStopping);
                return Results.Ok(fileResult);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (InvalidOperationException exception)
            { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapGet("/v1/file-executions/state", () => Results.Ok(fileExecutions.State()));
        app.MapPost("/v1/file-executions/reset", async (ExecFileControlRequest request, HttpContext context) =>
        {
            try
            {
                var recovery = await fileExecutions.ResetAsync(request.Fence, context.RequestAborted);
                if (recovery.SettlementConfirmed)
                {
                    // Advance the generation before the final PTY snapshot, and
                    // join starts admitted before that cutover before publishing
                    // its proof. Independent startup workers must not leave a
                    // PTY admitted between their first close-all and this reset.
                    await interactiveSessions.CloseAllAsync();
                }
                return Results.Ok(recovery);
            }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/file-executions/cancel", async (ExecFileControlRequest request, HttpContext context) =>
        {
            if (request.ExecutionId is not { } id || id == Guid.Empty) return Results.BadRequest();
            try { return Results.Ok(await fileExecutions.CancelAndJoinAsync(request.Fence, id, context.RequestAborted)); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/file-executions/query", (ExecFileControlRequest request) =>
        {
            if (request.ExecutionId is not { } id || id == Guid.Empty) return Results.BadRequest();
            try { return Results.Ok(fileExecutions.Query(request.Fence, id)); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/interactive", async (
            InteractiveRuntimeRequest request,
            HttpContext context) =>
        {
            try
            {
                var arguments = ValidateInteractive(request);
                if (request.Action == "close_all")
                {
                    var foreground = fileExecutions.CloseAllForegroundAsync(context.RequestAborted);
                    var interactive = interactiveSessions.CloseAllAsync();
                    await Task.WhenAll(foreground, interactive);
                    return Results.Ok(new InteractiveCloseResponse(interactive.Result, foreground.Result, true));
                }

                if (request.Action == "list")
                    return Results.Ok(interactiveSessions.List(request.AgentId, request.RunId));
                if (request.Action == "close_run")
                {
                    var foreground = fileExecutions.CloseForegroundScopeAsync(request.AgentId, request.RunId, context.RequestAborted);
                    var interactive = interactiveSessions.CloseRunAsync(request.AgentId, request.RunId);
                    await Task.WhenAll(foreground, interactive);
                    return Results.Ok(new InteractiveCloseResponse(
                        interactive.Result, foreground.Result, true));
                }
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
                    context.RequestAborted, request.FileFence));
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = exception.Message });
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
            if (request.FileFence is null || request.FileFence.RuntimeInstanceId == Guid.Empty || request.FileFence.Generation < 0
                || request.RunId is null || request.RunId == Guid.Empty
                || request.ExecutionId is null || request.ExecutionId == Guid.Empty
                || request.TimeoutSeconds is null
                || !RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(
                    request.TimeoutSeconds.Value))
                throw new ArgumentException("Foreground execution metadata is incomplete.");
            return;
        }

        if (request.ExecutionId is null || request.ExecutionId == Guid.Empty || request.FileFence is null
            || request.FileFence.RuntimeInstanceId == Guid.Empty || request.FileFence.Generation < 0
            || request.StdoutRelativePath is null
            || request.StderrRelativePath is null)
            throw new ArgumentException("File execution metadata is incomplete.");
        if (request.StdoutRelativePath.Length > 256 || request.StderrRelativePath.Length > 256)
            throw new ArgumentException("Tracked output paths exceed the supported length.");
        var pieces = request.StdoutRelativePath.Split('/');
        if (pieces.Length != 5
            || pieces[0] != ".harness" || pieces[1] != "exec-jobs" || pieces[4] != "stdout.log"
            || !Guid.TryParseExact(pieces[2], "D", out _) || !Guid.TryParseExact(pieces[3], "D", out var job)
            || job != request.ExecutionId
            || request.StderrRelativePath != request.StdoutRelativePath[..^10] + "stderr.log")
            throw new ArgumentException("Tracked output paths must match the execution ID and generated job log layout.");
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
            if (request.FileFence is not { RuntimeInstanceId: var instance, Generation: >= 0 }
                || instance == Guid.Empty)
                throw new ArgumentException("Interactive start requires a current runtime/generation fence.");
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
    string? StderrRelativePath,
    ExecFileFence? FileFence = null,
    Guid? RunId = null);

internal sealed class ForegroundSettlementException(string message, Exception? inner = null)
    : Exception(message, inner);

internal sealed record ExecFileResult(
    string Status,
    int? ExitCode,
    string? Error,
    long StdoutBytes,
    long StderrBytes,
    bool ProcessSettlementConfirmed = false,
    ExecFileFence? Fence = null,
    Guid? ExecutionId = null,
    bool OutputDrainConfirmed = false);

internal static class ExecFileExecution
{
    internal static async Task<ExecFileResult> ExecuteAsync(
        string command,
        string workspace,
        string stdoutRelativePath,
        string stderrRelativePath,
        TimeSpan? timeout,
        CancellationToken cancellationToken,
        bool useTrustedLauncher,
        FileProcessOwner? processOwner = null)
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
        var process = new Process
        {
            EnableRaisingEvents = true
        };
        using var localOwner = processOwner is null ? new FileProcessOwner() : null;
        var owner = processOwner ?? localOwner!;
        var proofPath = owner.Prepare(process, useTrustedLauncher);
        process.StartInfo = ExecSandbox.BuildStartInfo(workspace, command, useTrustedLauncher, proofPath);
        ExecTool.ApplyEnvironment(process.StartInfo, workspace);
        using var readerShutdown = new CancellationTokenSource();
        using var timeoutSource = timeout is null ? null : new CancellationTokenSource(timeout.Value);
        using var linked = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        cancellationToken.ThrowIfCancellationRequested();
        owner.Starting();
        var started = process.Start();
        owner.Started(started);
        if (!started)
            return new ExecFileResult("execution_failed", null, "Process could not be started.", 0, 0, true);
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
            if (useTrustedLauncher && !owner.ConfirmSettlement())
            {
                await ExecTool.FinishReadersBestEffortAsync(process, readerShutdown, stdoutTask, stderrTask);
                await stdout.FlushAsync(CancellationToken.None);
                await stderr.FlushAsync(CancellationToken.None);
                return Result("execution_failed", null,
                    "Trusted supervisor exited without protected process-settlement proof. Owned children remain unconfirmed; controlled isolated-runtime recovery is required. No command was replayed.",
                    stdout, stderr, owner, stdoutTask.IsCompletedSuccessfully && stderrTask.IsCompletedSuccessfully);
            }
            if (await ExecTool.TerminateRemainingProcessGroupAsync(processGroupId))
            {
                await ExecTool.FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                await stdout.FlushAsync(CancellationToken.None);
                await stderr.FlushAsync(CancellationToken.None);
                return Result(
                    "execution_failed",
                    null,
                    "Command left background processes running; Harness terminated them. A background job " +
                    "ends when its command exits, so keep the long-running process in the foreground of the " +
                    "command (for example `exec node server.js`, not `node server.js &`).",
                    stdout,
                    stderr, owner, stdoutTask.IsCompletedSuccessfully && stderrTask.IsCompletedSuccessfully);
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
                stderr, owner, stdoutTask.IsCompletedSuccessfully && stderrTask.IsCompletedSuccessfully);
        }
        catch (OperationCanceledException)
        {
            await ExecTool.TerminateExecutionAsync(process, processGroupId, useTrustedLauncher);
            await ExecTool.FinishReadersBestEffortAsync(
                process, readerShutdown, stdoutTask, stderrTask);
            await stdout.FlushAsync(CancellationToken.None);
            await stderr.FlushAsync(CancellationToken.None);
            return Result("cancelled", null, "Background command was cancelled.", stdout, stderr, owner,
                stdoutTask.IsCompletedSuccessfully && stderrTask.IsCompletedSuccessfully);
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
            stderr, owner, stdoutTask.IsCompletedSuccessfully && stderrTask.IsCompletedSuccessfully);
    }

    private static ExecFileResult Result(
        string status,
        int? exitCode,
        string? error,
        FileStream stdout,
        FileStream stderr, FileProcessOwner owner, bool outputDrained) =>
        new(status, exitCode, error, stdout.Length, stderr.Length, owner.ConfirmSettlement(), OutputDrainConfirmed: outputDrained);

}
