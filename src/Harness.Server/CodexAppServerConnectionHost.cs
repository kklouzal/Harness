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
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeGate = new();
    private CodexAppServerConnection? _connection;
    private CodexAppServerLaunchOptions? _launchOptions;
    private CodexAppServerProtocol.ClientInfo? _clientInfo;
    private int _activeLeases;
    private bool _retireRequested;
    private ConnectionAuthentication? _authentication;
    private Task? _disposeTask;
    private bool _disposed;

    internal async Task<CodexAppServerConnectionLease> AcquireAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        TimeSpan? initializeTimeout = null,
        bool requireAuthentication = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launchOptions);
        ArgumentNullException.ThrowIfNull(clientInfo);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _lifetime.Token);
        try
        {
            await _connectionGate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(CodexAppServerConnectionHost));
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not null
                && (_connection.HasExited
                    || Volatile.Read(ref _authentication)?.IsRevoked == true
                    || !LaunchOptionsEqual(_launchOptions!, launchOptions)
                    || _clientInfo != clientInfo))
            {
                if (_activeLeases > 0 && !_connection.HasExited && Volatile.Read(ref _authentication)?.IsRevoked != true)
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
                if (startupAdmission is not null)
                    await startupAdmission.AdmitAsync(linked.Token);
                _connection = await client.ConnectAsync(
                    launchOptions, clientInfo, initializeTimeout, linked.Token, Capabilities);
                _launchOptions = launchOptions;
                _clientInfo = clientInfo;
                var authentication = new ConnectionAuthentication(_connection);
                authentication.NotificationHandler = notification => OnNotificationReceived(authentication, notification);
                Volatile.Write(ref _authentication, authentication);
                _retireRequested = false;
                _connection.NotificationReceived += authentication.NotificationHandler;
            }

            var lease = new CodexAppServerConnectionLease(this, _connection);
            _activeLeases++;
            if (requireAuthentication && Volatile.Read(ref _authentication)?.IsAuthenticated != true)
            {
                try
                {
                    var status = await CodexAccountAuthentication.ReadAsync(
                        _connection, linked.Token);
                    SetAuthenticationState(_connection, status.IsAuthenticated());
                    if (Volatile.Read(ref _authentication)?.IsAuthenticated != true)
                    {
                        lease.Invalidate();
                        throw new CodexAuthenticationRequiredException();
                    }
                }
                catch
                {
                    lease.Invalidate();
                    await ReleaseLockedAsync(_connection, retain: false);
                    lease.MarkReleased();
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

    internal void SetAuthenticationState(CodexAppServerConnection connection, bool authenticated)
    {
        // Account reads and login observers can finish after a process exited
        // and was replaced. Their result belongs only to their own connection.
        var state = Volatile.Read(ref _authentication);
        if (state is not null && ReferenceEquals(state.Connection, connection))
            state.Set(authenticated);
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
        _activeLeases--;
        if (!retain || connection.HasExited) _retireRequested = true;
        if (_activeLeases == 0 && (_retireRequested || _disposed || connection.HasExited))
            await CloseConnectionAsync(connection);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            _lifetime.Cancel();
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _connectionGate.WaitAsync();
        try { await CloseConnectionAsync(); }
        finally
        {
            _connectionGate.Release();
            _lifetime.Dispose();
        }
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
                _ = CloseUnauthenticatedConnectionAsync(state);
            }
        }
        catch
        {
            state.Revoke();
            _ = CloseUnauthenticatedConnectionAsync(state);
        }
    }

    private async Task CloseUnauthenticatedConnectionAsync(ConnectionAuthentication state)
    {
        try
        {
            await _connectionGate.WaitAsync(_lifetime.Token);
            try
            {
                if (ReferenceEquals(Volatile.Read(ref _authentication), state) && state.IsUnauthenticated)
                    await CloseConnectionAsync(state.Connection);
            }
            finally { _connectionGate.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private async Task CloseConnectionAsync(CodexAppServerConnection? expected = null)
    {
        var connection = _connection;
        if (connection is null || expected is not null && !ReferenceEquals(connection, expected))
            return;
        var authentication = Volatile.Read(ref _authentication);
        if (authentication is not null && ReferenceEquals(authentication.Connection, connection))
            connection.NotificationReceived -= authentication.NotificationHandler;
        Volatile.Write(ref _authentication, null);
        _connection = null;
        _launchOptions = null;
        _clientInfo = null;
        _activeLeases = 0;
        _retireRequested = false;
        await connection.DisposeAsync();
    }

    // Single atomic value: readers never observe a known flag paired with a
    // prior authentication value. Captured callbacks retain this generation,
    // not a mutable host-global authentication flag.
    private sealed class ConnectionAuthentication(CodexAppServerConnection connection)
    {
        private int _status; // 0 = unknown, 1 = unauthenticated, 2 = authenticated, 3 = revoked
        internal CodexAppServerConnection Connection { get; } = connection;
        internal Action<CodexAppServerNotification>? NotificationHandler { get; set; }
        internal bool IsAuthenticated => Volatile.Read(ref _status) == 2;
        internal bool IsUnauthenticated => Volatile.Read(ref _status) is 1 or 3;
        internal bool IsRevoked => Volatile.Read(ref _status) == 3;
        // A logout notification retires this process. An earlier account read or
        // login completion cannot revive it while retirement waits for the gate.
        // Ordinary unauthenticated reads remain distinct from this terminal state.
        internal void Revoke() => Interlocked.Exchange(ref _status, 3);
        internal void Set(bool authenticated)
        {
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
        CodexAppServerConnection connection)
    {
        _host = host;
        Connection = connection;
    }

    internal CodexAppServerConnection Connection { get; }

    internal void SetAuthenticationState(bool authenticated)
    {
        _host.SetAuthenticationState(Connection, authenticated);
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
            logger.LogInformation(exception,
                "Codex app-server was not retained during startup because authenticated Codex access is unavailable");
        }
    }
}
