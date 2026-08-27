using System.Text.Json;

internal sealed class CodexAuthenticationRequiredException : InvalidOperationException
{
    internal CodexAuthenticationRequiredException()
        : base("Codex authentication is unavailable.") { }
}

internal sealed class CodexAppServerConnectionHost(
    CodexAppServerClient client) : IAsyncDisposable
{
    private static readonly CodexAppServerProtocol.InitializeCapabilities Capabilities =
        new(ExperimentalApi: true);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeGate = new();
    private CodexAppServerConnection? _connection;
    private CodexAppServerLaunchOptions? _launchOptions;
    private CodexAppServerProtocol.ClientInfo? _clientInfo;
    private volatile bool _authenticationKnown;
    private volatile bool _authenticated;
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
                    || !LaunchOptionsEqual(_launchOptions!, launchOptions)
                    || _clientInfo != clientInfo))
                await CloseConnectionAsync();

            if (_connection is null)
            {
                _connection = await client.ConnectAsync(
                    launchOptions, clientInfo, initializeTimeout, linked.Token, Capabilities);
                _launchOptions = launchOptions;
                _clientInfo = clientInfo;
                _authenticationKnown = false;
                _authenticated = false;
                _connection.NotificationReceived += OnNotificationReceived;
            }

            var lease = new CodexAppServerConnectionLease(this, _connection);
            if (requireAuthentication && (!_authenticationKnown || !_authenticated))
            {
                try
                {
                    var status = await CodexAccountAuthentication.ReadAsync(
                        _connection, linked.Token);
                    SetAuthenticationState(status.IsAuthenticated());
                    if (!status.IsAuthenticated())
                    {
                        lease.Invalidate();
                        throw new CodexAuthenticationRequiredException();
                    }
                }
                catch
                {
                    lease.Invalidate();
                    throw;
                }
            }
            return lease;
        }
        catch
        {
            await CloseConnectionAsync();
            throw;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    internal void SetAuthenticationState(bool authenticated)
    {
        _authenticationKnown = true;
        _authenticated = authenticated;
    }

    internal async ValueTask ReleaseAsync(
        CodexAppServerConnection connection,
        bool retain)
    {
        if (retain && !_disposed && !connection.HasExited) return;
        await _connectionGate.WaitAsync();
        try { await CloseConnectionAsync(connection); }
        finally { _connectionGate.Release(); }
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

    private void OnNotificationReceived(CodexAppServerNotification notification)
    {
        if (!string.Equals(notification.Method, CodexAppServerProtocol.AccountUpdatedMethod,
                StringComparison.Ordinal))
            return;

        try
        {
            if (notification.Params.ValueKind != JsonValueKind.Object
                || !notification.Params.TryGetProperty("authMode", out var authMode)
                || authMode.ValueKind == JsonValueKind.Null)
            {
                _authenticationKnown = true;
                _authenticated = false;
                _ = CloseUnauthenticatedConnectionAsync();
            }
        }
        catch
        {
            _authenticationKnown = true;
            _authenticated = false;
            _ = CloseUnauthenticatedConnectionAsync();
        }
    }

    private async Task CloseUnauthenticatedConnectionAsync()
    {
        try
        {
            await _connectionGate.WaitAsync(_lifetime.Token);
            try
            {
                if (_authenticationKnown && !_authenticated)
                    await CloseConnectionAsync();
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
        connection.NotificationReceived -= OnNotificationReceived;
        _connection = null;
        _launchOptions = null;
        _clientInfo = null;
        _authenticationKnown = false;
        _authenticated = false;
        await connection.DisposeAsync();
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
        _host.SetAuthenticationState(authenticated);
        if (!authenticated) Invalidate();
    }

    internal void Invalidate() => _retain = false;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            await _host.ReleaseAsync(Connection, _retain);
    }
}

internal sealed class CodexAppServerWarmupService(
    ICodexAccountService accountService,
    ILogger<CodexAppServerWarmupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await accountService.ReadAccountAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is
            CodexAppServerProtocolException
            or IOException
            or TimeoutException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            logger.LogInformation(exception,
                "Codex app-server was not retained during startup because authenticated Codex access is unavailable");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
