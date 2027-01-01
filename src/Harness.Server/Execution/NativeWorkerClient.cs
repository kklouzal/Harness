using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

/// <summary>The authenticated, typed bridge to one generation's native-provider worker over its Unix socket.</summary>
internal sealed class NativeWorkerClient : INativeWorkerClient, IDisposable
{
    internal const int ProtocolVersion = 5;
    private readonly HttpClient _client;
    private readonly string _tokenPath;
    private string? _token;
    private NativeWorkerIdentity? _identity;

    /// <summary>How long a turn's stream may stay silent before it counts as lost.</summary>
    internal TimeSpan StreamSilence { get; }

    /// <summary>How long a control call or a turn's reply, steer or cancel may take before the worker counts as unresponsive.</summary>
    internal TimeSpan ControlRequest { get; }

    internal NativeWorkerClient(string socketPath, string tokenPath, TimeSpan? streamSilence = null, TimeSpan? controlRequest = null)
    {
        _tokenPath = tokenPath;
        StreamSilence = streamSilence ?? NativeBridgeLimits.StreamSilence;
        ControlRequest = controlRequest ?? NativeBridgeLimits.ControlRequest;
        _client = new HttpClient(UnixSocketHttp.Handler(socketPath))
        {
            BaseAddress = new Uri("http://harness-native-worker/"),
            // Each call applies its own deadline; a turn's stream has none.
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private async Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        if (_token is not null) return;
        _token = (await File.ReadAllTextAsync(_tokenPath, cancellationToken)).Trim();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
    }

    internal async Task<NativeWorkerIdentity> HandshakeAsync(Guid instanceId, Guid owner, Guid generation, string podUid, CancellationToken cancellationToken, string role = OwnerPodTemplate.RoleOwner)
    {
        await AuthorizeAsync(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ControlRequest);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/handshake")
        {
            Content = Json(new NativeHandshakeRequest(instanceId, owner, generation, podUid, ProtocolVersion, role))
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await RequireSuccessAsync(response, deadline.Token);
        var identity = await ReadAsync<NativeWorkerIdentity>(response, NativeBridgeLimits.MaxControlBytes, deadline.Token);
        _identity = identity;
        return identity;
    }

    private NativeEnvelope Envelope(NativeCall? call)
    {
        var identity = _identity ?? throw new InvalidOperationException("The native worker has not completed its handshake.");
        return new(identity.InstanceId, identity.Owner, identity.Generation, identity.PodUid, identity.ContainerId,
            call?.Kind, call?.ProviderId, call?.ConfigurationRevision, call?.OperationId, call?.RunOrJobId, call?.BrowserSessionId, call?.AuthGeneration);
    }

    private static ByteArrayContent Json<T>(T value) => JsonBytes(JsonSerializer.SerializeToUtf8Bytes(value, NativeBridgeJson.Options));

    private static ByteArrayContent JsonBytes(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private HttpRequestMessage Message(HttpMethod method, string path, NativeCall? call, HttpContent? content = null)
    {
        var message = new HttpRequestMessage(method, path) { Content = content };
        message.Headers.TryAddWithoutValidation(NativeBridgeLimits.EnvelopeHeader, Envelope(call).Encode());
        return message;
    }

    private async Task<TResult> CallAsync<TResult>(string path, NativeCall? call, object? body, int maximumReply, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? ControlRequest);
        try
        {
            using var message = Message(HttpMethod.Post, path, call, body is null ? null : Json(body));
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            await RequireSuccessAsync(response, deadline.Token);
            return await ReadAsync<TResult>(response, maximumReply, deadline.Token);
        }
        catch (Exception exception) when (IsTransport(exception) || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderUnavailableException("The native provider worker is unavailable.", exception);
        }
    }

    private static bool IsTransport(Exception exception) => exception is IOException or HttpRequestException or System.Net.Sockets.SocketException;

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, int maximumBytes, CancellationToken cancellationToken)
    {
        // A reply never gets more than its bound in memory, whatever length the worker claims.
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[Math.Min(maximumBytes + 1, 64 * 1024)];
        var count = 0;
        while (true)
        {
            if (count == buffer.Length)
            {
                if (buffer.Length > maximumBytes) throw new ProviderProtocolException("The native worker's reply exceeded its bound.");
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, maximumBytes + 1));
            }
            var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0) break;
            count += read;
        }
        if (count > maximumBytes) throw new ProviderProtocolException("The native worker's reply exceeded its bound.");
        try
        {
            return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, count), NativeBridgeJson.Options)
                ?? throw new ProviderProtocolException("The native worker returned no reply.");
        }
        catch (JsonException exception) { throw new ProviderProtocolException("The native worker's reply did not match the bridge contract.", exception); }
    }

    private static async Task RequireSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        NativeBridgeError? error = null;
        try { error = await ReadAsync<NativeBridgeError>(response, NativeBridgeLimits.MaxControlBytes, cancellationToken); }
        catch (ProviderProtocolException) { /* Not a typed refusal, so it is an unavailable worker below. */ }
        throw Map(error, response.StatusCode);
    }

    private static Exception Map(NativeBridgeError? error, HttpStatusCode status) => error?.Code switch
    {
        NativeBridgeError.Capacity => new ProviderAuthenticationCapacityException(new InvalidOperationException(error.Message)),
        NativeBridgeError.LoginNotFound => new ProviderAuthenticationSessionNotFoundException(new InvalidOperationException(error.Message)),
        NativeBridgeError.CodeRejected => new ProviderAuthenticationCodeRejectedException(),
        NativeBridgeError.Unsupported => new UnsupportedProviderCapabilityException("native", error.Message),
        NativeBridgeError.Protocol => new ProviderProtocolException(error.Message),
        NativeBridgeError.Invalid => new ArgumentException(error.Message),
        NativeBridgeError.Conflict => new NativeBridgeConflictException(error.Message),
        NativeBridgeError.Binding or NativeBridgeError.Unavailable => new ProviderUnavailableException(error.Message),
        _ => new ProviderUnavailableException($"The native provider worker refused the request ({(int)status}).")
    };

    public async Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ControlRequest);
        using var message = Message(HttpMethod.Get, "v1/state", null);
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await RequireSuccessAsync(response, deadline.Token);
        return await ReadAsync<NativeWorkerState>(response, NativeBridgeLimits.MaxControlBytes, deadline.Token);
    }

    public Task<NativeSettlement> SettleAsync(Guid operationId, TimeSpan wait, CancellationToken cancellationToken) =>
        CallAsync<NativeSettlement>("v1/settle", null, new NativeSettleRequest(operationId, (int)wait.TotalMilliseconds), NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken) =>
        CallAsync<NativeSettlement>("v1/retire-idle-hosts", null, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeAuthScope> ReadAuthScopeAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeAuthScope>("v1/auth/scope", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeAuthStatusReply> ReadAuthenticationAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeAuthStatusReply>("v1/auth/status", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeLoginStart> StartLoginAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeLoginStart>("v1/auth/start", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeLoginCompletion> PollLoginAsync(NativeCall call, string loginId, TimeSpan wait, CancellationToken cancellationToken) =>
        CallAsync<NativeLoginCompletion>("v1/auth/poll", call, new NativeLoginPoll(loginId, (int)wait.TotalMilliseconds), NativeBridgeLimits.MaxControlBytes,
            cancellationToken, wait + ControlRequest);

    public Task<NativeLoginCompletion> CancelLoginAsync(NativeCall call, string loginId, CancellationToken cancellationToken) =>
        CallAsync<NativeLoginCompletion>("v1/auth/cancel", call, new NativeLoginTarget(loginId), NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeLoginCompletion> SubmitLoginCodeAsync(NativeCall call, string loginId, string authorizationCode, CancellationToken cancellationToken) =>
        CallAsync<NativeLoginCompletion>("v1/auth/submit-code", call, new NativeLoginCode(loginId, authorizationCode), NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public async Task AbandonLoginsAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ControlRequest);
        using var message = Message(HttpMethod.Post, "v1/auth/abandon", null);
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await RequireSuccessAsync(response, deadline.Token);
    }

    public Task<NativeAuthScope> FenceExternalSignInAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeAuthScope>("v1/auth/fence", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeAuthScope> ReleaseExternalSignInFenceAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeAuthScope>("v1/auth/fence/release", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<NativeAuthScope> EraseAccountAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<NativeAuthScope>("v1/auth/erase", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(NativeCall call, CancellationToken cancellationToken) =>
        CallAsync<CodexAuthenticationDiagnosticResult>("v1/auth/diagnose", call, null, NativeBridgeLimits.MaxControlBytes, cancellationToken);

    public async Task<string> ReadContinuationScopeAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) =>
        (await CallAsync<NativeScopeReply>("v1/auth/continuation-scope", call, new NativeSnapshotRequest(provider), NativeBridgeLimits.MaxControlBytes,
            cancellationToken, BridgeDeadline(provider))).Scope;

    public Task<NativeCatalogReply> ListModelsAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) =>
        CallAsync<NativeCatalogReply>("v1/catalog/list", call, new NativeSnapshotRequest(provider), NativeBridgeLimits.MaxCatalogBytes, cancellationToken, BridgeDeadline(provider));

    public Task<HarnessProviderModelSupport> ReadModelSupportAsync(NativeCall call, NativeProviderSnapshot provider, CancellationToken cancellationToken) =>
        CallAsync<HarnessProviderModelSupport>("v1/catalog/model-support", call, new NativeSnapshotRequest(provider), NativeBridgeLimits.MaxCatalogBytes, cancellationToken, BridgeDeadline(provider));

    // The worker applies the provider's own deadline; this only catches a worker that stopped answering.
    private TimeSpan BridgeDeadline(NativeProviderSnapshot provider) =>
        TimeSpan.FromMilliseconds(provider.RequestTimeoutMilliseconds) + ControlRequest;

    public Task<HarnessTurnResult> ExecuteTurnAsync(NativeCall call, ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken) =>
        new NativeTurnPump(this, call, provider, request, cancellationToken).RunAsync();

    // ---- The pump's three requests.

    internal async Task<HttpResponseMessage> OpenTurnAsync(NativeCall call, byte[] start, bool arguments, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Post, "v1/turns", call, JsonBytes(start));
        message.Headers.Add(NativeBridgeLimits.StepsHeader, "1");
        message.Headers.Add(NativeBridgeLimits.KeptHeader, "1");
        if (arguments) message.Headers.Add(NativeBridgeLimits.ArgumentsHeader, "1");
        var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            await RequireSuccessAsync(response, cancellationToken);
            return response;
        }
        catch (ProviderAuthenticationCapacityException exception)
        {
            response.Dispose();
            throw new ProviderUnavailableException("Too many native turns are running in this environment.", exception);
        }
        catch { response.Dispose(); throw; }
    }

    internal async Task PostTurnAsync(NativeCall call, string verb, object? body, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ControlRequest);
        using var message = Message(HttpMethod.Post, $"v1/turns/{call.OperationId:D}/{verb}", call, body is null ? null : Json(body));
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await RequireSuccessAsync(response, deadline.Token);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// Runs one turn from the server's side: reads frames one at a time so a slow consumer slows the worker, dispatches
/// callbacks only against this admitted operation and its advertised tools, and treats a lost stream as an unknown outcome.
/// </summary>
internal sealed class NativeTurnPump
{
    private readonly NativeWorkerClient _worker;
    private readonly NativeCall _call;
    private readonly ProviderConfig _provider;
    private readonly HarnessTurnRequest _request;
    private readonly CancellationToken _caller;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _advertised;
    private readonly HashSet<string> _seenStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<long, CancellationTokenSource> _running = [];
    private readonly Dictionary<Guid, GuidanceOffer> _offers = [];
    private readonly Dictionary<Guid, RunSteeringInstruction> _steered = [];
    private readonly List<Task> _callbacks = [];
    // What the worker streamed since the server last accepted output: all a lost stream can still persist.
    private readonly object _partialGate = new();
    private readonly StringBuilder _partialContent = new();
    private readonly StringBuilder _partialReasoning = new();
    private readonly CancellationTokenSource _steeringStop = new();
    private readonly Lock _cancelGate = new();
    private Task _cancelRequest = Task.CompletedTask;
    private Exception? _callbackFailure;
    private Exception? _bridgeFailure;
    private long _sequence;
    private long _streamBytes;
    private int _contentBytes;
    private int _reasoningBytes;
    private int _cancelRequested;

    internal NativeTurnPump(NativeWorkerClient worker, NativeCall call, ProviderConfig provider, HarnessTurnRequest request, CancellationToken caller)
    {
        _worker = worker;
        _call = call;
        _provider = provider;
        _request = request;
        _caller = caller;
        _advertised = request.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];
    }

    private byte[] EncodeStart()
    {
        if (_request.Messages.Any(message => message.Audio is not null))
            throw new UnsupportedProviderCapabilityException(_provider.Type, "AudioInput");
        if (_request.Messages.Any(message => message.Video is not null))
            throw new UnsupportedProviderCapabilityException(_provider.Type, "VideoInput");
        var start = new NativeTurnStart(
            NativeProviderSnapshot.From(_provider),
            _request.Messages.Select(NativeWireMessage.From).ToArray(),
            _request.SelectedModel, _request.ContinuationId, _request.ContinuationScope,
            _request.Tools?.Select(tool => new NativeWireTool(tool.Name, tool.Description, tool.InputSchema)).ToArray(),
            _request.ReasoningEffort, _request.ThinkingTokenBudget, _request.MaxCompletionTokens, _request.ToolChoice,
            _request.PromptCaching, _request.ContextCheckpointResume, _request.RequestLane,
            new NativeTurnCallbacks(
                Tool: _request.OrderedToolCallback is not null,
                ToolStarted: _request.ToolCallStartedCallback is not null,
                Content: _request.ContentDeltaCallback is not null,
                Reasoning: _request.ReasoningDeltaCallback is not null,
                Subagent: _request.SubagentActivityCallback is not null,
                Output: _request.OutputCompletedCallback is not null,
                Usage: _request.UsageUpdatedCallback is not null,
                Steering: _request.Steering is not null,
                Guidance: _request.Guidance is not null),
            _request.SamplingSeed, _request.ContinuationForkTurnId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(start, NativeBridgeJson.Options);
        if (bytes.Length > NativeBridgeLimits.MaxTurnRequestBytes)
            throw new ProviderUnavailableException("This request is larger than the native provider bridge accepts.");
        return bytes;
    }

    internal async Task<HarnessTurnResult> RunAsync()
    {
        var start = EncodeStart();
        using var callerLink = _caller.Register(() => BeginCancel());
        Task? steering = null;
        HttpResponseMessage? response = null;
        try
        {
            using (var opening = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
            {
                opening.CancelAfter(_worker.StreamSilence);
                try { response = await _worker.OpenTurnAsync(_call, start, _request.ToolCallDeltaCallback is not null, opening.Token); }
                catch (Exception exception) when (exception is IOException or HttpRequestException or System.Net.Sockets.SocketException)
                {
                    // The worker may have received it, so a lost open is no cleaner than a lost stream.
                    throw await LostAsync(exception);
                }
                catch (OperationCanceledException) when (_caller.IsCancellationRequested) { throw new OperationCanceledException(_caller); }
                catch (OperationCanceledException exception) when (!_lifetime.IsCancellationRequested) { throw await LostAsync(exception); }
            }
            // A cancel requested during the open may have found no turn yet. Now it has one.
            if (Volatile.Read(ref _cancelRequested) != 0) _cancelRequest = RequestCancelAsync();
            if (_request.Steering is { } source) steering = PumpSteeringAsync(source);
            await using var stream = await response.Content.ReadAsStreamAsync(_lifetime.Token);
            var reader = new NativeFrameCodec.Reader(stream);
            while (true)
            {
                (NativeFrame Frame, int Bytes)? item;
                using (var silence = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    silence.CancelAfter(_worker.StreamSilence);
                    try { item = await reader.ReadAsync(silence.Token); }
                    catch (OperationCanceledException exception) when (!_lifetime.IsCancellationRequested) { throw await LostAsync(exception); }
                    catch (OperationCanceledException) when (_caller.IsCancellationRequested) { throw Cancelled(); }
                    catch (Exception exception) when (exception is IOException or HttpRequestException or System.Net.Sockets.SocketException)
                    {
                        if (_caller.IsCancellationRequested && Volatile.Read(ref _cancelRequested) != 0) throw Cancelled();
                        throw await LostAsync(exception);
                    }
                    catch (NativeBridgeViolationException exception) { throw Violation(exception.Message); }
                }
                if (item is not { } read)
                {
                    if (_caller.IsCancellationRequested) throw Cancelled();
                    throw await LostAsync(new IOException("The native worker's stream ended before its terminal frame."));
                }
                if (read.Frame.Seq != _sequence + 1) throw Violation("A native worker frame arrived out of order.");
                _sequence = read.Frame.Seq;
                if (read.Frame.Type == NativeFrameTypes.Heartbeat)
                {
                    // Uncounted, so it must carry nothing: a padded heartbeat would be stream the bound never sees.
                    if (read.Frame != new NativeFrame(read.Frame.Seq, NativeFrameTypes.Heartbeat)) throw Violation("A native worker heartbeat carried a payload.");
                    // A worker waiting for a reply it never got sends nothing else.
                    if (Volatile.Read(ref _bridgeFailure) is { } unanswered) throw await LostAsync(unanswered);
                    continue;
                }
                if (read.Frame.Type is not (NativeFrameTypes.Tool or NativeFrameTypes.ToolArguments))
                {
                    _streamBytes += read.Bytes;
                    if (_streamBytes > NativeBridgeLimits.MaxStreamBytes) throw Violation("The native worker's stream exceeded its size limit.");
                }
                if (read.Frame.Type == NativeFrameTypes.Terminal)
                {
                    RequireWellFormed(read.Frame);
                    // Nothing follows a terminal frame: a worker still talking has lost the contract, whatever it said.
                    (NativeFrame, int)? trailing = null;
                    using (var grace = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                    {
                        grace.CancelAfter(NativeBridgeLimits.TrailingGrace);
                        try { trailing = await reader.ReadAsync(grace.Token); }
                        catch (Exception exception) when (exception is IOException or OperationCanceledException or HttpRequestException) { /* It ended, or will with this connection. */ }
                        catch (NativeBridgeViolationException) { throw Violation("A native worker sent frames after its terminal frame."); }
                    }
                    if (trailing is not null) throw Violation("A native worker sent frames after its terminal frame.");
                    // Nothing here asked for this stop: the worker is going away, so what the turn did is as unknown as if it had vanished.
                    if (read.Frame.Failure?.Kind == NativeFailure.Cancelled && Volatile.Read(ref _cancelRequested) == 0)
                        throw await LostAsync(new OperationCanceledException(read.Frame.Failure.Message));
                    return Finish(read.Frame);
                }
                await HandleAsync(read.Frame);
                if (Volatile.Read(ref _bridgeFailure) is { } lost) throw await LostAsync(lost);
            }
        }
        finally
        {
            await StopAsync(steering);
            response?.Dispose();
            _lifetime.Dispose();
        }
    }

    // The request that tells the worker, for a caller that must not overtake it.
    private Task BeginCancel()
    {
        lock (_cancelGate)
        {
            if (Volatile.Read(ref _cancelRequested) != 0) return _cancelRequest;
            Volatile.Write(ref _cancelRequested, 1);
            _cancelRequest = RequestCancelAsync();
        }
        try { _lifetime.CancelAfter(NativeBridgeLimits.CancelSettlement); }
        catch (ObjectDisposedException) { /* The turn already finished. */ }
        return _cancelRequest;
    }

    private async Task RequestCancelAsync()
    {
        // Not bound to the turn's lifetime: the cancel must still go out as that lifetime ends.
        try { await _worker.PostTurnAsync(_call, "cancel", null, CancellationToken.None); }
        catch (Exception exception) when (exception is IOException or HttpRequestException or ProviderUnavailableException or OperationCanceledException or System.Net.Sockets.SocketException or ArgumentException or ProviderProtocolException)
        {
            // A turn that already ended, or a lost worker: the read loop reports either.
        }
    }

    private HarnessPartialTurn Partial()
    {
        lock (_partialGate) return new(
            _partialContent.Length == 0 ? null : _partialContent.ToString(),
            _partialReasoning.Length == 0 ? null : _partialReasoning.ToString());
    }

    private Exception Cancelled()
    {
        var cancelled = new OperationCanceledException("The native provider did not confirm the stop in time.", _caller);
        return Partial() is { Content: null, ReasoningContent: null } ? cancelled : new CodexAppServerPartialCancellationException(cancelled, Partial());
    }

    private Exception Violation(string message)
    {
        BeginCancel();
        var protocol = new CodexAppServerProtocolException(message);
        return Partial() is { Content: null, ReasoningContent: null } ? protocol : new CodexAppServerPartialProtocolException(protocol, Partial());
    }

    // Unknown, not failed. In-flight callbacks are told to stop and keep their receipts; nothing here runs twice.
    private async Task<Exception> LostAsync(Exception cause)
    {
        var message = "The connection to the native provider was lost, so the outcome of its work is unknown. Recorded tool results stand and no tool is replayed.";
        try
        {
            var settlement = await _worker.SettleAsync(_call.OperationId ?? Guid.Empty, TimeSpan.Zero, CancellationToken.None).WaitAsync(NativeBridgeLimits.SettleProbe);
            if (settlement.PendingLiveOwner) message += " The native process may still be stopping.";
        }
        catch (Exception exception) when (exception is ProviderUnavailableException or IOException or HttpRequestException or TimeoutException or ProviderProtocolException or ArgumentException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            message += " Its stop could not be confirmed.";
        }
        return new NativeBridgeLostException(message, Partial(), cause);
    }

    private void RequireWellFormed(NativeFrame frame)
    {
        if ((frame.Result is null) == (frame.Failure is null)) throw Violation("A native worker's terminal frame was malformed.");
        if (frame.Result is not { } result) return;
        ValidateUsage(result.Usage);
        try { if (result.OrderedOutput is { } ordered) ProviderResultContract.ValidateOrderedOutput(ordered); }
        catch (ProviderProtocolException exception) { throw Violation(exception.Message); }
    }

    private HarnessTurnResult Finish(NativeFrame frame)
    {
        if (frame.Result is { } result)
        {
            if (Volatile.Read(ref _callbackFailure) is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result.ToResult();
        }
        var outcome = frame.Failure!;
        // The caller asked to stop, and the tool callback that stop ended can reach the worker before the cancel itself does.
        // The turn then fails on that callback's reply: the same stop, under whichever arrived first.
        if (_caller.IsCancellationRequested && outcome.Kind == NativeFailure.Unavailable) outcome = outcome with { Kind = NativeFailure.Cancelled };
        var exception = outcome.ToException(_provider.Type, _caller, Volatile.Read(ref _callbackFailure));
        if (exception is OperationCanceledException && Volatile.Read(ref _callbackFailure) is { } primary)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        throw exception;
    }

    private void ValidateUsage(HarnessTurnUsage? usage)
    {
        if (usage is null || usage.PromptTokens < 0 || usage.CompletionTokens < 0 || usage.CachedPromptTokens < 0
            || usage.CacheWritePromptTokens < 0 || usage.ContextTokens < 0 || usage.ContextMaximumTokens < 0)
            throw Violation("A native worker reported invalid usage.");
    }

    private async ValueTask HandleAsync(NativeFrame frame)
    {
        switch (frame.Type)
        {
            case NativeFrameTypes.Content when _request.ContentDeltaCallback is { } content:
                var contentDelta = frame.Text ?? throw Violation("A content frame carried no text.");
                ProviderResultContract.AccumulateStreamingDelta(ref _contentBytes, contentDelta, HarnessProviderLimits.MaxAssistantContentBytes, "assistant output");
                lock (_partialGate) _partialContent.Append(contentDelta);
                await EventAsync(() => content(contentDelta));
                break;
            case NativeFrameTypes.Reasoning when _request.ReasoningDeltaCallback is { } reasoning:
                var reasoningDelta = frame.Text ?? throw Violation("A reasoning frame carried no text.");
                ProviderResultContract.AccumulateStreamingDelta(ref _reasoningBytes, reasoningDelta, HarnessProviderLimits.MaxReasoningContentBytes, "reasoning output");
                lock (_partialGate) _partialReasoning.Append(reasoningDelta);
                await EventAsync(() => reasoning(reasoningDelta));
                break;
            case NativeFrameTypes.ToolStarted when _request.ToolCallStartedCallback is { } started:
                var start = frame.Call ?? throw Violation("A tool-start frame named no call.");
                if (!_advertised.Contains(start.Name)) throw Violation("A native worker started a tool this turn did not advertise.");
                if (!_seenStarts.Add(start.CallId)) throw Violation("A native worker repeated a tool start.");
                ProviderResultContract.ValidateToolCallStart(new(start.CallId, start.Name));
                await EventAsync(() => started(new(start.CallId, start.Name)));
                break;
            case NativeFrameTypes.ToolArguments when _request.ToolCallDeltaCallback is { } written:
                var piece = Piece(frame);
                await EventAsync(() => written(piece));
                break;
            case NativeFrameTypes.Subagent when _request.SubagentActivityCallback is { } subagent:
                var activity = frame.Subagent ?? throw Violation("A subagent frame named no activity.");
                await EventAsync(() => subagent(activity));
                break;
            case NativeFrameTypes.Usage when _request.UsageUpdatedCallback is { } usage:
                ValidateUsage(frame.Usage);
                await EventAsync(() => { usage(frame.Usage!); return ValueTask.CompletedTask; });
                break;
            case NativeFrameTypes.Output when _request.OutputCompletedCallback is { } output:
                var items = ProviderResultContract.ValidateOrderedOutput(frame.Output ?? throw Violation("An output frame had no items."));
                Dispatch(frame.Seq, async token =>
                {
                    await output(items, token);
                    return new NativeTurnReply(frame.Seq);
                }, onAccepted: ClearPartial);
                break;
            case NativeFrameTypes.Tool when _request.OrderedToolCallback is not null:
                DispatchTool(frame);
                break;
            case NativeFrameTypes.Cancel:
                CancelCallback(frame.Target ?? throw Violation("A cancel frame named no target."));
                break;
            case NativeFrameTypes.GuidanceStarted when _request.Guidance is { } guidance:
                Dispatch(frame.Seq, async token => { await guidance.Started(Text(frame), token); return new NativeTurnReply(frame.Seq); });
                break;
            case NativeFrameTypes.GuidancePrepare when _request.Guidance is { } guidance:
                Dispatch(frame.Seq, async token =>
                {
                    if (await guidance.Prepare(token) is not { } offer) return new NativeTurnReply(frame.Seq);
                    var id = Guid.NewGuid();
                    lock (_offers) _offers.Add(id, offer);
                    return new NativeTurnReply(frame.Seq, OfferId: id, OfferContent: offer.Content);
                });
                break;
            case NativeFrameTypes.GuidanceBeforeSend when _request.Guidance is not null:
                var beforeSend = Offer(frame);
                Dispatch(frame.Seq, async token => new NativeTurnReply(frame.Seq, Flag: await beforeSend.BeforeSend(token)));
                break;
            case NativeFrameTypes.GuidanceSettled when _request.Guidance is not null:
                var settled = Offer(frame);
                var accepted = frame.Flag ?? throw Violation("A guidance settlement had no outcome.");
                lock (_offers) _offers.Remove(frame.Id!.Value);
                Dispatch(frame.Seq, async token => { await settled.Settled(accepted, token); return new NativeTurnReply(frame.Seq); });
                break;
            case NativeFrameTypes.GuidanceCompacted when _request.Guidance is { } guidance:
                Dispatch(frame.Seq, async token => { await guidance.Compacted(token); return new NativeTurnReply(frame.Seq); });
                break;
            case NativeFrameTypes.Steering when _request.Steering is not null:
                RunSteeringInstruction? instruction;
                lock (_steered) _steered.Remove(frame.Id ?? throw Violation("A steering outcome named no instruction."), out instruction);
                if (instruction is null) throw Violation("A native worker settled an unknown steering instruction.");
                if (frame.Flag == true) instruction.Accept(); else instruction.Close();
                break;
            default:
                // A callback the server did not admit for this turn, or a frame type it does not know.
                throw Violation("A native worker sent a frame this turn did not admit.");
        }
    }

    private static string Text(NativeFrame frame) => frame.Text ?? "";

    private HarnessToolCallDelta Piece(NativeFrame frame)
    {
        if (frame with { Target = null, Call = null, Text = null, Flag = null } != new NativeFrame(frame.Seq, NativeFrameTypes.ToolArguments)
            || frame.Target is not (>= 0 and <= int.MaxValue and { } index))
            throw Violation("A native worker's piece of a tool call was malformed.");
        if (frame.Call is { } call)
        {
            if (!_advertised.Contains(call.Name)) throw Violation("A native worker started a tool this turn did not advertise.");
            ProviderResultContract.ValidateToolCallStart(new(call.CallId, call.Name));
        }
        return new((int)index, frame.Call?.CallId, frame.Call?.Name, Text(frame), Dropped: frame.Flag == true);
    }

    private GuidanceOffer Offer(NativeFrame frame)
    {
        GuidanceOffer? offer = null;
        if (frame.Id is { } id) lock (_offers) _offers.TryGetValue(id, out offer);
        return offer ?? throw Violation("A native worker named an unknown guidance offer.");
    }

    // A consumer's failure ends the turn with that failure as the cause, the way it would in-process.
    private async ValueTask EventAsync(Func<ValueTask> callback)
    {
        try { await callback(); }
        catch (Exception exception) { RecordCallbackFailure(exception); }
    }

    private void RecordCallbackFailure(Exception exception)
    {
        Interlocked.CompareExchange(ref _callbackFailure, exception, null);
        BeginCancel();
    }

    private void ClearPartial()
    {
        lock (_partialGate)
        {
            _partialContent.Clear();
            _partialReasoning.Clear();
        }
    }

    private void DispatchTool(NativeFrame frame)
    {
        var wire = frame.Call ?? throw Violation("A tool frame named no call.");
        // A tool frame's call is outside the stream bound and held until answered, so only the call and its preceding output may ride one.
        if (frame with { Call = null, Output = null, Step = null } != new NativeFrame(frame.Seq, NativeFrameTypes.Tool)
            || frame.Step?.Length > HarnessProviderLimits.MaxToolCallIdLength)
            throw Violation("A native worker's tool frame carried fields a tool frame has no use for.");
        var seq = frame.Seq;
        var call = wire.ToCall();
        // The server's own bounds apply to what a worker says the model asked for. The worker cannot name anything but a tool.
        try { ProviderResultContract.ValidateToolCall(call); }
        catch (ProviderProtocolException) { throw Violation("A native worker sent an invalid tool call."); }
        if (call.Refusal is { } refusal ? !ProviderResultContract.ValidText(refusal, ExecTool.MaxErrorLength) : !_advertised.Contains(call.Name))
            throw Violation("A native worker invoked a tool this turn did not advertise.");
        if (wire.OversizedArgumentBytes is <= HarnessProviderLimits.MaxToolArgumentsBytes) throw Violation("A native worker misreported an oversized tool call.");
        var preceding = ProviderResultContract.ValidateOrderedOutput(frame.Output ?? []);
        // That output is held until answered as well, so it counts against the stream's bound like any other output.
        foreach (var item in preceding) _streamBytes += Encoding.UTF8.GetByteCount(item.Content);
        if (_streamBytes > NativeBridgeLimits.MaxStreamBytes) throw Violation("The native worker's stream exceeded its size limit.");
        ClearPartial();
        // A stop was requested: nothing new is dispatched, whatever the worker says it observed before hearing.
        if (Volatile.Read(ref _cancelRequested) != 0)
        {
            Dispatch(seq, _ => Task.FromResult(new NativeTurnReply(seq, NativeTurnReply.ErrorCancelled)));
            return;
        }
        Dispatch(seq, async token =>
        {
            var result = await _request.OrderedToolCallback!(new(call, preceding, frame.Step), token);
            if (result is null) throw new InvalidOperationException("Provider tool callback returned no result.");
            // Neither native adapter accepts these. Failing here is what they would do on their side.
            if (result.Audio is not null) throw new ProviderProtocolException($"{_provider.Type} tool output does not support raw audio input.");
            if (result.Video is not null) throw new ProviderProtocolException($"{_provider.Type} tool output does not support native video input.");
            return new NativeTurnReply(seq, Tool: new(result.Content, result.Success, result.ContextCheckpointRequested, result.Image?.DataUrl));
        });
    }

    private void Dispatch(long seq, Func<CancellationToken, Task<NativeTurnReply>> work, Action? onAccepted = null)
    {
        CancellationTokenSource token;
        lock (_running)
        {
            if (_running.Count >= NativeBridgeLimits.MaxOutstandingCallbacks) throw Violation("A native worker exceeded its outstanding callback limit.");
            token = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _caller);
            _running.Add(seq, token);
            _callbacks.RemoveAll(task => task.IsCompleted);
        }
        Task task = Task.Run(async () =>
        {
            NativeTurnReply reply;
            try
            {
                reply = await work(token.Token);
                onAccepted?.Invoke();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { reply = new(seq, NativeTurnReply.ErrorCancelled); }
            catch (Exception exception)
            {
                RecordCallbackFailure(exception);
                reply = new(seq, NativeTurnReply.ErrorFailed);
            }
            finally
            {
                lock (_running) _running.Remove(seq);
                token.Dispose();
            }
            // A stop that ended the callback goes first, so the worker ends its turn as stopped and not on a failed tool.
            if (reply.Error == NativeTurnReply.ErrorCancelled && _caller.IsCancellationRequested) await BeginCancel();
            // The result is recorded on this side already. Failing to tell the worker cannot change that, and never causes a rerun.
            try { await _worker.PostTurnAsync(_call, "reply", reply, CancellationToken.None); }
            catch (NativeBridgeConflictException) { /* The native side cancelled this callback, or the turn ended first. */ }
            catch (Exception exception) when (exception is IOException or HttpRequestException or System.Net.Sockets.SocketException or OperationCanceledException
                or ProviderUnavailableException or ArgumentException or ProviderProtocolException)
            {
                Interlocked.CompareExchange(ref _bridgeFailure, exception, null);
            }
        });
        lock (_running) _callbacks.Add(task);
    }

    private void CancelCallback(long target)
    {
        CancellationTokenSource? running;
        lock (_running) _running.TryGetValue(target, out running);
        // The callback may have just finished. A cancel names something the worker sent, so the target must be in the past.
        if (target <= 0 || target >= _sequence) throw Violation("A native worker cancelled a frame it never sent.");
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { /* It finished as this arrived. */ }
    }

    private async Task PumpSteeringAsync(IRunSteeringSource source)
    {
        try
        {
            await foreach (var instruction in source.ReadAllAsync(_steeringStop.Token))
            {
                var id = Guid.NewGuid();
                lock (_steered) _steered.Add(id, instruction);
                try { await _worker.PostTurnAsync(_call, "steer", new NativeSteerRequest(id, instruction.Content), _steeringStop.Token); }
                catch (Exception exception) when (exception is IOException or HttpRequestException or System.Net.Sockets.SocketException
                    || exception is OperationCanceledException && !_steeringStop.IsCancellationRequested)
                {
                    // Lost, or not answered within the control deadline: the worker may still have offered it. Its steering
                    // frame settles it, or the turn's end closes it. A lost bridge ends the turn through the read loop.
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The worker answered with a refusal: it never offered this instruction and sends no frame for it.
                    lock (_steered) _steered.Remove(id);
                    instruction.Reject(exception);
                }
            }
        }
        catch (OperationCanceledException) when (_steeringStop.IsCancellationRequested) { /* The turn ended; its lane ends with it. */ }
    }

    private async Task StopAsync(Task? steering)
    {
        await _steeringStop.CancelAsync();
        if (steering is not null) await steering;
        RunSteeringInstruction[] unsettled;
        lock (_steered) { unsettled = _steered.Values.ToArray(); _steered.Clear(); }
        foreach (var instruction in unsettled) instruction.Close();
        _steeringStop.Dispose();
        await _cancelRequest;
        // A provider may stop before a tool finishes its cleanup. Tools settle under their own cancellation, as they do in-process.
        Task[] callbacks;
        lock (_running)
        {
            foreach (var running in _running.Values)
            {
                try { running.Cancel(); }
                catch (ObjectDisposedException) { /* It finished as this ran. */ }
            }
            callbacks = _callbacks.ToArray();
        }
        await Task.WhenAll(callbacks);
    }
}
