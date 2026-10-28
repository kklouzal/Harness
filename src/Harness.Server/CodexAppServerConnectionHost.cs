using System.Text.Json;

internal sealed class CodexAuthenticationRequiredException : InvalidOperationException
{
    internal CodexAuthenticationRequiredException()
        : base("Codex authentication is unavailable.") { }
}

internal sealed class CodexAppServerConnectionHost(
    CodexAppServerClient client,
    ICodexStartupAdmission? startupAdmission = null) : IAsyncDisposable
{
    private static readonly CodexAppServerProtocol.InitializeCapabilities Capabilities =
        new(ExperimentalApi: true);
    internal const int MaximumPendingRevocations = 256;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly OwnedCancellationSignal _lifetime = new();
    private readonly object _disposeGate = new();
    private CodexAppServerConnection? _connection;
    private CodexAppServerLaunchOptions? _launchOptions;
    private CodexAppServerProtocol.ClientInfo? _clientInfo;
    private int _activeLeases;
    private bool _retireRequested;
    private bool _diagnosticLeaseActive;
    private TaskCompletionSource? _diagnosticLeaseDrained;
    private ConnectionAuthentication? _authentication;
    private Task? _disposeTask;
    private readonly HashSet<Task> _pendingRevocations = [];
    private Exception? _lifecycleFailure;
    // An uncertain graceful retirement retains its process and IO ownership.
    // Host admission is poisoned, so this is bounded to one quarantined writer.
    private CodexAppServerConnection? _quarantinedCredentialConnection;
    private bool _disposed;

    internal async Task<CodexAppServerConnectionLease> AcquireAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        TimeSpan? initializeTimeout = null,
        bool requireAuthentication = false,
        CancellationToken cancellationToken = default,
        bool forAuthentication = false,
        TimeSpan? credentialRetirementTimeout = null,
        bool exclusiveDiagnostic = false)
    {
        ArgumentNullException.ThrowIfNull(launchOptions);
        ArgumentNullException.ThrowIfNull(clientInfo);
        using var linked = CreateLifetimeLink(cancellationToken);
        try
        {
            await _connectionGate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed)
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(CodexAppServerConnectionHost));
        }

        try
        {
            // A queued acquisition may have linked before a revocation failed.
            // Recheck the owner state after taking the connection gate, before
            // any replacement startup or authentication IO.
            lock (_disposeGate) ThrowIfUnavailable();
            if (_diagnosticLeaseActive || exclusiveDiagnostic && _activeLeases != 0)
                throw new CodexDiagnosticCapacityException();
            if (forAuthentication && _connection is not null)
            {
                if (_activeLeases != 0) throw new CodexLoginCapacityException();
                _connection.ProtectCredentialWriter();
                try
                {
                    await _connection.RetireCredentialWriterAsync().WaitAsync(
                        credentialRetirementTimeout ?? CodexAppServerClient.DefaultRequestTimeout);
                    await CloseConnectionAsync();
                }
                catch (Exception failure)
                {
                    lock (_disposeGate)
                    {
                        _quarantinedCredentialConnection ??= _connection;
                        _lifecycleFailure ??= new CodexAppServerProtocolException(
                            "Codex prior credential writers could not be gracefully drained.", failure);
                    }
                    throw;
                }
            }
            if (_connection is not null
                && (_connection.HasExited
                    || _connection.IsTerminal
                    || Volatile.Read(ref _authentication)?.IsRevoked == true
                    || !LaunchOptionsEqual(_launchOptions!, launchOptions)
                    || _clientInfo != clientInfo))
            {
                if (_activeLeases > 0 && !_connection.HasExited && !_connection.IsTerminal
                    && Volatile.Read(ref _authentication)?.IsRevoked != true)
                    throw new InvalidOperationException(
                        "The shared Codex app-server connection cannot be reconfigured while turns are active.");
                await CloseConnectionAsync();
            }

            if (_retireRequested && _connection is not null)
            {
                if (_activeLeases > 0)
                    throw new InvalidOperationException(
                        "The shared Codex app-server connection is retiring; retry after active turns finish.");
                await CloseConnectionAsync();
            }

            if (_connection is null)
            {
                CodexAppServerClient.ValidateClientInfo(clientInfo);
                if (initializeTimeout is { } timeout && timeout <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(initializeTimeout));
                if (startupAdmission is not null)
                    await startupAdmission.AdmitAsync(linked.Token);
                // Publish ownership before initialization on every native
                // acquisition. Even metadata startup can begin auth refreshes.
                _connection = client.CreateConnection(launchOptions, forAuthentication || exclusiveDiagnostic);
                try
                {
                    await CodexAppServerClient.InitializeConnectionAsync(
                        _connection, clientInfo, initializeTimeout, linked.Token, Capabilities);
                }
                catch (Exception primary)
                {
                    try { await CloseConnectionAsync(); }
                    catch (Exception cleanup)
                    {
                        throw new CodexAppServerProtocolException("Codex startup and retirement failed.",
                            new AggregateException(primary, cleanup));
                    }
                    throw;
                }
                _launchOptions = launchOptions;
                _clientInfo = clientInfo;
                var authentication = new ConnectionAuthentication(_connection);
                authentication.NotificationHandler = notification => OnNotificationReceived(authentication, notification);
                Volatile.Write(ref _authentication, authentication);
                _retireRequested = false;
                _connection.NotificationReceived += authentication.NotificationHandler;
            }

            var lease = new CodexAppServerConnectionLease(this, _connection, _lifetime.Token);
            _diagnosticLeaseActive = exclusiveDiagnostic;
            if (exclusiveDiagnostic)
                _diagnosticLeaseDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeLeases++;
            if (requireAuthentication && Volatile.Read(ref _authentication)?.IsAuthenticated != true)
            {
                try
                {
                    var drops = _connection.DroppedObserverMessageCount;
                    var status = await CodexAccountAuthentication.ReadAsync(
                        _connection, linked.Token);
                    SetAuthenticationState(_connection, status.IsAuthenticated(), drops);
                    if (Volatile.Read(ref _authentication)?.IsAuthenticated != true)
                    {
                        lease.Invalidate();
                        throw new CodexAuthenticationRequiredException();
                    }
                }
                catch (Exception primary)
                {
                    lease.Invalidate();
                    try { await ReleaseLockedAsync(_connection, retain: false); }
                    catch (Exception cleanup)
                    {
                        throw new CodexAppServerProtocolException("Codex authentication read and native retirement failed.",
                            new AggregateException(primary, cleanup));
                    }
                    finally { lease.MarkReleased(); }
                    throw;
                }
            }
            return lease;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    internal void SetAuthenticationState(CodexAppServerConnection connection, bool authenticated,
        int? verifiedAtDrops = null)
    {
        // Account reads and login observers can finish after a process exited
        // and was replaced. Their result belongs only to their own connection.
        var state = Volatile.Read(ref _authentication);
        if (state is not null && ReferenceEquals(state.Connection, connection))
            state.Set(authenticated, verifiedAtDrops ?? connection.DroppedObserverMessageCount);
    }

    internal async ValueTask ReleaseAsync(
        CodexAppServerConnection connection,
        bool retain)
    {
        await _connectionGate.WaitAsync();
        try { await ReleaseLockedAsync(connection, retain); }
        finally { _connectionGate.Release(); }
    }

    private async Task ReleaseLockedAsync(
        CodexAppServerConnection connection,
        bool retain)
    {
        if (!ReferenceEquals(_connection, connection)) return;
        if (_activeLeases <= 0)
            throw new InvalidOperationException("Codex app-server lease accounting underflowed.");
        if (_diagnosticLeaseActive) retain = false;
        _activeLeases--;
        if (!retain || connection.HasExited || connection.IsTerminal) _retireRequested = true;
        if (_activeLeases == 0 && (_retireRequested || _disposed || connection.HasExited))
            await CloseConnectionAsync(connection);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            return new(_disposeTask = DisposeCoreAsync(_pendingRevocations.ToArray()));
        }
    }

    private async Task DisposeCoreAsync(Task[] revocations)
    {
        // DisposeAsync publishes the shared task while holding its ownership
        // gate. Start all arbitrary cancellation callbacks after that gate exits.
        await Task.Yield();
        Exception? cancellationFailure = null;
        try { _lifetime.Cancel(); }
        catch (Exception exception) { cancellationFailure = exception; }
        // Every revocation task was published before disposal closed admission.
        // They observe host cancellation and release the connection gate before
        // the remaining current connection is closed below.
        await Task.WhenAll(revocations);
        await _connectionGate.WaitAsync();
        if (_diagnosticLeaseActive)
        {
            var drained = _diagnosticLeaseDrained!.Task;
            _connectionGate.Release();
            await drained;
            await _connectionGate.WaitAsync();
        }
        Exception? cleanupFailure = null;
        try { await CloseConnectionAsync(); }
        catch (Exception exception) { cleanupFailure = exception; }
        finally
        {
            _connectionGate.Release();
            _lifetime.Dispose();
        }
        Exception? lifecycleFailure;
        lock (_disposeGate) lifecycleFailure = _lifecycleFailure;
        var failures = new List<Exception>(3);
        if (cancellationFailure is not null) failures.Add(cancellationFailure);
        if (lifecycleFailure is not null) failures.Add(lifecycleFailure);
        if (cleanupFailure is not null) failures.Add(cleanupFailure);
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException("Codex host cancellation and connection cleanup failed.", failures);
    }

    private CancellationTokenSource CreateLifetimeLink(CancellationToken callerToken)
    {
        // Linking must finish before disposal can retire its parent signal.
        lock (_disposeGate)
        {
            ThrowIfUnavailable();
            return CancellationTokenSource.CreateLinkedTokenSource(callerToken, _lifetime.Token);
        }
    }

    private void ThrowIfUnavailable()
    {
        if (_lifecycleFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_lifecycleFailure).Throw();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void OnNotificationReceived(ConnectionAuthentication state, CodexAppServerNotification notification)
    {
        if (!ReferenceEquals(Volatile.Read(ref _authentication), state)
            || !string.Equals(notification.Method, CodexAppServerProtocol.AccountUpdatedMethod,
                StringComparison.Ordinal))
            return;

        try
        {
            if (notification.Params.ValueKind != JsonValueKind.Object
                || !notification.Params.TryGetProperty("authMode", out var authMode)
                || authMode.ValueKind == JsonValueKind.Null)
            {
                state.Revoke();
                QueueRevocation(state);
            }
        }
        catch
        {
            state.Revoke();
            QueueRevocation(state);
        }
    }

    private void QueueRevocation(ConnectionAuthentication state)
    {
        lock (_disposeGate)
        {
            if (_disposed || !ReferenceEquals(Volatile.Read(ref _authentication), state)
                || !state.TryQueueRevocation()) return;
            if (_pendingRevocations.Count == MaximumPendingRevocations)
            {
                _lifecycleFailure ??= new CodexAppServerProtocolException(
                    "Codex connection revocation capacity was exhausted; the shared host is unavailable.");
                _disposed = true;
                _disposeTask = DisposeCoreAsync(_pendingRevocations.ToArray());
                // This bounded automatic shutdown is still owned by DisposeAsync.
                // Observe its failure immediately as well as retaining the task.
                _ = _disposeTask.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return;
            }
            var task = CloseUnauthenticatedConnectionAsync(state);
            state.RevocationTask = task;
            _pendingRevocations.Add(task);
        }
    }

    private async Task CloseUnauthenticatedConnectionAsync(ConnectionAuthentication state)
    {
        // QueueRevocation must publish ownership before this task can invoke IO
        // cancellation/cleanup, and none of that work inherits the membership gate.
        await Task.Yield();
        try
        {
            using var lifetime = CreateLifetimeLink(default);
            await _connectionGate.WaitAsync(lifetime.Token);
            try
            {
                try
                {
                    if (ReferenceEquals(Volatile.Read(ref _authentication), state) && state.IsUnauthenticated)
                    {
                        if (_diagnosticLeaseActive) _retireRequested = true;
                        else await CloseConnectionAsync(state.Connection);
                    }
                }
                catch (Exception exception)
                {
                    // Publish failure before releasing the connection gate.
                    // Already queued acquisitions must not start a replacement
                    // while cleanup of this generation is known to have failed.
                    RecordRevocationFailure(exception);
                }
            }
            finally { _connectionGate.Release(); }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed)) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed)) { }
        catch (Exception exception)
        {
            RecordRevocationFailure(exception);
        }
        finally
        {
            // QueueRevocation holds this gate until the task and identity are
            // published. Remove only after all cleanup/failure observation ends.
            lock (_disposeGate) _pendingRevocations.Remove(state.RevocationTask!);
        }
    }

    private void RecordRevocationFailure(Exception exception)
    {
        lock (_disposeGate)
            _lifecycleFailure ??= new CodexAppServerProtocolException(
                "Codex connection revocation cleanup failed; the shared host is unavailable.", exception);
    }

    private async Task CloseConnectionAsync(CodexAppServerConnection? expected = null)
    {
        var connection = _connection;
        if (connection is null || expected is not null && !ReferenceEquals(connection, expected))
            return;
        var diagnosticDrained = _diagnosticLeaseActive ? _diagnosticLeaseDrained : null;
        var authentication = Volatile.Read(ref _authentication);
        if (authentication is not null && ReferenceEquals(authentication.Connection, connection))
            connection.NotificationReceived -= authentication.NotificationHandler;
        Volatile.Write(ref _authentication, null);
        _connection = null;
        _launchOptions = null;
        _clientInfo = null;
        _activeLeases = 0;
        _retireRequested = false;
        _diagnosticLeaseActive = false;
        try { await connection.DisposeAsync(); }
        finally
        {
            if (connection.HasUnsettledProcessOwnership)
            {
                lock (_disposeGate)
                {
                    _quarantinedCredentialConnection ??= connection;
                    _lifecycleFailure ??= new CodexAppServerProtocolException(
                        "Codex credential writer retirement is uncertain; the shared host is unavailable.");
                }
            }
            diagnosticDrained?.TrySetResult();
        }
        if (connection.HasUnsettledProcessOwnership)
            throw new CodexAppServerProtocolException("Codex credential writer retirement is uncertain; the shared host is unavailable.");
    }

    // Single atomic value: readers never observe a known flag paired with a
    // prior authentication value. Captured callbacks retain this generation,
    // not a mutable host-global authentication flag.
    private sealed class ConnectionAuthentication(CodexAppServerConnection connection)
    {
        private int _status; // 0 = unknown, 1 = unauthenticated, 2 = authenticated, 3 = revoked
        private int _revocationQueued;
        // Logout arrives as an account/updated notification through the bounded observer
        // queue. Authentication holds only while no observer message has been dropped
        // since it was verified: after a drop the next check reads the account again.
        private int _verifiedAtDrops;
        internal CodexAppServerConnection Connection { get; } = connection;
        internal Action<CodexAppServerNotification>? NotificationHandler { get; set; }
        internal Task? RevocationTask { get; set; }
        internal bool IsAuthenticated => Volatile.Read(ref _status) == 2
            && Volatile.Read(ref _verifiedAtDrops) == Connection.DroppedObserverMessageCount;
        internal bool IsUnauthenticated => Volatile.Read(ref _status) is 1 or 3;
        internal bool IsRevoked => Volatile.Read(ref _status) == 3;
        // A logout notification retires this process. An earlier account read or
        // login completion cannot revive it while retirement waits for the gate.
        // Ordinary unauthenticated reads remain distinct from this terminal state.
        internal void Revoke() => Interlocked.Exchange(ref _status, 3);
        internal bool TryQueueRevocation() => Interlocked.Exchange(ref _revocationQueued, 1) == 0;
        // verifiedAtDrops: the drop count read before the account state was observed.
        internal void Set(bool authenticated, int verifiedAtDrops)
        {
            Volatile.Write(ref _verifiedAtDrops, verifiedAtDrops);
            var observed = Volatile.Read(ref _status);
            while (observed != 3)
            {
                var previous = Interlocked.CompareExchange(ref _status, authenticated ? 2 : 1, observed);
                if (previous == observed) return;
                observed = previous;
            }
        }
    }

    private static bool LaunchOptionsEqual(
        CodexAppServerLaunchOptions left,
        CodexAppServerLaunchOptions right) =>
        string.Equals(left.FileName, right.FileName, StringComparison.Ordinal)
        && string.Equals(left.WorkingDirectory, right.WorkingDirectory, StringComparison.Ordinal)
        && left.Arguments.SequenceEqual(right.Arguments, StringComparer.Ordinal)
        && EnvironmentsEqual(left.Environment, right.Environment);

    private static bool EnvironmentsEqual(
        IReadOnlyDictionary<string, string?>? left,
        IReadOnlyDictionary<string, string?>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        foreach (var (name, value) in left)
        {
            if (!right.TryGetValue(name, out var other)
                || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}

internal sealed class CodexAppServerConnectionLease : IAsyncDisposable
{
    private readonly CodexAppServerConnectionHost _host;
    private int _disposed;
    private bool _retain = true;

    internal CodexAppServerConnectionLease(
        CodexAppServerConnectionHost host,
        CodexAppServerConnection connection,
        CancellationToken hostStoppingToken)
    {
        _host = host;
        Connection = connection;
        HostStoppingToken = hostStoppingToken;
    }

    internal CodexAppServerConnection Connection { get; }
    internal CancellationToken HostStoppingToken { get; }

    internal void SetAuthenticationState(bool authenticated, int? verifiedAtDrops = null)
    {
        _host.SetAuthenticationState(Connection, authenticated, verifiedAtDrops);
        if (!authenticated) Invalidate();
    }

    internal void Invalidate() => _retain = false;

    internal void MarkReleased() => Interlocked.Exchange(ref _disposed, 1);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            await _host.ReleaseAsync(Connection, _retain);
    }
}

internal sealed class CodexAppServerWarmupService(
    ICodexAccountService accountService,
    ILogger<CodexAppServerWarmupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await accountService.ReadAccountAsync(stoppingToken);
        }
        catch (Exception exception) when (exception is
            CodexStartupAdmissionException
            or CodexAuthenticationRequiredException
            or ObjectDisposedException
            or CodexAppServerProtocolException
            or IOException
            or TimeoutException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(exception,
                    "Codex app-server was not retained during startup because authenticated Codex access is unavailable");
        }
    }
}
