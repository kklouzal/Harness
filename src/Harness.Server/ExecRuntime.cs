using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

internal sealed class PlaywrightCleanupUnavailableException(string message, Exception? failure = null)
    : IOException(message, failure);

internal interface IExecRuntime
{
    ExecFileFence? FileExecutionFence => null;
    Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token) =>
        Task.FromResult(new ExecFileControlResult(new(Guid.Empty, 0), false, Error: "Runtime does not implement confirmed background settlement."));
    Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
        Task.FromResult(new ExecFileControlResult(fence, false, id, "Runtime does not implement confirmed background cancellation."));
    Task<ExecFileResult> ExecuteBackgroundAsync(ExecRootDescriptor root, Guid executionId, ExecFileFence fence,
        string command, string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token) =>
        throw new NotSupportedException("Runtime does not implement fenced background execution; no command was sent.");
    Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token) =>
        throw new NotSupportedException("Runtime does not implement sandboxed git execution; no command was sent.");
    // One compression attempt in the owner's execution container, under its own launcher root (companion specification 16.3).
    Task<MediaCompressionOutcome> CompressMediaAsync(MediaCompressionAttempt attempt, CancellationToken token) =>
        throw new NotSupportedException("Runtime does not implement media compression; nothing was run.");
    // Optional metadata; older/test runtimes must not substitute host resources.
    Task<ExecutionResourceBudget> GetResourceBudgetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ExecutionResourceBudget.Unknown);
    Task<ExecutionPressure?> GetExecutionPressureAsync(CancellationToken cancellationToken) =>
        Task.FromResult<ExecutionPressure?>(null);

    /// <summary>What pins the Pod: tracked executions (compressions among them), terminals and browsers still alive.</summary>
    Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ExecLiveWork(0, 0, 0));

    /// <summary>How full the generation's execution registry is; null when this runtime keeps none.</summary>
    Task<ExecFileRuntimeState?> GetFileExecutionStateAsync(CancellationToken cancellationToken) =>
        Task.FromResult<ExecFileRuntimeState?>(null);

    /// <summary>The started runtime itself, so a deadline that follows (an SSH connect) does not include a cold start.</summary>
    Task<IExecRuntime> ReadyAsync(CancellationToken cancellationToken) => Task.FromResult(this);

    /// <summary>A raw TCP connection made from this runtime's network (TcpRelay); the caller owns the stream.</summary>
    Task<(Stream? Stream, TcpRelay.Failure? Failure)> OpenTcpRelayAsync(string host, int port, TimeSpan connectTimeout,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Runtime does not implement TCP relays; nothing was connected.");

    Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken) =>
        Task.FromResult<RuntimeLifecycleSnapshot?>(null);

    Task AcknowledgeLifecycleAsync(Guid instanceId, long through, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task<ExecTool.ExecResult> ExecuteAsync(
        ExecRootDescriptor root,
        Guid runId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        CancellationToken cancellationToken,
        int maximumOutputBytes = ExecTool.MaxOutputBytes);

    /// <summary>
    /// A command that can move to the background while it runs: <paramref name="request"/> ends it, first for its run and after
    /// the move for the job. A runtime without the move only ever runs it in the foreground.
    /// </summary>
    Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
        ForegroundRequest request, int maximumOutputBytes) =>
        ExecuteAsync(root, runId, command, timeout, executionId, request.Token, maximumOutputBytes);

    /// <summary>Null when the runtime cannot move a running command (an owner Pod of the previous release).</summary>
    Task<ExecFileMoveResult?> MoveToBackgroundAsync(ExecFileMoveRequest move, CancellationToken token) =>
        Task.FromResult<ExecFileMoveResult?>(null);

    // The root selects where a started command runs; the root's agent is the
    // session scope for every action (only "start" sends the descriptor).
    Task<InteractiveResult> ExecuteInteractiveAsync(
        ExecRootDescriptor root,
        Guid runId,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken);

    // Starts the one PTY of a non-run scope (a user's coding terminal, docs/coding.md) with
    // window retention. Other actions use the ordinary interactive calls with the scope ID.
    Task<InteractiveResult> StartWindowedInteractiveAsync(
        ExecRootDescriptor root,
        Guid scopeId,
        string command,
        int rows,
        int columns,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Runtime does not implement window-retained terminals; no command was sent.");

    Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId,
        Guid runId,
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

    Task<PlaywrightScopeCloseResult> ClosePlaywrightSessionsAsync(
        Guid agentId, Guid? conversationId, PlaywrightOwnershipCatalog expectedCatalog,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Runtime does not implement managed browser scope settlement; no cleanup was requested.");

    Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("Runtime does not implement a current managed browser ownership catalogue.");

    // Language-server control (LanguageServerEndpoints); replies are bounded like every runtime reply.
    Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Runtime does not implement language-server control; nothing was sent.");
}

internal sealed record ExecLiveWork(int TrackedExecutions, int InteractiveSessions, int BrowserSessions)
{
    internal bool HasLiveWork => TrackedExecutions > 0 || InteractiveSessions > 0 || BrowserSessions > 0;
}

/// <summary>One compression attempt on the wire: under the generation's fence, joined and counted like any other execution.</summary>
internal sealed record MediaCompressionRuntimeRequest(MediaCompressionAttempt Attempt, ExecFileFence FileFence, Guid ExecutionId);

/// <summary>The exact identity a generation's component proves after authenticating.</summary>
internal sealed record ExecRuntimeIdentity(Guid Owner, Guid Generation, string PodUid, int Protocol, RuntimeIdentity Runtime);

internal sealed class ExecRuntimeClient : IExecRuntime, IDisposable
{
    // 4: GET /v1/tcp-relay (SSH hosts, docs/design/ssh-implementation.md).
    internal const int ControlProtocolVersion = 4;
    internal const string DefaultSocketPath = "/run/harness-exec/runtime.sock";
    internal const string DefaultTokenPath = "/run/harness-exec/token";
    private readonly HttpClient _client;
    private readonly string _tokenPath;
    private readonly string? _socketPath;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private volatile bool _tokenLoaded;
    private ExecFileFence? _fileFence;
    private long _requestNumber;
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    internal static readonly TimeSpan MetadataResponseTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RuntimeResponseGrace = TimeSpan.FromSeconds(20);
    // Native registry joins allow 20s, plus 5s to observe their receipt. Recovery
    // additionally reads a state snapshot first, within the same 40s.
    internal static readonly TimeSpan FileControlResponseTimeout = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan RecoveryResponseTimeout = TimeSpan.FromSeconds(40);
    internal static readonly TimeSpan ScopeCloseResponseTimeout = TimeSpan.FromSeconds(35);
    internal const int MaximumFileControlResponseBytes = 4096;
    // Identity and live-work replies are a few hundred bytes.
    internal const int MaximumMetadataResponseBytes = 4096;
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
        // Not retried: a generation is admitted only after it proved its identity over this socket, so a refusal
        // here means the component ended, which no wait can change.
        var state = await ReadFileExecutionStateAsync(token);
        var proof = await PostFileControlAsync<ExecFileControlResult>("v1/file-executions/reset", new ExecFileControlRequest(state.Fence), token);
        if (proof.Fence is null || proof.Fence.RuntimeInstanceId != state.Fence.RuntimeInstanceId || proof.ExecutionId is not null
            || (state.Resetting ? proof.Fence.Generation < state.Fence.Generation : proof.Fence.Generation != state.Fence.Generation + 1)
            || proof.Fence.Generation > state.Fence.Generation + 1)
            throw new JsonException("Background recovery proof does not match its runtime/generation.");
        if (proof.SettlementConfirmed) Volatile.Write(ref _fileFence, proof.Fence);
        return proof;
    }

    public async Task<ExecFileRuntimeState?> GetFileExecutionStateAsync(CancellationToken cancellationToken) =>
        await WithinDeadlineAsync(ReadFileExecutionStateAsync, MetadataResponseTimeout, cancellationToken);

    private async Task<ExecFileRuntimeState> ReadFileExecutionStateAsync(CancellationToken token)
    {
        await EnsureTokenAsync(token);
        using var response = await _client.GetAsync("v1/file-executions/state", HttpCompletionOption.ResponseHeadersRead, token);
        var state = await ReadFileControlAsync<ExecFileRuntimeState>(response, token);
        if (state.Fence is null || state.Fence.RuntimeInstanceId == Guid.Empty || state.Fence.Generation < 0
            || state.Fence.Generation == long.MaxValue || state.Capacity is < 1 or > 65_536
            || state.Occupied is < 0 or > TrackedFileExecutionRegistry.MaximumOccupied
            || state.Retained < state.Occupied || state.Retained > state.Capacity)
            throw new JsonException("Background runtime state is outside its supported bounds.");
        return state;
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

    // A move only opens two files. Its reply can also wait for a command that is still starting.
    internal static readonly TimeSpan MoveResponseTimeout = TimeSpan.FromSeconds(15);

    public async Task<ExecFileMoveResult?> MoveToBackgroundAsync(ExecFileMoveRequest move, CancellationToken token)
    {
        var result = await WithinDeadlineAsync(async deadline =>
        {
            await EnsureTokenAsync(deadline);
            using var message = NumberedPost("v1/file-executions/move", move);
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline);
            if (response.StatusCode == HttpStatusCode.NotFound) return null; // An owner Pod of the previous release.
            return await ReadFileControlAsync<ExecFileMoveResult>(response, deadline);
        }, MoveResponseTimeout, token);
        if (result is not null && (result.Fence != move.Fence || result.ExecutionId != move.ExecutionId
            || result.Outcome is not (ExecFileMoveResult.Moved or ExecFileMoveResult.NotRunning or ExecFileMoveResult.Refused)))
            throw new JsonException("The reply to a move does not match its execution.");
        return result;
    }

    public async Task<ExecFileResult> ExecuteBackgroundAsync(ExecRootDescriptor root, Guid executionId, ExecFileFence fence,
        string command, string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token)
    {
        var seconds = timeout is null ? (int?)null : checked((int)Math.Ceiling(timeout.Value.TotalSeconds));
        var request = new ExecRuntimeRequest(root, command, seconds, executionId, stdoutPath, stderrPath, fence);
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
        using var message = NumberedPost(path, request);
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        return await ReadFileControlAsync<T>(response, token);
    }

    // Numbered once, as it is issued: the runtime forgets an execution only by refusing every request issued before it
    // (TrackedFileExecutionRegistry). Without a confirmed generation there is nothing to order.
    private HttpRequestMessage NumberedPost(string path, object request)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(request) };
        if (FileExecutionFence is { } fence)
            message.Headers.Add(ExecRequestNumber.Header, new ExecRequestNumber(fence.Generation, Interlocked.Increment(ref _requestNumber)).ToString());
        return message;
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
            : typeof(T) == typeof(ExecFileMoveResult) ? ["fence", "executionId", "outcome"]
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
                if (string.Equals(RuntimePropertyName(property), name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new JsonException("Background runtime control response is missing required metadata.");
    }

    private static string RuntimePropertyName(JsonProperty property)
    {
        try { return property.Name; }
        catch (InvalidOperationException failure) when (failure is not ObjectDisposedException)
        {
            // JsonDocument defers escaped UTF-16 name decoding until this
            // getter. Invalid wire text is a JSON boundary failure; a disposed
            // document still indicates an owner/lifetime programming error.
            throw new JsonException("Runtime control metadata contains an invalid Unicode property name.", failure);
        }
    }

    private static void ValidateFileControlProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(RuntimePropertyName(property))) throw new JsonException("Background runtime control response contains duplicate metadata.");
                ValidateFileControlProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateFileControlProperties(item);
    }

    /// <summary>One generation's runtime: its exact socket and token, for that generation's lifetime.</summary>
    internal ExecRuntimeClient(string socketPath, string tokenPath)
    {
        _tokenPath = tokenPath;
        _socketPath = socketPath;
        _client = new HttpClient(UnixSocketHttp.Handler(socketPath))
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

    // The idle review reads this under the owner's gate, and every owner's review waits for it: bounded like other metadata.
    public Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken) =>
        GetMetadataAsync<ExecLiveWork>("v1/live-work", "live-work state", cancellationToken);

    public async Task<(Stream? Stream, TcpRelay.Failure? Failure)> OpenTcpRelayAsync(string host, int port, TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        if (_socketPath is null) throw new NotSupportedException("This runtime client has no control socket for relays; nothing was connected.");
        await EnsureTokenAsync(cancellationToken);
        return await TcpRelay.OpenAsync(_socketPath, _client.DefaultRequestHeaders.Authorization!.ToString(), host, port, connectTimeout, cancellationToken);
    }

    internal Task<ExecRuntimeIdentity> GetIdentityAsync(CancellationToken cancellationToken) =>
        GetMetadataAsync<ExecRuntimeIdentity>("v1/identity", "identity", cancellationToken);

    private Task<T> GetMetadataAsync<T>(string path, string what, CancellationToken cancellationToken) where T : class =>
        WithinDeadlineAsync(async token =>
        {
            await EnsureTokenAsync(token);
            using var response = await _client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(MaximumMetadataResponseBytes, token);
            return await response.Content.ReadFromJsonAsync<T>(RuntimeJson, token)
                ?? throw new InvalidOperationException($"The execution runtime returned no {what}.");
        }, MetadataResponseTimeout, cancellationToken);

    public async Task<ExecutionPressure?> GetExecutionPressureAsync(CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);
        using var response = await _client.GetAsync("v1/execution-pressure", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaximumMetadataResponseBytes, cancellationToken);
        var pressure = await response.Content.ReadFromJsonAsync<ExecutionPressure>(RuntimeJson, cancellationToken);
        return pressure is { IsValid: true } ? pressure : throw new JsonException("Execution pressure receipt is invalid.");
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
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/lifecycle/ack")
        {
            Content = JsonContent.Create(new RuntimeLifecycleAcknowledgement(instanceId, through))
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<ExecTool.ExecResult> ExecuteAsync(
        ExecRootDescriptor root,
        Guid runId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        CancellationToken cancellationToken,
        int maximumOutputBytes = ExecTool.MaxOutputBytes)
    {
        using var request = new ForegroundRequest(cancellationToken, _timeProvider);
        return await ExecuteAsync(root, runId, command, timeout, executionId, request, maximumOutputBytes);
    }

    public async Task<ExecTool.ExecResult> ExecuteAsync(
        ExecRootDescriptor root,
        Guid runId,
        string command,
        TimeSpan timeout,
        Guid executionId,
        ForegroundRequest request,
        int maximumOutputBytes)
    {
        var fence = FileExecutionFence ?? throw new ForegroundSettlementException(
            "Foreground execution is unavailable until fenced runtime recovery completes; no command was sent.");
        try
        {
            request.StartDeadline(ReplyBudget(timeout));
            var result = await PostJsonAsync<ExecTool.ExecResult>("v1/execute", new ExecRuntimeRequest(
                root, command, checked((int)Math.Ceiling(timeout.TotalSeconds)),
                executionId, null, null, fence, runId, maximumOutputBytes), request.Token, foregroundCommand: true);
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
        catch (OperationCanceledException exception) when (request.OwnerStopped is { } stopped)
        { throw new OperationCanceledException(exception.Message, exception, stopped); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException
            or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            // The request may have reached the runtime. Stop this run; its finally
            // path closes/fences/joins the exact scope before releasing execution.
            throw new ForegroundSettlementException(
                "Harness lost contact with the execution environment while a command was running, so the command's outcome is unknown. It was not run again.",
                exception is OperationCanceledException && request.DeadlinePassed ? ReplyLate(exception) : exception);
        }
    }

    /// <summary>How long the reply to a command with this limit may take. After it the outcome is unknown.</summary>
    internal static TimeSpan ReplyBudget(TimeSpan limit) => TimeSpan.FromSeconds(Math.Ceiling(limit.TotalSeconds)) + RuntimeResponseGrace;

    public Task<InteractiveResult> ExecuteInteractiveAsync(
        ExecRootDescriptor root,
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
            root.AgentId,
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
            activeSessionLimit, fence, arguments.Action == "start" ? root : null),
            TimeSpan.FromSeconds(arguments.WaitSeconds) + RuntimeResponseGrace, cancellationToken);
    }

    public Task<InteractiveResult> StartWindowedInteractiveAsync(
        ExecRootDescriptor root,
        Guid scopeId,
        string command,
        int rows,
        int columns,
        CancellationToken cancellationToken)
    {
        var fence = FileExecutionFence ?? throw new InvalidOperationException(
            "Interactive execution is unavailable until fenced runtime recovery completes; no command was sent.");
        return PostWithinDeadlineAsync<InteractiveResult>("v1/interactive", new InteractiveRuntimeRequest(
            "start", root.AgentId, scopeId, command, null, null, null, null, null, 0, rows, columns, 1, fence, root,
            InteractiveRetention.Window), RuntimeResponseGrace, cancellationToken);
    }

    // GitRunnerClient validates requests before transport; the execution runtime
    // validates them again at its own boundary.
    public async Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token)
    {
        var fence = FileExecutionFence ?? throw new InvalidOperationException(
            "Git execution is unavailable until fenced runtime recovery completes; no command was sent.");
        var wire = request with { FileFence = fence };
        var result = await PostWithinDeadlineAsync<GitRunResult>("v1/git", wire,
            TimeSpan.FromSeconds(request.TimeoutSeconds) + RuntimeResponseGrace, token);
        GitRunResult.Validate(result, fence, request.ExecutionId);
        return result;
    }

    public Task<MediaCompressionOutcome> CompressMediaAsync(MediaCompressionAttempt attempt, CancellationToken token)
    {
        var fence = FileExecutionFence ?? throw new InvalidOperationException(
            "Media compression is unavailable until fenced runtime recovery completes; nothing was run.");
        return PostWithinDeadlineAsync<MediaCompressionOutcome>("v1/media/compress",
            new MediaCompressionRuntimeRequest(attempt, fence, Guid.NewGuid()),
            TimeSpan.FromSeconds(attempt.TimeoutSeconds) + RuntimeResponseGrace, token);
    }

    public Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken) =>
        PostWithinDeadlineAsync<T>(path, request, budget, cancellationToken);

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
        Guid agentId,
        Guid runId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken) =>
        PostWithinDeadlineAsync<PlaywrightPageResult>("v2/playwright", new PlaywrightRuntimeRequest(
            agentId, conversationId, arguments,
            FileExecutionFence ?? throw new InvalidOperationException(
                "Native browser execution is unavailable until fenced runtime recovery completes; no action was sent."),
            runId), PlaywrightPageTool.Timeout + RuntimeResponseGrace, cancellationToken);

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
            TimeSpan.FromSeconds(waitSeconds) + MetadataResponseTimeout, cancellationToken);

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
        await ObserveScopeCloseAsync(new InteractiveRuntimeRequest(
            "close_run", agentId, runId, null, null, null, null, null,
            null, null, null, null, null), cancellationToken);

    public async Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
        await ObserveScopeCloseAsync(new InteractiveRuntimeRequest(
            "close_all", Guid.Empty, Guid.Empty, null, null, null, null, null,
            null, null, null, null, null), cancellationToken);

    public async Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken)
    {
        var fence = FileExecutionFence ?? throw new PlaywrightCleanupUnavailableException(
            "Managed browser ownership requires confirmed runtime recovery.");
        var catalog = await PostWithinDeadlineAsync<PlaywrightOwnershipCatalog>("v2/playwright/owners",
            new PlaywrightOwnershipRequest(fence), MetadataResponseTimeout, cancellationToken,
            availabilityFailure: static detail => new PlaywrightCleanupUnavailableException(
                "Managed browser ownership runtime is unavailable.", new HttpRequestException(detail)),
            validateResponse: ValidateOwnershipWire);
        ValidateOwnershipCatalog(catalog, fence);
        if (FileExecutionFence != fence)
            throw new PlaywrightCleanupUnavailableException("Managed browser recovery changed during ownership observation.");
        return catalog with { Owners = Array.AsReadOnly(catalog.Owners.ToArray()) };
    }

    private static void ValidateOwnershipWire(JsonElement root)
    {
        RequireKnownProperties(root, ["fence", "owners", "controlProtocolVersion"]);
        var fence = RequireFileControlProperty(root, "fence");
        RequireKnownProperties(fence, ["runtimeInstanceId", "generation"]);
        RequireFileControlProperty(fence, "runtimeInstanceId");
        RequireFileControlProperty(fence, "generation");
        var owners = RequireFileControlProperty(root, "owners");
        if (owners.ValueKind != JsonValueKind.Array || owners.GetArrayLength() > PlaywrightSessionManager.MaximumSessions)
            throw new JsonException("Managed browser ownership exceeds its resident-slot bound.");
        foreach (var owner in owners.EnumerateArray())
            RequireKnownProperties(owner, ["agentId", "conversationId", "session", "slotId", "activityRevision", "open",
                "hasNativeOwner", "preparing", "hasActiveOperations", "hasUnsettledAction", "cleanupInProgress",
                "hasOperationalFailure", "settlementConfirmed", "resourcesRetired"]);
    }

    private static void RequireKnownProperties(JsonElement element, ReadOnlySpan<string> allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException("Runtime ownership metadata must be an object.");
        foreach (var property in element.EnumerateObject())
        {
            var propertyName = RuntimePropertyName(property);
            var known = false;
            foreach (var name in allowed)
                if (string.Equals(name, propertyName, StringComparison.OrdinalIgnoreCase)) { known = true; break; }
            if (!known) throw new JsonException("Runtime ownership metadata contains an unsupported property.");
        }
    }

    private static void ValidateOwnershipCatalog(PlaywrightOwnershipCatalog catalog, ExecFileFence fence)
    {
        if (catalog.Fence != fence || fence.RuntimeInstanceId == Guid.Empty || fence.Generation < 0
            || catalog.ControlProtocolVersion != ControlProtocolVersion || catalog.Owners is null
            || catalog.Owners.Count > PlaywrightSessionManager.MaximumSessions
            || catalog.Owners.Any(item => item is null || item.AgentId == Guid.Empty || item.ConversationId == Guid.Empty
                || item.Session is null || item.Session.Length > PlaywrightPageTool.MaxSessionLength || !TextBounds.IsPersistable(item.Session)
                || item.Session.Length != 0 && (!char.IsAsciiLetterOrDigit(item.Session[0])
                    || item.Session.Any(value => !char.IsAsciiLetterOrDigit(value) && value is not ('_' or '-')))
                || item.SlotId == 0 || item.ResourcesRetired && !item.SettlementConfirmed
                || !item.HasNativeOwner && (item.HasUnsettledAction || item.ResourcesRetired || item.SettlementConfirmed))
            || catalog.Owners.Select(item => item.SlotId).Distinct().Count() != catalog.Owners.Count
            || catalog.Owners.Select(item => (item.AgentId, item.ConversationId, item.Session)).Distinct().Count() != catalog.Owners.Count)
            throw new JsonException("Runtime returned an invalid managed browser ownership catalogue.");
    }

    public async Task<PlaywrightScopeCloseResult> ClosePlaywrightSessionsAsync(
        Guid agentId, Guid? conversationId, PlaywrightOwnershipCatalog expectedCatalog,
        CancellationToken cancellationToken)
    {
        var fence = FileExecutionFence ?? throw new PlaywrightCleanupUnavailableException(
            "Managed browser cleanup requires confirmed runtime recovery; no cleanup was requested.");
        ValidateOwnershipCatalog(expectedCatalog, fence);
        var expected = expectedCatalog.Owners.Where(item => item.AgentId == agentId
            && (conversationId is null || item.ConversationId == conversationId)).ToArray();
        if (agentId == Guid.Empty || conversationId == Guid.Empty || expected.Length == 0)
            throw new ArgumentException("Browser cleanup requires its nonempty captured ownership scope; no request was sent.");
        var result = await PostWithinDeadlineAsync<PlaywrightScopeCloseResult>("v2/playwright/close",
            new PlaywrightScopeCloseRequest(agentId, conversationId, fence, expected), ScopeCloseResponseTimeout, cancellationToken,
            availabilityFailure: static detail => new PlaywrightCleanupUnavailableException(
                "Managed browser cleanup runtime is unavailable; no settlement was acknowledged.", new HttpRequestException(detail)));
        if (result.ControlProtocolVersion != ControlProtocolVersion || result.OwnersObserved is < 0 or > PlaywrightSessionManager.MaximumSessions
            || result.ResourcesRetired && !result.SettlementConfirmed
            || !result.ControlAdmitted && (result.SettlementConfirmed || result.ResourcesRetired)
            || result.SettlementConfirmed && result.OwnersObserved != expected.Length
            || result.Error is not null && (!TextBounds.IsPersistable(result.Error) || result.Error.Length > ExecTool.MaxErrorLength))
            throw new JsonException("Runtime returned invalid managed browser scope settlement metadata.");
        if (FileExecutionFence != fence)
            throw new PlaywrightCleanupUnavailableException("Managed browser recovery changed during scope cleanup; current settlement is unknown.");
        return result;
    }

    private async Task ObserveScopeCloseAsync(InteractiveRuntimeRequest request, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var response = await PostWithinDeadlineAsync<InteractiveCloseResponse>(
                "v1/interactive", request, ScopeCloseResponseTimeout, token);
            if (ValidateCloseResponse(response)) return;
            // Only an authenticated explicit live-owner observation permits
            // another idempotent close/join. The runtime long-polls its actual
            // participants; no command is ever replayed and caller cancellation
            // remains effective between independently bounded observations.
        }
    }

    private static bool ValidateCloseResponse(InteractiveCloseResponse response)
    {
        if (response.ControlProtocolVersion != ControlProtocolVersion)
            throw new JsonException("Execution runtime cleanup protocol is incompatible with run-scoped browser ownership.");
        if (response.Closed is < 0 or > ExecInteractiveTool.MaxTotalSessions)
            throw new JsonException("Execution runtime returned invalid interactive cleanup metadata.");
        if (response.ForegroundClosed is < 0 or > 65_536
            || response.ForegroundSettlementConfirmed && response.PendingLiveOwner)
            throw new JsonException("Execution runtime returned inconsistent foreground cleanup metadata.");
        if (response.ForegroundSettlementConfirmed) return true;
        if (!response.PendingLiveOwner)
            throw new JsonException("Execution runtime did not confirm foreground scope settlement.");
        return false;
    }

    private Task<T> PostWithinDeadlineAsync<T>(string path, object request, TimeSpan budget,
        CancellationToken caller, Func<string, Exception>? availabilityFailure = null, Action<JsonElement>? validateResponse = null)
        => WithinDeadlineAsync(token => PostJsonAsync<T>(path, request, token, availabilityFailure, validateResponse), budget, caller);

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
            throw ReplyLate(exception);
        }
    }

    private static TimeoutException ReplyLate(Exception exception) =>
        new("Execution runtime reply exceeded its operation/transport deadline. The request may have been received; no action was replayed or settlement inferred.", exception);

    // Sent at once, never after a liveness poll: the generation proved its identity over this socket before it was
    // admitted, and nothing restarts its components, so a refused connection means it ended (OwnerRuntimeCoordinator).
    private async Task<T> PostJsonAsync<T>(
        string path,
        object request,
        CancellationToken cancellationToken,
        Func<string, Exception>? availabilityFailure = null,
        Action<JsonElement>? validateResponse = null,
        bool foregroundCommand = false)
    {
        try { await EnsureTokenAsync(cancellationToken); }
        catch (ObjectDisposedException exception) when (foregroundCommand)
        {
            throw new ForegroundSettlementException("The execution environment ended before this command could be sent.", exception);
        }
        using var message = NumberedPost(path, request);
        Task<HttpResponseMessage> pending;
        try { pending = _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
        catch (ObjectDisposedException exception) when (foregroundCommand)
        {
            // HttpClient checks disposal synchronously, before the HTTP pipeline.
            throw new ForegroundSettlementException("The execution environment ended before this command could be sent.", exception);
        }
        using var response = await pending;
        // Enforce the private wire bound even with an injected HttpClient. More
        // importantly, duplicate case aliases cannot turn conflicting cleanup
        // metadata into last-property-wins proof of physical settlement.
        if (response.Content.Headers.ContentLength > MaximumRuntimeResponseBytes)
            throw new HttpRequestException("Execution runtime response exceeded its size limit.");
        await response.Content.LoadIntoBufferAsync(MaximumRuntimeResponseBytes, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            if (foregroundCommand && response.StatusCode == System.Net.HttpStatusCode.Conflict
                && ForegroundRejection(detail) is { } rejection)
                throw new ForegroundDispatchRejectedException(rejection);
            if (detail.Length > ExecTool.MaxErrorLength) detail = detail[..ExecTool.MaxErrorLength];
            var failure = $"Execution runtime returned HTTP {(int)response.StatusCode}: {detail}";
            throw availabilityFailure?.Invoke(failure) ?? new InvalidOperationException(failure);
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        ValidateFileControlProperties(document.RootElement);
        validateResponse?.Invoke(document.RootElement);
        return document.RootElement.Deserialize<T>(RuntimeJson)
               ?? throw (availabilityFailure is null ? (Exception)new InvalidOperationException("Execution runtime returned an empty response.")
                   : new JsonException("Execution runtime returned an empty cleanup proof."));
    }

    private static string? ForegroundRejection(string detail)
    {
        try
        {
            using var document = JsonDocument.Parse(detail);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var properties = document.RootElement.EnumerateObject();
            return properties.MoveNext() && properties.Current.NameEquals("error")
                && properties.Current.Value.ValueKind == JsonValueKind.String
                && properties.Current.Value.GetString() is { } error && ForegroundExecutionScope.ProvesNotDispatched(error)
                && !properties.MoveNext() ? error : null;
        }
        catch (JsonException) { return null; }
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
        // The isolated image's fixed layout: the owner Pod mounts the workspace, socket and token at these paths.
        const string socketPath = ExecRuntimeClient.DefaultSocketPath;
        var launcherPath = Environment.GetEnvironmentVariable("HARNESS_EXEC_LAUNCHER");
        if (!string.Equals(launcherPath, ExecSandbox.TrustedLauncherPath, StringComparison.Ordinal)
            || !File.Exists(ExecSandbox.TrustedLauncherPath))
            throw new InvalidOperationException("Execution runtime trusted launcher is unavailable.");
        ExecTool.ValidateConfiguredEnvironment();
        var controlToken = File.ReadAllText(ExecRuntimeClient.DefaultTokenPath).Trim();
        if (controlToken.Length < 32)
            throw new InvalidOperationException("Execution runtime control token is invalid.");
        var expectedAuthorization = Encoding.UTF8.GetBytes($"Bearer {controlToken}");

        Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
        ComponentLifetime.HoldUntilExit(Path.GetDirectoryName(socketPath)!);
        if (File.Exists(socketPath)) File.Delete(socketPath);
        // This container's one owner tree, mounted from that owner's subtree; it never learns whose it is.
        var workspaces = new OwnerWorkspace(DefaultWorkspaceRoot);

        var builder = WebApplication.CreateSlimBuilder(args[1..]);
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
        builder.WebHost.ConfigureKestrel(options =>
            options.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http1));
        var pressureSampler = ExecutionPressureSampler.ForContainer();
        builder.Services.AddSingleton(pressureSampler);
        builder.Services.AddHostedService<ExecutionPressureSampler>(services => services.GetRequiredService<ExecutionPressureSampler>());
        var app = builder.Build();
        if (Environment.ProcessId != 1)
            throw new InvalidOperationException("The isolated execution runtime must own PID 1 of its container lifetime.");
        ExecSandbox.ProtectRuntimeOwner();
        FileProcessOwner.InitializeProofRoot();
        await using var fileExecutions = new TrackedFileExecutionRegistry(RuntimeIdentity.Current.InstanceId);
        var lifecycle = new RuntimeLifecycleJournal();
        await using var interactiveSessions = new InteractiveSessionManager(fileExecutions);
        await using var languageServers = new LanguageServerManager(logger: app.Logger);
        await using var playwrightSessions = new PlaywrightSessionManager(
            workspaces, logger: app.Logger, sessionClosed: lifecycle.Add,
            admissionFence: fileExecutions.State().Fence, executionScopes: fileExecutions);
        // Tokenless and content-free, for the kubelet's probes: a token on probe argv would be readable through /proc.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/healthz", StringComparison.Ordinal)) context.Response.StatusCode = StatusCodes.Status204NoContent;
            else await next(context);
        });
        var runtimeOwner = Guid.Parse(Environment.GetEnvironmentVariable("HARNESS_RUNTIME_OWNER") ?? Guid.Empty.ToString());
        var runtimeGeneration = Guid.Parse(Environment.GetEnvironmentVariable("HARNESS_RUNTIME_GENERATION") ?? Guid.Empty.ToString());
        var runtimePodUid = Environment.GetEnvironmentVariable("HARNESS_RUNTIME_POD_UID") ?? "";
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
        app.MapGet("/v1/identity", () => Results.Ok(new ExecRuntimeIdentity(
            runtimeOwner, runtimeGeneration, runtimePodUid, ExecRuntimeClient.ControlProtocolVersion, RuntimeIdentity.Current)));
        TcpRelay.Map(app);
        app.MapGet("/v1/live-work", () => Results.Ok(new ExecLiveWork(
            fileExecutions.State().Occupied, interactiveSessions.LiveSessionCount, playwrightSessions.LiveSessionCount)));
        app.MapGet("/v1/execution-pressure", () => Results.Ok(pressureSampler.Read()));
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
                if (request.StdoutRelativePath is null)
                {
                    ExecTool.ExecResult? foreground = null;
                    using var movable = new MovableExecution();
                    var receipt = await fileExecutions.DispatchAsync(request.FileFence!, request.ExecutionId!.Value,
                        async (owner, token) =>
                        {
                            var root = ExecSandboxRoots.Prepare(workspaces, request.Root);
                            foreground = await ExecTool.ExecuteAsync(request.Command, root.WorkingDirectory,
                                TimeSpan.FromSeconds(request.TimeoutSeconds!.Value), token, request.ExecutionId,
                                useTrustedLauncher: true, processOwner: owner, policy: root.Policy,
                                maximumOutputBytes: request.MaximumOutputBytes ?? ExecTool.MaxOutputBytes, movable: movable);
                            return new ExecFileResult(foreground.Status, foreground.ExitCode, foreground.Error,
                                foreground.StdoutByteCount, foreground.StderrByteCount);
                        }, app.Lifetime.ApplicationStopping,
                        new ForegroundExecutionScope(request.Root.AgentId, request.RunId!.Value), context.RequestAborted,
                        request: ExecRequestNumber.Read(context), movable: movable);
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
                    (owner, token) =>
                    {
                        var root = ExecSandboxRoots.Prepare(workspaces, request.Root);
                        return ExecFileExecution.ExecuteAsync(request.Command, root.WorkingDirectory,
                            request.StdoutRelativePath, request.StderrRelativePath!,
                            request.TimeoutSeconds is null ? null : TimeSpan.FromSeconds(request.TimeoutSeconds.Value),
                            token, useTrustedLauncher: true, processOwner: owner, policy: root.Policy);
                    }, app.Lifetime.ApplicationStopping, request: ExecRequestNumber.Read(context));
                return Results.Ok(fileResult);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
            catch (InvalidOperationException exception)
            { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/git", async (GitRunRequest request, HttpContext context) =>
        {
            try
            {
                GitRunRequest.Validate(request);
                if (request.FileFence is not { RuntimeInstanceId: var instance, Generation: >= 0 } || instance == Guid.Empty)
                    return Results.BadRequest(new { error = "Git execution requires a current runtime/generation fence." });
                GitRunResult? git = null;
                // Foreground work in its own one-request scope: startup close-all
                // joins it, and it shares the foreground capacity, never a run's.
                var receipt = await fileExecutions.DispatchAsync(request.FileFence, request.ExecutionId,
                    async (owner, token) =>
                    {
                        var root = ExecSandboxRoots.Prepare(workspaces, request.Root);
                        git = await GitRunner.ExecuteAsync(root, request, token, useTrustedLauncher: true, owner);
                        return new ExecFileResult(git.Status, git.ExitCode, git.Error, git.Stdout.Length, git.Stderr.Length);
                    }, app.Lifetime.ApplicationStopping,
                    new ForegroundExecutionScope(request.Root.AgentId, request.ExecutionId), context.RequestAborted,
                    request: ExecRequestNumber.Read(context));
                git ??= new(receipt.Status, receipt.ExitCode, [], [], false, false, 0, receipt.Error);
                return Results.Ok(git with
                {
                    Status = receipt.Status,
                    ExitCode = receipt.ExitCode,
                    Error = receipt.Error,
                    ProcessSettlementConfirmed = receipt.ProcessSettlementConfirmed,
                    Fence = receipt.Fence,
                    ExecutionId = receipt.ExecutionId
                });
            }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/media/compress", async (MediaCompressionRuntimeRequest request, HttpContext context) =>
        {
            try
            {
                if (request.Attempt is null || request.FileFence is not { RuntimeInstanceId: var instance, Generation: >= 0 } || instance == Guid.Empty
                    || request.ExecutionId == Guid.Empty || request.Attempt.JobId == Guid.Empty)
                    return Results.BadRequest(new { error = "Media compression requires an attempt, a current runtime/generation fence and an execution ID." });
                MediaCompressionOutcome? outcome = null;
                // Foreground work in its own one-request scope, as git is: a generation's reset joins it, a stale
                // fence is refused, and the drain sees it as live work through the registry's occupancy.
                var receipt = await fileExecutions.DispatchAsync(request.FileFence, request.ExecutionId,
                    async (_, token) =>
                    {
                        outcome = await MediaCompressionRunner.RunAsync(workspaces.RootPath, request.Attempt, token);
                        return new ExecFileResult(outcome.Succeeded ? "succeeded" : "failed", outcome.Succeeded ? 0 : 1, outcome.Error, 0, 0);
                    }, app.Lifetime.ApplicationStopping,
                    new ForegroundExecutionScope(request.Attempt.JobId, request.ExecutionId), context.RequestAborted,
                    request: ExecRequestNumber.Read(context));
                return Results.Ok(outcome ?? new MediaCompressionOutcome(false, receipt.Error ?? "The compression attempt did not run."));
            }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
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
                    playwrightSessions.AdvanceAdmissionGeneration(recovery.Fence);
                }
                return Results.Ok(recovery);
            }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/file-executions/cancel", async (ExecFileControlRequest request, HttpContext context) =>
        {
            if (request.ExecutionId is not { } id || id == Guid.Empty) return Results.BadRequest();
            try { return Results.Ok(await fileExecutions.CancelAndJoinAsync(request.Fence, id, context.RequestAborted, ExecRequestNumber.Read(context))); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/file-executions/move", async (ExecFileMoveRequest request, HttpContext context) =>
        {
            if (request.Fence is null || request.ExecutionId == Guid.Empty || request.AgentId == Guid.Empty || request.RunId == Guid.Empty
                || request.ConversationId == Guid.Empty || !RuntimeSettingsDefaults.IsValidBackgroundExecTimeoutSeconds(request.TimeoutSeconds))
                return Results.BadRequest(new { error = "Moving a command needs its execution, run and conversation IDs, a current fence and a background limit." });
            try { return Results.Ok(await fileExecutions.MoveToBackgroundAsync(request, context.RequestAborted, ExecRequestNumber.Read(context))); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });
        app.MapPost("/v1/interactive", async (
            InteractiveRuntimeRequest request,
            HttpContext context) =>
        {
            try
            {
                var arguments = ValidateInteractive(request);
                var number = ExecRequestNumber.Read(context);
                if (request.Action == "close_all")
                {
                    var foreground = fileExecutions.CloseAllForegroundAsync(context.RequestAborted);
                    var interactive = interactiveSessions.CloseAllAsync();
                    return Results.Ok(await JoinScopeCleanupAsync(foreground, interactive));
                }

                if (request.Action == "list")
                    return Results.Ok(interactiveSessions.List(request.AgentId, request.RunId));
                if (request.Action == "close_run")
                {
                    var foreground = fileExecutions.CloseForegroundScopeAsync(request.AgentId, request.RunId, context.RequestAborted, number);
                    var interactive = interactiveSessions.CloseRunAsync(request.AgentId, request.RunId, number);
                    return Results.Ok(await JoinScopeCleanupAsync(foreground, interactive));
                }
                if (request.Action == "read")
                    return Results.Ok(await interactiveSessions.ReadAsync(
                        request.AgentId,
                        request.RunId,
                        request.SessionId!.Value,
                        request.Offset!.Value,
                        request.WaitSeconds!.Value,
                        context.RequestAborted));

                // A start always prepares its descriptor's root; other actions
                // address an existing session and never touch the filesystem.
                return Results.Ok(await interactiveSessions.ExecuteAsync(
                    request.AgentId,
                    request.RunId,
                    string.Empty,
                    arguments!,
                    request.ActiveSessionLimit,
                    context.RequestAborted, request.FileFence,
                    request.Action == "start" ? () => ExecSandboxRoots.Prepare(workspaces, request.Root!) : null,
                    request.Retention ?? InteractiveRetention.Bounded, number));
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
        app.MapPost("/v2/playwright", async (
            PlaywrightRuntimeRequest request,
            HttpContext context) =>
        {
            try
            {
                ValidatePlaywright(request);
                if (request.FileFence is null || request.RunId is null || request.RunId == Guid.Empty)
                    return Results.BadRequest(new { error = "Native browser execution requires a current runtime fence and originating run." });
                var operation = new BrowserOperationContext(request.RunId.Value);
                var admission = playwrightSessions.CaptureAdmission(request.AgentId, request.ConversationId,
                    request.FileFence, request.RunId.Value);
                var reply = new TaskCompletionSource<PlaywrightPageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var observerCancellation = context.RequestAborted;
                // The registry binds the explicit external proof under its own
                // admission lock before this callback or any owner/CLI starts.
                // It owns/joins the returned task after an HTTP observer leaves.
                _ = fileExecutions.DispatchAsync(request.FileFence, Guid.NewGuid(), async (owned, scopeToken) =>
                {
                    using var observer = CancellationTokenSource.CreateLinkedTokenSource(
                        observerCancellation, scopeToken);
                    try
                    {
                        var result = await playwrightSessions.ExecuteAsync(request.AgentId,
                            request.ConversationId, request.Arguments, observer.Token,
                            request.FileFence, request.RunId, operation, admission);
                        reply.TrySetResult(result);
                    }
                    catch (Exception failure)
                    {
                        reply.TrySetException(failure);
                        _ = reply.Task.Exception; // Also observe abandoned HTTP calls; no failure is turned into proof.
                    }
                    finally
                    {
                        // A cancelled observer, lost receipt or exception cannot
                        // finish the foreground lease before actual participants.
                        await operation.SealAndWaitAsync();
                    }
                    return new ExecFileResult("succeeded", 0, null, 0, 0);
                }, app.Lifetime.ApplicationStopping,
                    new ForegroundExecutionScope(request.AgentId, request.RunId.Value),
                    externalSettlement: operation.Settlement,
                    externalPendingLive: () => operation.PendingLive,
                    externalRetry: operation.SealAndWaitAsync,
                    request: ExecRequestNumber.Read(context));
                return Results.Ok(await reply.Task.WaitAsync(observerCancellation));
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
        app.MapLanguageServerEndpoints(workspaces, languageServers);
        app.MapPost("/v2/playwright/owners", (PlaywrightOwnershipRequest request) =>
        {
            try { return Results.Ok(playwrightSessions.GetOwnership(request.FileFence)); }
            catch (InvalidOperationException failure) { return Results.Conflict(new { error = failure.Message }); }
        });
        app.MapPost("/v2/playwright/close", async (PlaywrightScopeCloseRequest request, HttpContext context) =>
        {
            try
            {
                return Results.Ok(await playwrightSessions.CloseManagedScopeAsync(
                    request.AgentId, request.ConversationId, request.FileFence, request.ExpectedOwners, context.RequestAborted));
            }
            catch (ArgumentException failure) { return Results.BadRequest(new { error = failure.Message }); }
            catch (InvalidOperationException failure) { return Results.Conflict(new { error = failure.Message }); }
        });

        await app.StartAsync();
#pragma warning disable CA1416
        File.SetUnixFileMode(socketPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
#pragma warning restore CA1416
        await app.WaitForShutdownAsync();
    }

    internal static void Validate(ExecRuntimeRequest request)
    {
        ExecRootDescriptor.Validate(request.Root, allowAgent: true, allowWorktree: true, allowProject: false);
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
            if (request.MaximumOutputBytes is < ExecTool.MinOutputBytes or > ExecTool.MaxOutputBytes)
                throw new ArgumentException("The output bound is outside the supported range.");
            return;
        }

        if (request.ExecutionId is null || request.ExecutionId == Guid.Empty || request.FileFence is null
            || request.FileFence.RuntimeInstanceId == Guid.Empty || request.FileFence.Generation < 0
            || request.StdoutRelativePath is null
            || request.StderrRelativePath is null)
            throw new ArgumentException("File execution metadata is incomplete.");
        // The same root-relative layout for agent and worktree roots; it lies in
        // .harness/exec-jobs, which the plan policy keeps writable.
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
        if (request.Action == "start")
        {
            ExecRootDescriptor.Validate(request.Root, allowAgent: true, allowWorktree: true, allowProject: false);
            if (request.Root!.AgentId != request.AgentId)
                throw new ArgumentException("Interactive start root must belong to the session agent.");
        }
        else if (request.Root is not null)
            throw new ArgumentException("An execution root is accepted only when starting a session.");
        if (request.Retention is not null
            && (request.Action != "start" || !InteractiveRetention.IsValid(request.Retention)))
            throw new ArgumentException("Interactive retention is 'bounded' or 'window' and is accepted only when starting a session.");
        if (request.Action is "list" or "close_run")
            return null;
        if (request.Action == "read")
        {
            // Window-retained sessions have absolute offsets beyond the retained size; the
            // session itself rejects an offset past its stream end.
            if (request.SessionId is null || request.SessionId == Guid.Empty
                || request.Offset is < 0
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

    internal static async Task<InteractiveCloseResponse> JoinScopeCleanupAsync(Task<int> foreground, Task<int> interactive)
    {
        var joined = Task.WhenAll(foreground, interactive);
        try
        {
            await joined;
            return new(interactive.Result, foreground.Result, true);
        }
        catch (Exception failure)
        {
            var failures = joined.Exception?.Flatten().InnerExceptions.ToArray() ?? [failure];
            if (interactive.IsCompletedSuccessfully && failures.Length > 0
                && failures.All(item => item is ForegroundScopePendingException))
                return new(interactive.Result, 0, false, PendingLiveOwner: true);
            if (failures.Length == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException("Foreground and interactive scope cleanup failed; no settlement was acknowledged.", failures);
        }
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
        if (request.Arguments.DefaultIdleMinutes is < 1 or > PlaywrightPageTool.MaximumIdleMinutes)
            throw new ArgumentException("Playwright default idle minutes are out of range.");
    }
}

internal sealed record ExecRuntimeRequest(
    ExecRootDescriptor Root,
    string Command,
    int? TimeoutSeconds,
    Guid? ExecutionId,
    string? StdoutRelativePath,
    string? StderrRelativePath,
    ExecFileFence? FileFence = null,
    Guid? RunId = null,
    int? MaximumOutputBytes = null);

internal sealed class ForegroundDispatchRejectedException(string message) : Exception(message);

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
        FileProcessOwner? processOwner = null,
        ExecSandboxPolicy? policy = null)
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
        process.StartInfo = ExecSandbox.BuildStartInfo(workspace, command, useTrustedLauncher, proofPath, policy);
        ExecTool.ApplyEnvironment(process.StartInfo, workspace, policy);
        using var readerShutdown = new CancellationTokenSource();
        using var timeoutSource = timeout is null ? null : new CancellationTokenSource(timeout.Value);
        using var linked = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        cancellationToken.ThrowIfCancellationRequested();
        if (!owner.Start())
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
            if (await ExecTool.TerminateRemainingProcessGroupAsync(processGroupId, useTrustedLauncher))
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
                ExecTool.BackgroundTimeoutMessage(timeout!.Value),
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
