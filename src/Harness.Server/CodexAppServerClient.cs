using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

[Flags]
internal enum CodexNativeRefreshFailureCode { None = 0, Expired = 1, Reused = 2, Revoked = 4, InvalidGrant = 8 }

internal sealed record CodexNativeAuthenticationDiagnostic(
    bool SawRefreshFailure, CodexNativeRefreshFailureCode Codes, bool Truncated);

internal sealed class CodexAppServerClient(ICodexAppServerProcessFactory processFactory)
{
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    // Visual tool data has a separate encoded-frame allowance. The attachment
    // file ceiling does not imply every raw file fits its Base64/frame envelope.
    // A frame carries one tool response, never the conversation transcript.
    internal const int MaxImageMessageBytes =
        HarnessProviderLimits.MaxProviderRequestBytes + HarnessProviderLimits.MaxMediaInputBytes;
    // The app-server's stdio is newline framed. A new conversation's transcript
    // or tool definitions need the serialized conversation budget, separate
    // from the 1 MiB limit on ordinary requests and incoming messages.
    internal const int MaxConversationMessageBytes = HarnessProviderLimits.MaxConversationRequestBytes;
    internal const int MaxMessageBytes = 1_048_576;
    // A completed assistant item repeats its full text. JSON can expand each
    // ASCII control character to six bytes while retaining the decoded text.
    internal const int MaxAssistantCompletionMessageBytes =
        6 * HarnessProviderLimits.MaxAssistantContentBytes + MaxMessageBytes;
    internal const int MaxStderrBytes = 8_192;
    internal const int MaxErrorLength = 1_000;

    // The connection host owns startup, initialization and quarantine of a failed
    // start (CodexAppServerConnectionHost.AcquireAsync).
    internal CodexAppServerConnection CreateConnection(
        CodexAppServerLaunchOptions options, bool protectCredentialWriter = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new CodexAppServerConnection(processFactory.Start(options), protectCredentialWriter);
    }

    internal static async Task InitializeConnectionAsync(
        CodexAppServerConnection connection,
        CodexAppServerProtocol.ClientInfo clientInfo,
        TimeSpan? initializeTimeout,
        CancellationToken cancellationToken,
        CodexAppServerProtocol.InitializeCapabilities? capabilities)
    {
        ValidateClientInfo(clientInfo);
        var response = await connection.RequestAsync<CodexAppServerProtocol.InitializeResponse>(
            CodexAppServerProtocol.InitializeMethod,
            new CodexAppServerProtocol.InitializeParams(clientInfo, capabilities),
            initializeTimeout ?? DefaultRequestTimeout,
            cancellationToken);
        ValidateInitializeResponse(response);
        await connection.NotifyAsync(
            CodexAppServerProtocol.InitializedMethod,
            parameters: null,
            initializeTimeout ?? DefaultRequestTimeout,
            cancellationToken);
        connection.InitializeResponse = response;
    }

    internal static void ValidateClientInfo(CodexAppServerProtocol.ClientInfo clientInfo)
    {
        ArgumentNullException.ThrowIfNull(clientInfo);
        if (string.IsNullOrWhiteSpace(clientInfo.Name) || string.IsNullOrWhiteSpace(clientInfo.Version))
            throw new ArgumentException("Codex app-server client name and version are required.", nameof(clientInfo));
    }

    private static void ValidateInitializeResponse(CodexAppServerProtocol.InitializeResponse response)
    {
        if (response is null
            || string.IsNullOrWhiteSpace(response.UserAgent)
            || string.IsNullOrWhiteSpace(response.PlatformFamily)
            || string.IsNullOrWhiteSpace(response.PlatformOs)
            || string.IsNullOrWhiteSpace(response.CodexHome)
            || !Path.IsPathFullyQualified(response.CodexHome))
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid initialize response.");
    }
}

internal sealed class CodexAppServerConnection : IAsyncDisposable
{
    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 64,
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    // JSON-RPC is not embedded in HTML. Avoid expanding '+' in base64 to six
    // characters, which could otherwise reject a valid image at the frame bound.
    internal static readonly JsonSerializerOptions ImageJsonOptions = new(JsonOptions)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
    private const int ObserverQueueCapacity = 64;
    // Refusals of requests no turn collects are written asynchronously; a native that
    // floods them faster than stdin accepts them fails the connection instead.
    internal const int MaxPendingRefusals = 64;
    internal const long UncollectedRequestErrorCode = -32600;
    internal const string UncollectedRequestError =
        "No active Harness turn owns this Codex request; it was not executed.";

    private readonly ICodexAppServerProcess _process;
    private readonly bool _nativeCredentialWritersPossible;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly OwnedCancellationSignal _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly TaskCompletionSource _cancellationCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();
    private readonly TaskCompletionSource _writeCallsDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _writeIoDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<InboundMessage> _observerQueue = Channel.CreateBounded<InboundMessage>(
        new BoundedChannelOptions(ObserverQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
    private int _pendingRefusals;
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _exitTask;
    private readonly Task _observerTask;
    private readonly object _stderrLock = new();
    private readonly byte[] _stderr = new byte[CodexAppServerClient.MaxStderrBytes];
    private int _stderrLength;
    private bool _stderrTruncated;
    private bool _stderrReachedEof;
    private long _nextRequestId;
    private int _droppedObserverMessageCount;
    private Exception? _terminalFailure;
    private Exception? _shutdownFailure;
    private Task? _disposeTask;
    private int _activeWriteCalls;
    private int _activeWriteIo;
    private Task? _cleanupTask;
    private bool _credentialWriterProtected;
    private bool _credentialPhysicalExitVerified;
    private bool _credentialExitVerified;
    private bool _processCleanupFailed;
    private Task? _credentialRetirementTask;
    private readonly HashSet<CodexAppServerNotificationCollector> _notificationCollectors = [];
    private long _inboundSequence;
    private CodexAppServerProtocol.RateLimitSnapshot? _rateLimits;
    private int _disposed;

    internal CodexAppServerConnection(ICodexAppServerProcess process, bool protectCredentialWriter = false)
    {
        _process = process;
        _nativeCredentialWritersPossible = process.MayPersistCredentials;
        _credentialWriterProtected = protectCredentialWriter || _nativeCredentialWritersPossible;
        _lifetimeToken = _lifetime.Token;
        _observerTask = DispatchObserversAsync();
        _stdoutTask = ReadStdoutAsync();
        _stderrTask = ReadStderrAsync();
        _exitTask = WatchExitAsync();
    }

    internal event Action<CodexAppServerNotification>? NotificationReceived;
    internal CodexAppServerProtocol.InitializeResponse? InitializeResponse { get; set; }
    internal bool HasExited => _process.HasExited;
    // The transport failed (malformed frame, overflow, interrupted write). A
    // credential-protected native process survives that failure, but this
    // connection can no longer carry requests and must be retired, not reused.
    internal bool IsTerminal
    {
        get { lock (_stateLock) return _terminalFailure is not null; }
    }
    internal int DroppedObserverMessageCount => Volatile.Read(ref _droppedObserverMessageCount);
    /// <summary>
    /// The signed-in account's usage as Codex last reported it. Codex sends it just before the end of a turn that a usage limit
    /// ended, but names no thread, so no turn's collector gets it.
    /// </summary>
    internal CodexAppServerProtocol.RateLimitSnapshot? RateLimits => Volatile.Read(ref _rateLimits);

    internal void ProtectCredentialWriter()
    {
        lock (_stateLock)
        {
            // A terminal native transport still owns its permanently protected
            // process. Reauthentication must be able to drain that process; it
            // does not revive the transport or add protection after a kill.
            if (_nativeCredentialWritersPossible && _credentialWriterProtected) return;
            ThrowIfTerminalLocked();
            _credentialWriterProtected = true;
        }
    }

    internal void ReleaseCredentialWriterProtection()
    {
        // A successful login joins that login's producer, but native startup,
        // routing and execution can still refresh the same account afterwards.
        // Only verified normal process exit settles those possible writers.
        lock (_stateLock)
            _credentialWriterProtected = _nativeCredentialWritersPossible && !_credentialExitVerified;
    }


    private bool CredentialExitVerified
    {
        get { lock (_stateLock) return _credentialExitVerified; }
    }

    internal bool HasUnsettledProcessOwnership
    {
        get
        {
            lock (_stateLock)
                return _credentialWriterProtected
                    || _credentialRetirementTask is not null && !_credentialExitVerified
                    || Volatile.Read(ref _processCleanupFailed)
                    || _nativeCredentialWritersPossible && _disposed != 0
                        && (_cleanupTask?.IsCompletedSuccessfully != true || Volatile.Read(ref _shutdownFailure) is not null);
        }
    }

    internal bool IsRetirementComplete
    {
        get
        {
            lock (_stateLock)
                return _cleanupTask?.IsCompletedSuccessfully == true
                    && Volatile.Read(ref _shutdownFailure) is null
                    && !_credentialWriterProtected
                    && (_credentialRetirementTask is null || _credentialExitVerified)
                    && !Volatile.Read(ref _processCleanupFailed);
        }
    }

    internal Task RetirementCompletion
    {
        get { lock (_stateLock) return _cleanupTask ?? _disposeTask ?? Task.CompletedTask; }
    }

    // Observations only: never use vendor stderr as account or continuation
    // authority. Only fixed classifications leave this bounded private buffer.
    internal CodexNativeAuthenticationDiagnostic SnapshotAuthenticationDiagnostic()
    {
        lock (_stderrLock)
        {
            var text = Encoding.UTF8.GetString(_stderr, 0, _stderrLength);
            var codes = CodexNativeRefreshFailureCode.None;
            var sawRefreshFailure = false;
            foreach (var line in text.Split('\n'))
            {
                if (!line.Contains("codex_login::auth::manager", StringComparison.Ordinal)
                    || !line.Contains("Failed to refresh token", StringComparison.Ordinal)) continue;
                sawRefreshFailure = true;
                if (line.Contains("refresh_token_expired", StringComparison.Ordinal))
                    codes |= CodexNativeRefreshFailureCode.Expired;
                if (line.Contains("refresh_token_reused", StringComparison.Ordinal))
                    codes |= CodexNativeRefreshFailureCode.Reused;
                if (line.Contains("refresh_token_invalidated", StringComparison.Ordinal))
                    codes |= CodexNativeRefreshFailureCode.Revoked;
                if (line.Contains("invalid_grant", StringComparison.Ordinal))
                    codes |= CodexNativeRefreshFailureCode.InvalidGrant;
            }
            return new(sawRefreshFailure, codes, _stderrTruncated);
        }
    }

    internal Task RetireCredentialWriterAsync()
    {
        lock (_stateLock)
        {
            if (!_credentialWriterProtected && _credentialRetirementTask is null)
                throw new InvalidOperationException("Codex credential writer protection is required for graceful retirement.");
            return _credentialRetirementTask ??= RetireCredentialWriterCoreAsync();
        }
    }

    private async Task RetireCredentialWriterCoreAsync()
    {
        await Task.Yield();
        FailConnection(new CodexAppServerProtocolException("Codex credential-writer transport is retiring gracefully."));
        // A partially accepted frame must finish before EOF. New writes fail
        // against the terminal state, but output remains drained until real exit.
        await _writeCallsDrained.Task;
        await _writeIoDrained.Task;
        Exception? inputFailure = null;
        try { _process.CloseStandardInput(); }
        catch (Exception exception)
        {
            inputFailure = exception;
            RecordShutdownFailure(exception);
        }
        // Deliberately owned beyond any caller's bounded wait. Native Tokio
        // runtime drop joins nonabortable persistence; an EOF event is not exit.
        await _process.WaitForExitAsync(CancellationToken.None);
        if (!_process.HasExited)
            throw new CodexAppServerProtocolException("Codex graceful retirement did not establish physical process exit.");
        // Physical exit permits resource reclamation after the output consumers
        // finish. Only normal exit qualifies the native runtime's writer join.
        lock (_stateLock) _credentialPhysicalExitVerified = true;
        if (_process.ExitCode is not 0)
            throw new CodexAppServerProtocolException("Codex credential retirement did not establish normal native runtime exit.");
        if (_nativeCredentialWritersPossible)
        {
            // Physical exit closes the native pipe, but its buffered tail can
            // still be pending. Keep protection until actual stderr EOF; a
            // bounded caller can leave this owned drain quarantined.
            await _stderrTask;
            lock (_stderrLock)
                if (!_stderrReachedEof)
                    throw new CodexAppServerProtocolException("Codex native stderr capture ended without proven EOF.");
        }
        lock (_stateLock)
        {
            _credentialExitVerified = true;
            _credentialWriterProtected = false;
        }
        try { _lifetime.Cancel(); }
        catch (Exception exception)
        {
            Volatile.Write(ref _processCleanupFailed, true);
            RecordShutdownFailure(exception);
        }
        if (inputFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inputFailure).Throw();
    }

    internal CodexAppServerNotificationCollector CollectProtocolNotifications(
        string? threadId = null)
    {
        lock (_stateLock)
        {
            ThrowIfTerminalLocked();
            if (_notificationCollectors.Any(collector =>
                    string.Equals(collector.ThreadId, threadId, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    "Codex app-server collection is already active for this thread scope.");
            var collector = new CodexAppServerNotificationCollector(this, threadId);
            _notificationCollectors.Add(collector);
            return collector;
        }
    }

    internal async Task<T> RequestAsync<T>(
        string method,
        object? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var requestTimeout = timeout ?? CodexAppServerClient.DefaultRequestTimeout;
        if (requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        using var timeoutSource = new CancellationTokenSource(requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutSource.Token);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        ObserveFault(completion.Task);
        long id;
        lock (_stateLock)
        {
            ThrowIfTerminalLocked();
            id = Interlocked.Increment(ref _nextRequestId);
            if (!_pending.TryAdd(id, completion))
                throw new InvalidOperationException("Codex app-server request ID collision.");
        }

        try
        {
            await WriteMessageAsync(new ClientRequest(id, method, parameters), linked.Token);
            JsonElement result;
            try
            {
                result = await completion.Task.WaitAsync(linked.Token);
            }
            // The reader completes the answer before it reads the next line, but the wait observes that completion one
            // thread-pool hop later, so a cancellation caused by a later line (turn/completed after an answered
            // turn/steer) could win and report an answered request as never answered. An answer already read stands.
            catch (OperationCanceledException) when (completion.Task.IsCompletedSuccessfully)
            {
                result = completion.Task.Result;
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                     && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Codex app-server request '{Bound(method)}' exceeded its configured timeout.");
            }

            try
            {
                return result.Deserialize<T>(JsonOptions)
                    ?? throw new JsonException("Response result was null.");
            }
            catch (JsonException exception)
            {
                throw new CodexAppServerProtocolException(
                    $"Codex app-server returned an invalid result for '{Bound(method)}'.", exception);
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Codex app-server request '{Bound(method)}' exceeded its configured timeout.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    internal Task NotifyAsync(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default) =>
        NotifyAsync(method, parameters, CodexAppServerClient.DefaultRequestTimeout, cancellationToken);

    internal async Task NotifyAsync(
        string method,
        object? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutSource.Token);
        try
        {
            await WriteMessageAsync(new { method, @params = parameters }, linked.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Codex app-server notification '{Bound(method)}' exceeded its configured timeout.");
        }
    }

    internal Task RespondAsync(
        CodexAppServerRequest request,
        object? result,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RespondAsync(request.Id, result, timeout, cancellationToken);
    }

    internal async Task RespondAsync(
        JsonElement id,
        object? result,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var responseId = ValidateAndCloneServerRequestId(id);
        await WriteWithTimeoutAsync(
            new ServerResultResponse(responseId, result),
            "server-request result response",
            timeout,
            cancellationToken);
    }

    internal Task RespondErrorAsync(
        CodexAppServerRequest request,
        long code,
        string message,
        object? data = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RespondErrorAsync(request.Id, code, message, data, timeout, cancellationToken);
    }

    internal async Task RespondErrorAsync(
        JsonElement id,
        long code,
        string message,
        object? data = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        var responseId = ValidateAndCloneServerRequestId(id);
        await WriteWithTimeoutAsync(
            new ServerErrorResponse(responseId, new ServerError(code, Bound(message), data)),
            "server-request error response",
            timeout,
            cancellationToken);
    }

    private async Task WriteWithTimeoutAsync(
        object message,
        string operation,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var writeTimeout = timeout ?? CodexAppServerClient.DefaultRequestTimeout;
        if (writeTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var timeoutSource = new CancellationTokenSource(writeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeoutSource.Token);
        try
        {
            await WriteMessageAsync(message, linked.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex app-server {operation} exceeded its configured timeout.");
        }
    }

    private async Task WriteMessageAsync(object message, CancellationToken cancellationToken)
    {
        BeginWriteCall();
        try
        {
            await WriteMessageCoreAsync(message, cancellationToken);
        }
        finally
        {
            EndWriteCall();
        }
    }

    private async Task WriteMessageCoreAsync(object message, CancellationToken cancellationToken)
    {
        byte[] frame;
        try
        {
            var imageResponse = message is ServerResultResponse
            { Result: CodexAppServerProtocol.DynamicToolCallResponse response }
                && response.ContentItems.Any(item => item.Type == "inputImage");
            var payload = JsonSerializer.SerializeToUtf8Bytes(message, imageResponse ? ImageJsonOptions : JsonOptions);
            var maximum = message switch
            {
                ClientRequest { Method: CodexAppServerProtocol.ThreadStartMethod, Params: CodexAppServerProtocol.ThreadStartParams }
                    or ClientRequest { Method: CodexAppServerProtocol.ThreadInjectItemsMethod, Params: CodexAppServerProtocol.ThreadInjectItemsParams }
                    or ClientRequest { Method: CodexAppServerProtocol.TurnStartMethod, Params: CodexAppServerProtocol.TurnStartParams }
                    => CodexAppServerClient.MaxConversationMessageBytes,
                _ => imageResponse ? CodexAppServerClient.MaxImageMessageBytes : CodexAppServerClient.MaxMessageBytes
            };
            if (payload.Length > maximum)
                throw new CodexAppServerProtocolException(message is ClientRequest request
                    ? $"Codex app-server request '{Bound(request.Method)}' needs {payload.Length} serialized bytes and exceeds its {maximum}-byte limit."
                    : $"Codex app-server message exceeded its {maximum}-byte limit.");
            frame = new byte[payload.Length + 1];
            payload.CopyTo(frame, 0);
            frame[^1] = (byte)'\n';
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new CodexAppServerProtocolException("Codex app-server request could not be serialized.", exception);
        }

        var writeStarted = false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _lifetimeToken);
        try
        {
            await _writeLock.WaitAsync(linked.Token);

            Task writeTask;
            lock (_stateLock)
            {
                if (_terminalFailure is not null)
                {
                    _writeLock.Release();
                    throw _terminalFailure;
                }
                _activeWriteIo++;
                writeStarted = true;
                writeTask = WriteFrameAndReleaseAsync(frame, linked.Token);
            }
            ObserveWriteIo(writeTask);
            await writeTask.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (writeStarted)
        {
            if (_lifetimeToken.IsCancellationRequested)
            {
                var terminal = GetTerminalFailure();
                if (terminal is ObjectDisposedException) throw terminal;
                if (!cancellationToken.IsCancellationRequested) throw terminal;
            }
            var failure = ConnectionFailure("Codex app-server stdin write was interrupted; connection terminated.");
            FailConnection(failure);
            throw;
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            throw GetTerminalFailure();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            var failure = ConnectionFailure("Codex app-server stdin closed.", exception);
            FailConnection(failure);
            throw failure;
        }
    }

    private async Task WriteFrameAndReleaseAsync(byte[] frame, CancellationToken cancellationToken)
    {
        try
        {
            await _process.StandardInput.WriteAsync(frame, cancellationToken);
            await _process.StandardInput.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ObserveWriteIo(Task writeTask)
    {
        _ = writeTask.ContinueWith(
            completed =>
            {
                // WriteMessageCoreAsync normally observes this task. This continuation also
                // observes a late fault after a caller has abandoned cancellation-ignoring I/O.
                _ = completed.Exception;
                lock (_stateLock)
                {
                    _activeWriteIo--;
                    if (_terminalFailure is not null && _activeWriteIo == 0)
                        _writeIoDrained.TrySetResult();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            var reader = new BoundedNewlineReader(_process.StandardOutput);
            while (!_lifetimeToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_lifetimeToken);
                if (line is null)
                {
                    FailConnection(ConnectionFailure("Codex app-server stdout closed."));
                    return;
                }
                Dispatch(line);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            FailConnection(exception is CodexAppServerProtocolException
                ? exception
                : ConnectionFailure("Codex app-server stdout failed.", exception));
            bool protectedWriter;
            lock (_stateLock) protectedWriter = _credentialWriterProtected;
            if (protectedWriter)
            {
                // A failed parser has no valid consumers, but unread output
                // must not strand native shutdown behind a full process pipe.
                var discard = new byte[4096];
                try
                {
                    while (await _process.StandardOutput.ReadAsync(discard, _lifetimeToken) != 0) { }
                }
                // A protected writer's lifetime is cancelled only after graceful retirement verified its exit
                // (RetireCredentialWriterCoreAsync), so the pipe can no longer strand it: an unread tail is not a
                // shutdown failure.
                catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested && CredentialExitVerified) { }
                catch (Exception drainFailure) when (drainFailure is IOException or ObjectDisposedException or OperationCanceledException)
                { RecordShutdownFailure(drainFailure); }
            }
        }
        finally
        {
            _observerQueue.Writer.TryComplete();
        }
    }

    private void Dispatch(byte[] line)
    {
        var (document, oversizedAssistantBytes) = ReadInboundDocument(line);

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new CodexAppServerProtocolException("Codex app-server returned a non-object message.");

            var hasMethod = root.TryGetProperty("method", out var methodElement);
            var hasId = root.TryGetProperty("id", out var idElement);
            if (hasMethod)
            {
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                    throw new CodexAppServerProtocolException("Codex app-server mixed request and response fields.");
                if (methodElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(methodElement.GetString()))
                    throw new CodexAppServerProtocolException("Codex app-server returned an invalid method.");
                var method = methodElement.GetString()!;
                if (!TextBounds.IsPersistable(method) || method.Length > CodexAppServerClient.MaxErrorLength)
                    throw new CodexAppServerProtocolException("Codex app-server returned an invalid or oversized method.");
                var parameters = root.TryGetProperty("params", out var paramsElement)
                    ? paramsElement.Clone()
                    : default;
                InboundMessage inbound;
                if (hasId)
                {
                    var request = new CodexAppServerRequest(
                        ValidateAndCloneServerRequestId(idElement), method, parameters);
                    var sequenced = new SequencedServerRequest(
                        Interlocked.Increment(ref _inboundSequence), request);
                    // Every server request is answered. A request goes to the turn that
                    // owns its thread, or an unscoped one to the only active turn (which
                    // fails closed on what it cannot execute); it is written under the
                    // state lock, so a collector that stops cannot miss it (its queued
                    // requests are refused on stop). A request no turn owns (for a finished
                    // turn, or unscoped with no turn active) is refused. An unscoped request
                    // while several turns are active cannot be attributed: the connection fails.
                    var delivered = false;
                    var overflow = false;
                    var ambiguousUnscopedRequest = false;
                    lock (_stateLock)
                    {
                        var owners = _notificationCollectors
                            .Where(collector => collector.AcceptsRequest(parameters)).ToArray();
                        if (owners.Length == 0 && !HasThreadScope(parameters))
                        {
                            var activeTurns = _notificationCollectors
                                .Where(collector => collector.ThreadId is not null).ToArray();
                            if (activeTurns.Length == 1) owners = activeTurns;
                            else if (activeTurns.Length > 1) ambiguousUnscopedRequest = true;
                        }
                        foreach (var collector in owners)
                        {
                            delivered = true;
                            if (!collector.TryWrite(sequenced)) { overflow = true; break; }
                        }
                    }
                    if (ambiguousUnscopedRequest)
                    {
                        FailConnection(ConnectionFailure(
                            "Codex app-server sent an unscoped server request while multiple turns were active."));
                        return;
                    }
                    if (overflow)
                    {
                        FailConnection(ConnectionFailure(
                            $"Codex app-server scoped request queue exceeded its {CodexAppServerNotificationCollector.Capacity}-message capacity."));
                        return;
                    }
                    if (!delivered) RefuseUncollected(request);
                    return;
                }
                else
                {
                    ValidateRequiredNotificationScope(method, parameters);
                    if (method == CodexAppServerProtocol.AccountRateLimitsUpdatedMethod) Volatile.Write(ref _rateLimits, ReadRateLimits(parameters));
                    else if (method == CodexAppServerProtocol.AccountUpdatedMethod) Volatile.Write(ref _rateLimits, null); // Maybe another account's.
                    var notification = new CodexAppServerNotification(method, parameters);
                    var sequenced = new SequencedNotification(
                        Interlocked.Increment(ref _inboundSequence), notification);
                    CodexAppServerNotificationCollector[] collectors;
                    lock (_stateLock) collectors = _notificationCollectors
                        .Where(collector => collector.AcceptsNotification(parameters)).ToArray();
                    if (collectors.Any(collector => !collector.TryWrite(sequenced, oversizedAssistantBytes)))
                    {
                        FailConnection(ConnectionFailure(
                            "Codex app-server protocol-notification queue exceeded its message or assistant completion byte capacity."));
                        return;
                    }
                    // Large, thread-scoped assistant text only has a turn
                    // consumer. Keep it out of the account-observer queue.
                    if (oversizedAssistantBytes != 0) return;
                    inbound = new NotificationMessage(notification);
                }
                if (!_observerQueue.Writer.TryWrite(inbound))
                    Interlocked.Increment(ref _droppedObserverMessageCount);
                return;
            }

            if (!hasId || idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id))
                throw new CodexAppServerProtocolException("Codex app-server returned an uncorrelated response.");
            if (!_pending.TryGetValue(id, out var completion))
            {
                // IDs already issued by this client can legitimately arrive after caller
                // cancellation or timeout. Ignore them without retaining an unbounded tombstone set.
                if (id > 0 && id <= Volatile.Read(ref _nextRequestId)) return;
                throw new CodexAppServerProtocolException("Codex app-server returned an unknown response ID.");
            }

            if (root.TryGetProperty("error", out var error))
            {
                if (root.TryGetProperty("result", out _))
                    throw new CodexAppServerProtocolException("Codex app-server returned an ambiguous response.");
                completion.TrySetException(ParseError(error));
                return;
            }
            if (!root.TryGetProperty("result", out var result))
                throw new CodexAppServerProtocolException("Codex app-server response omitted result and error.");
            completion.TrySetResult(result.Clone());
        }
    }

    // Only a hint for how long to wait: one that cannot be read is none.
    private static CodexAppServerProtocol.RateLimitSnapshot? ReadRateLimits(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return null;
        try { return parameters.Deserialize<CodexAppServerProtocol.AccountRateLimitsUpdatedNotification>(JsonOptions)?.RateLimits; }
        catch (JsonException) { return null; }
    }

    private static (JsonDocument Document, int OversizedAssistantBytes) ReadInboundDocument(byte[] line)
    {
        if (line.Length <= CodexAppServerClient.MaxMessageBytes) return (ParseInboundDocument(line), 0);
        if (line.Length <= CodexAppServerClient.MaxAssistantCompletionMessageBytes)
        {
            var document = ParseInboundDocument(line);
            var transferDocument = false;
            try
            {
                if (IsOversizedAssistantCompletion(document.RootElement, line.Length))
                {
                    transferDocument = true;
                    return (document, line.Length);
                }
                if (BoundTurnCompletionEcho(line, document.RootElement) is { } terminal)
                    return (ParseInboundDocument(terminal), 0);
            }
            finally
            {
                if (!transferDocument) document.Dispose();
            }
        }
        return (ParseInboundDocument(BoundImageEcho(line)), 0);
    }

    private static JsonDocument ParseInboundDocument(byte[] line)
    {
        try
        {
            return JsonDocument.Parse(line, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
        }
        catch (JsonException exception)
        {
            throw new CodexAppServerProtocolException("Codex app-server returned malformed JSON.", exception);
        }
    }

    private static bool IsOversizedAssistantCompletion(JsonElement root, int wireLength)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("id", out _)
            || !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String
            || !method.ValueEquals(CodexAppServerProtocol.ItemCompletedMethod)
            || !root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("item", out var item) || !IsAssistantMessage(item))
            return false;
        ValidateOversizedAssistantText(item, wireLength);
        return true;
    }

    private static byte[]? BoundTurnCompletionEcho(byte[] line, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("id", out _)
            || !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String
            || !method.ValueEquals(CodexAppServerProtocol.TurnCompletedMethod)
            || !root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object
            || !turn.TryGetProperty("itemsView", out var view) || view.ValueKind != JsonValueKind.String
            || !view.ValueEquals("summary")
            || !turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() != 1 || !IsAssistantMessage(items[0]))
            return null;
        ValidateOversizedAssistantText(items[0], line.Length);

        // Codex v0.180.0 repeats its last assistant item in the terminal
        // summary. Harness takes output from the scoped item stream.
        var projected = System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject();
        projected["params"]!["turn"]!.AsObject().Remove("items");
        var bounded = JsonSerializer.SerializeToUtf8Bytes(projected);
        if (bounded.Length > CodexAppServerClient.MaxMessageBytes)
            throw new CodexAppServerProtocolException("Codex app-server turn completion metadata exceeded its frame limit.");
        return bounded;
    }

    private static bool IsAssistantMessage(JsonElement item) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("agentMessage");

    private static void ValidateOversizedAssistantText(JsonElement item, int wireLength)
    {
        if (!item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String
            || text.GetString() is not { } content || !TextBounds.IsPersistable(content)
            || Encoding.UTF8.GetByteCount(content) > HarnessProviderLimits.MaxAssistantContentBytes)
            throw new CodexAppServerProtocolException(
                "Codex app-server assistant completion exceeded its decoded text limit or contained invalid text.");
        if (wireLength - Encoding.UTF8.GetByteCount(text.GetRawText()) > CodexAppServerClient.MaxMessageBytes)
            throw new CodexAppServerProtocolException("Codex app-server assistant completion metadata exceeded its frame limit.");
    }

    private async Task DispatchObserversAsync()
    {
        try
        {
            await foreach (var inbound in _observerQueue.Reader.ReadAllAsync(_lifetimeToken))
            {
                if (inbound is NotificationMessage notification)
                    InvokeSafely(NotificationReceived, notification.Value);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
    }

    private static CodexAppServerRemoteException ParseError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object
            || !error.TryGetProperty("code", out var codeElement)
            || !codeElement.TryGetInt64(out var code)
            || !error.TryGetProperty("message", out var messageElement)
            || messageElement.ValueKind != JsonValueKind.String)
            return new CodexAppServerRemoteException(0, "Codex app-server returned an invalid error response.");
        return new CodexAppServerRemoteException(code, messageElement.GetString() ?? "");
    }

    private static bool HasThreadScope(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("threadId", out var thread)
        && thread.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(thread.GetString());

    private static void ValidateRequiredNotificationScope(string method, JsonElement parameters)
    {
        // These pinned v2 notifications are turn data, not global observations.
        // A missing/invalid required thread identity cannot be attributed safely
        // to one collector and must not disappear before a later valid terminal.
        if (method is not (CodexAppServerProtocol.AgentMessageDeltaMethod
            or CodexAppServerProtocol.ReasoningTextDeltaMethod
            or CodexAppServerProtocol.ReasoningSummaryTextDeltaMethod
            or CodexAppServerProtocol.ItemStartedMethod
            or CodexAppServerProtocol.ItemCompletedMethod
            or CodexAppServerProtocol.ThreadTokenUsageUpdatedMethod
            or CodexAppServerProtocol.TurnCompletedMethod)) return;
        if (!HasThreadScope(parameters)
            || !TextBounds.IsPersistable(parameters.GetProperty("threadId").GetString()!))
            throw new CodexAppServerProtocolException("Codex app-server returned turn data without a valid thread identity.");
    }

    private async Task ReadStderrAsync()
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var read = await _process.StandardError.ReadAsync(buffer, _lifetimeToken);
                if (read == 0)
                {
                    lock (_stderrLock) _stderrReachedEof = true;
                    return;
                }
                lock (_stderrLock)
                {
                    var copy = Math.Min(read, _stderr.Length - _stderrLength);
                    if (copy > 0)
                    {
                        buffer.AsSpan(0, copy).CopyTo(_stderr.AsSpan(_stderrLength));
                        _stderrLength += copy;
                    }
                    if (copy < read) _stderrTruncated = true;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            if (_nativeCredentialWritersPossible)
                lock (_stderrLock) _stderrTruncated = true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            if (_nativeCredentialWritersPossible)
                lock (_stderrLock) _stderrTruncated = true;
        }
    }

    private async Task WatchExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync(_lifetimeToken);
            if (!_lifetimeToken.IsCancellationRequested)
                FailConnection(ConnectionFailure(
                    $"Codex app-server exited{(_process.ExitCode is int code ? $" with code {code}" : "")}."));
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_lifetimeToken.IsCancellationRequested)
                FailConnection(ConnectionFailure("Codex app-server exit watcher failed.", exception));
        }
    }

    private CodexAppServerProtocolException ConnectionFailure(string message, Exception? inner = null)
    {
        if (_nativeCredentialWritersPossible)
        {
            var diagnostic = SnapshotAuthenticationDiagnostic();
            return new CodexAppServerProtocolException(Bound(message
                + $" Native authentication diagnostic: observed={diagnostic.SawRefreshFailure}, codes={diagnostic.Codes}, truncated={diagnostic.Truncated}."), inner);
        }
        string stderr;
        bool truncated;
        lock (_stderrLock)
        {
            stderr = Encoding.UTF8.GetString(_stderr, 0, _stderrLength).Trim();
            truncated = _stderrTruncated;
        }
        if (stderr.Length == 0)
            return new CodexAppServerProtocolException(Bound(message), inner);

        const string stderrPrefix = " Stderr: ";
        const string truncationMarker = " [truncated]";
        var prefix = Bound(message);
        var available = Math.Max(0, CodexAppServerClient.MaxErrorLength - prefix.Length - stderrPrefix.Length);
        var includeMarker = truncated || stderr.Length > available;
        if (includeMarker) available = Math.Max(0, available - truncationMarker.Length);
        var boundedStderr = stderr.Length <= available ? stderr : stderr[..available];
        var surfaced = prefix + stderrPrefix + boundedStderr + (includeMarker ? truncationMarker : "");
        return new CodexAppServerProtocolException(Bound(surfaced), inner);
    }

    private void FailConnection(Exception exception)
    {
        CodexAppServerNotificationCollector[] collectors;
        bool protectWriter;
        lock (_stateLock)
        {
            if (_terminalFailure is not null) return;
            _terminalFailure = exception;
            foreach (var completion in _pending.Values)
                completion.TrySetException(exception);
            if (_activeWriteCalls == 0) _writeCallsDrained.TrySetResult();
            if (_activeWriteIo == 0) _writeIoDrained.TrySetResult();
            collectors = _notificationCollectors.ToArray();
            protectWriter = _credentialWriterProtected;
        }
        // Cancellation invokes arbitrary process/stream callbacks. Keep both the
        // signal and owned process alive until they return, outside the state gate.
        if (!protectWriter)
        {
            try { _lifetime.Cancel(); }
            catch (Exception cancellationFailure) { RecordShutdownFailure(cancellationFailure); }
        }
        try
        {
            _observerQueue.Writer.TryComplete(exception);
            foreach (var collector in collectors) collector.Complete(exception);
            if (!protectWriter)
            {
                try { _process.Kill(); }
                catch (Exception killException) when (killException is InvalidOperationException or NotSupportedException) { }
                catch (Exception killFailure) { RecordShutdownFailure(killFailure); }
            }
        }
        finally { _cancellationCompleted.TrySetResult(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = 1;
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Publish the coalesced task before callbacks can reenter the connection.
        await Task.Yield();
        FailConnection(new ObjectDisposedException(nameof(CodexAppServerConnection)));
        Task? credentialRetirement;
        lock (_stateLock)
            credentialRetirement = _credentialWriterProtected
                ? _credentialRetirementTask ??= RetireCredentialWriterCoreAsync()
                : _credentialRetirementTask;
        if (credentialRetirement is null)
        {
            try { _process.Kill(); }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException) { }
        }
        var background = Task.WhenAll(_stdoutTask, _stderrTask, _exitTask, _observerTask);
        await ObserveBoundedAsync(Task.WhenAll(background, _writeCallsDrained.Task));

        Task cleanup;
        lock (_stateLock)
            cleanup = _cleanupTask ??= CleanupAsync(background, credentialRetirement);
        await ObserveBoundedAsync(cleanup);
        if (_shutdownFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_shutdownFailure).Throw();
    }

    private async Task CleanupAsync(Task background, Task? credentialRetirement)
    {
        await Task.Yield();
        await _cancellationCompleted.Task;
        await _writeCallsDrained.Task;
        await _writeIoDrained.Task;
        if (credentialRetirement is not null)
        {
            try { await credentialRetirement; }
            catch (Exception failure) { RecordShutdownFailure(failure); }
            lock (_stateLock)
            {
                if (!_credentialPhysicalExitVerified)
                    throw new CodexAppServerProtocolException("Codex credential writer is quarantined without proven exit.", _shutdownFailure);
            }
            // A nonzero exit keeps authentication quarantined, but its process
            // handle need not remain alive after every stream consumer settles.
        }
        await ObserveAsync(background);
        try { _process.CloseStandardInput(); }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        try
        {
            await _process.DisposeAsync();
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _processCleanupFailed, true);
            RecordShutdownFailure(exception);
        }
        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    private void RecordShutdownFailure(Exception failure)
    {
        Exception? observed;
        Exception next;
        do
        {
            observed = Volatile.Read(ref _shutdownFailure);
            if (ReferenceEquals(observed, failure)
                || observed is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(error => ReferenceEquals(error, failure)))
                return;
            next = observed is null ? failure : new AggregateException(observed, failure);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _shutdownFailure, next, observed), observed));
    }

    private void BeginWriteCall()
    {
        lock (_stateLock)
        {
            ThrowIfTerminalLocked();
            _activeWriteCalls++;
        }
    }

    private void EndWriteCall()
    {
        lock (_stateLock)
        {
            _activeWriteCalls--;
            if (_terminalFailure is not null && _activeWriteCalls == 0)
                _writeCallsDrained.TrySetResult();
        }
    }

    private Exception GetTerminalFailure()
    {
        lock (_stateLock)
            return _terminalFailure
                ?? new CodexAppServerProtocolException("Codex app-server connection terminated.");
    }

    private void ThrowIfTerminalLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_terminalFailure is not null)
            throw _terminalFailure;
    }

    private static JsonElement ValidateAndCloneServerRequestId(JsonElement id)
    {
        if (id.ValueKind == JsonValueKind.String)
        {
            var value = id.GetString();
            if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) > CodexAppServerClient.MaxErrorLength)
                throw new ArgumentException("Codex app-server request ID string was invalid.", nameof(id));
            return id.Clone();
        }
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out _)) return id.Clone();
        throw new ArgumentException("Codex app-server request ID must be a string or 64-bit integer.", nameof(id));
    }

    private static void InvokeSafely<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (var registeredHandler in handlers.GetInvocationList())
        {
            var handler = (Action<T>)registeredHandler;
            try { handler(value); }
            catch { /* Protocol I/O must not be torn down by observer code. */ }
        }
    }

    private static async Task ObserveBoundedAsync(Task task)
    {
        try { await task.WaitAsync(ShutdownTimeout); }
        catch (TimeoutException) { }
        catch (Exception) { /* Terminal background failures are observed during disposal. */ }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (Exception) { /* Terminal background failures are observed during deferred cleanup. */ }
    }

    private static string Bound(string value) =>
        TextBounds.Truncate(value, CodexAppServerClient.MaxErrorLength);

    internal void StopCollectingProtocolNotifications(CodexAppServerNotificationCollector collector)
    {
        // Completed under the lock that Dispatch writes under: nothing reaches this
        // collector afterwards, and requests it still holds are refused, not dropped.
        lock (_stateLock)
        {
            _notificationCollectors.Remove(collector);
            collector.Complete();
        }
        while (collector.TryReadRequest(out var queued)) RefuseUncollected(queued.Value);
    }

    // Answers a request that no turn will execute. Dispatch runs on the stdout reader
    // and must not wait for stdin, so the error response is written asynchronously; the
    // write is a tracked write call, so disposal joins it. Without a transport (terminal
    // connection) there is nobody left to answer and the native sees the connection end.
    internal void RefuseUncollected(CodexAppServerRequest request)
    {
        if (Interlocked.Increment(ref _pendingRefusals) > MaxPendingRefusals)
        {
            Interlocked.Decrement(ref _pendingRefusals);
            FailConnection(ConnectionFailure(
                $"Codex app-server sent more than {MaxPendingRefusals} unowned requests faster than they could be refused."));
            return;
        }
        _ = RefuseAsync(request);
    }

    private async Task RefuseAsync(CodexAppServerRequest request)
    {
        try
        {
            await Task.Yield();
            await RespondErrorAsync(request, UncollectedRequestErrorCode, UncollectedRequestError,
                timeout: CodexAppServerClient.DefaultRequestTimeout);
        }
        catch (Exception) when (IsTerminal) { }
        catch (Exception failure) { FailConnection(ConnectionFailure("Codex app-server request refusal could not be written.", failure)); }
        finally { Interlocked.Decrement(ref _pendingRefusals); }
    }

    private abstract record InboundMessage;
    private sealed record NotificationMessage(CodexAppServerNotification Value) : InboundMessage;
    private sealed record ClientRequest(long Id, string Method, object? Params);
    private sealed record ServerResultResponse(JsonElement Id, object? Result);
    private sealed record ServerError(long Code, string Message, object? Data);
    private sealed record ServerErrorResponse(JsonElement Id, ServerError Error);

    // Core already owns the tool result. Discard a large echoed payload before
    // fan-out, preserving the existing per-message queue memory budget.
    internal static byte[] BoundImageEcho(byte[] line)
    {
        if (line.Length <= CodexAppServerClient.MaxMessageBytes) return line;
        if (line.Length > CodexAppServerClient.MaxImageMessageBytes)
            throw new CodexAppServerProtocolException("Codex image message exceeded its frame limit.");
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(line)?.AsObject();
            var item = root?["params"]?["item"] as System.Text.Json.Nodes.JsonObject;
            if (root?["method"]?.GetValue<string>() != "item/completed"
                || root.ContainsKey("id") || item?["type"]?.GetValue<string>() != "dynamicToolCall"
                || item["contentItems"] is not System.Text.Json.Nodes.JsonArray contents
                || !contents.Any(content => content?["type"]?.GetValue<string>() == "inputImage"))
                throw new CodexAppServerProtocolException("Codex non-image message exceeded its size limit.");
            item.Remove("contentItems");
            var bounded = JsonSerializer.SerializeToUtf8Bytes(root);
            if (bounded.Length > CodexAppServerClient.MaxMessageBytes)
                throw new CodexAppServerProtocolException("Codex image notification metadata exceeded its size limit.");
            return bounded;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException
            && exception is not CodexAppServerProtocolException)
        {
            throw new CodexAppServerProtocolException("Codex returned an invalid oversized image notification.", exception);
        }
    }

    private sealed class BoundedNewlineReader(Stream stream)
    {
        private readonly byte[] _readBuffer = new byte[16 * 1024];
        private byte[] _lineBuffer = new byte[16 * 1024];
        private int _readOffset;
        private int _readLength;
        private int _lineLength;

        internal async Task<byte[]?> ReadLineAsync(CancellationToken cancellationToken)
        {
            _lineLength = 0;
            while (true)
            {
                if (_readOffset == _readLength)
                {
                    _readLength = await stream.ReadAsync(_readBuffer, cancellationToken);
                    _readOffset = 0;
                    if (_readLength == 0)
                        return _lineLength == 0 ? null : _lineBuffer.AsSpan(0, _lineLength).ToArray();
                }

                var available = _readBuffer.AsSpan(_readOffset, _readLength - _readOffset);
                var newline = available.IndexOf((byte)'\n');
                var copyLength = newline >= 0 ? newline : available.Length;
                Append(available[..copyLength]);
                _readOffset += copyLength;
                if (newline >= 0)
                {
                    _readOffset++;
                    return _lineBuffer.AsSpan(0, _lineLength).ToArray();
                }
            }
        }

        private void Append(ReadOnlySpan<byte> value)
        {
            if (_lineLength > CodexAppServerClient.MaxImageMessageBytes - value.Length)
                throw new CodexAppServerProtocolException(
                    $"Codex app-server message exceeded the {CodexAppServerClient.MaxImageMessageBytes}-byte limit.");
            var required = _lineLength + value.Length;
            if (required > _lineBuffer.Length)
                Array.Resize(ref _lineBuffer, Math.Min(
                    CodexAppServerClient.MaxImageMessageBytes,
                    Math.Max(required, _lineBuffer.Length * 2)));
            value.CopyTo(_lineBuffer.AsSpan(_lineLength));
            _lineLength = required;
        }
    }
}

internal sealed class CodexAppServerNotificationCollector : IDisposable
{
    internal const int Capacity = 1_024;
    private readonly CodexAppServerConnection _connection;
    private readonly Channel<SequencedNotification> _notifications =
        Channel.CreateBounded<SequencedNotification>(
            new BoundedChannelOptions(Capacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
    private readonly Channel<SequencedServerRequest> _requests =
        Channel.CreateBounded<SequencedServerRequest>(
            new BoundedChannelOptions(Capacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
    private readonly ConcurrentQueue<(long Sequence, int OversizedAssistantBytes)> _unprocessedNotificationSequences = new();
    private readonly ConcurrentQueue<long> _unprocessedRequestSequences = new();
    private int _unprocessedOversizedAssistantBytes;
    private int _disposed;
    private long _lastSequence;

    internal CodexAppServerNotificationCollector(
        CodexAppServerConnection connection,
        string? threadId = null)
    {
        _connection = connection;
        ThreadId = threadId;
    }

    internal string? ThreadId { get; }

    internal bool AcceptsNotification(JsonElement parameters) =>
        ThreadId is null
            ? !HasThreadScope(parameters)
            : HasMatchingThreadScope(parameters);

    internal bool AcceptsRequest(JsonElement parameters) =>
        ThreadId is not null && HasMatchingThreadScope(parameters);

    private bool HasMatchingThreadScope(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("threadId", out var thread)
        && thread.ValueKind == JsonValueKind.String
        && string.Equals(thread.GetString(), ThreadId, StringComparison.Ordinal);

    private static bool HasThreadScope(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("threadId", out var thread)
        && thread.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(thread.GetString());

    internal ValueTask<SequencedNotification> ReadAsync(CancellationToken cancellationToken) =>
        _notifications.Reader.ReadAsync(cancellationToken);

    internal bool TryRead(out SequencedNotification notification) =>
        _notifications.Reader.TryRead(out notification!);

    internal ValueTask<SequencedServerRequest> ReadServerRequestAsync(
        CancellationToken cancellationToken) =>
        _requests.Reader.ReadAsync(cancellationToken);

    internal bool TryReadRequest(out SequencedServerRequest request) =>
        _requests.Reader.TryRead(out request!);

    internal bool HasReceivedAfter(long sequence) =>
        Volatile.Read(ref _lastSequence) > sequence;

    internal bool HasUnprocessedRequests => !_unprocessedRequestSequences.IsEmpty;

    internal void AcknowledgeRequest(long sequence)
    {
        if (!_unprocessedRequestSequences.TryDequeue(out var pending) || pending != sequence)
            throw new InvalidOperationException(
                $"Codex app-server request sequence accounting became inconsistent " +
                $"(expected {sequence}, observed {pending}).");
    }

    internal bool HasUnprocessedNotificationBefore(long sequence) =>
        _unprocessedNotificationSequences.TryPeek(out var pending)
        && pending.Sequence < sequence;

    internal void AcknowledgeNotification(long sequence)
    {
        if (!_unprocessedNotificationSequences.TryDequeue(out var pending)
            || pending.Sequence != sequence)
            throw new InvalidOperationException(
                $"Codex app-server notification sequence accounting became inconsistent " +
                $"(expected {sequence}, observed {pending.Sequence}).");
        if (pending.OversizedAssistantBytes != 0)
            Interlocked.Add(ref _unprocessedOversizedAssistantBytes, -pending.OversizedAssistantBytes);
    }

    internal bool TryWrite(SequencedNotification notification, int oversizedAssistantBytes = 0)
    {
        if (oversizedAssistantBytes != 0
            && Interlocked.Add(ref _unprocessedOversizedAssistantBytes, oversizedAssistantBytes)
                > CodexAppServerClient.MaxAssistantCompletionMessageBytes)
        {
            Interlocked.Add(ref _unprocessedOversizedAssistantBytes, -oversizedAssistantBytes);
            return false;
        }
        Volatile.Write(ref _lastSequence, notification.Sequence);
        _unprocessedNotificationSequences.Enqueue((notification.Sequence, oversizedAssistantBytes));
        if (_notifications.Writer.TryWrite(notification)) return true;
        return false;
    }

    internal bool TryWrite(SequencedServerRequest request)
    {
        Volatile.Write(ref _lastSequence, request.Sequence);
        _unprocessedRequestSequences.Enqueue(request.Sequence);
        return _requests.Writer.TryWrite(request);
    }

    internal void Complete(Exception? exception = null)
    {
        _notifications.Writer.TryComplete(exception);
        _requests.Writer.TryComplete(exception);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _connection.StopCollectingProtocolNotifications(this);
    }
}

internal sealed record SequencedNotification(long Sequence, CodexAppServerNotification Value);
internal sealed record SequencedServerRequest(long Sequence, CodexAppServerRequest Value);
internal sealed record CodexAppServerNotification(string Method, JsonElement Params);
internal sealed record CodexAppServerRequest(JsonElement Id, string Method, JsonElement Params);

internal class CodexAppServerProtocolException : ProviderProtocolException
{
    internal CodexAppServerProtocolException(
        string message,
        Exception? innerException = null)
        : base(message, innerException) { }
}

internal sealed class CodexAppServerRemoteException : CodexAppServerProtocolException
{
    internal CodexAppServerRemoteException(long code, string message)
        : base(BoundMessage(code, message))
    {
        Code = code;
        ExactMessage = message.Length <= CodexAppServerClient.MaxErrorLength ? message : null;
    }

    internal long Code { get; }
    internal string? ExactMessage { get; }

    private static string BoundMessage(long code, string message)
    {
        var prefix = $"Codex app-server returned error {code}: ";
        return prefix + TextBounds.Truncate(message, Math.Max(0, CodexAppServerClient.MaxErrorLength - prefix.Length));
    }
}
