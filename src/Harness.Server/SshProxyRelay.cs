using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// The server-side end of an SSH connection's TCP path (docs/design/ssh-implementation.md section 2). SSH.NET
/// accepts no custom transport, only a proxy, so this is a SOCKS5 proxy on loopback whose only upstream is the
/// owner's execution Pod. Every connection must present a single-use ticket bound to one runtime, host and port;
/// nothing is resolved or dialled here.
/// </summary>
internal sealed class SshProxyRelay(ILogger<SshProxyRelay> logger) : IAsyncDisposable
{
    internal const int MaximumConnections = 64;
    internal static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan HandshakeDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _connections = new(MaximumConnections, MaximumConnections);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _startLock = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    /// <summary>One connection's admission: who may use it, for which destination, and why it failed if it did.</summary>
    internal sealed class Ticket(string user, string password, IExecRuntime runtime, string host, int port, TimeSpan connectTimeout,
        DateTimeOffset expires)
    {
        internal string User { get; } = user;
        internal string Password { get; } = password;
        internal byte[] PasswordBytes { get; } = Encoding.ASCII.GetBytes(password);
        internal IExecRuntime Runtime { get; } = runtime;
        internal string Host { get; } = host;
        internal int Port { get; } = port;
        internal TimeSpan ConnectTimeout { get; } = connectTimeout;
        internal DateTimeOffset Expires { get; } = expires;
        /// <summary>The execution runtime's reason, set before the SOCKS failure reply, so SSH.NET's generic proxy error can be explained.</summary>
        internal TcpRelay.Failure? Failure { get; set; }
    }

    internal int Port
    {
        get
        {
            EnsureStarted();
            return ((IPEndPoint)_listener!.LocalEndpoint).Port;
        }
    }

    internal Ticket Issue(IExecRuntime runtime, string host, int port, TimeSpan connectTimeout)
    {
        EnsureStarted();
        foreach (var expired in _tickets.Where(pair => pair.Value.Expires < DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
            _tickets.TryRemove(expired, out _);
        var ticket = new Ticket(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_'), runtime, host, port, connectTimeout, DateTimeOffset.UtcNow + TicketLifetime);
        _tickets[ticket.User] = ticket;
        return ticket;
    }

    internal void Revoke(Ticket ticket) => _tickets.TryRemove(ticket.User, out _);

    private void EnsureStarted()
    {
        if (Volatile.Read(ref _listener) is not null) return;
        lock (_startLock)
        {
            if (_listener is not null) return;
            ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(MaximumConnections);
            Volatile.Write(ref _listener, listener);
            _acceptLoop = AcceptLoopAsync(listener, _stopping.Token);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await listener.AcceptSocketAsync(stopping); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException exception)
            {
                logger.LogWarning(exception, "SSH relay accept failed.");
                // A lasting failure (no file descriptors left) fails every accept at once: retry, but not in a busy loop.
                try { await Task.Delay(AcceptRetryDelay, stopping); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            if (!_connections.Wait(0))
            {
                socket.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(socket, stopping); }
                catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                catch (Exception exception) { logger.LogWarning(exception, "SSH relay connection failed."); }
                finally
                {
                    socket.Dispose();
                    _connections.Release();
                }
            }, CancellationToken.None);
        }
    }

    // RFC 1928 and RFC 1929, exactly the subset SSH.NET's Socks5Connector speaks.
    private async Task HandleAsync(Socket socket, CancellationToken stopping)
    {
        socket.NoDelay = true;
        await using var client = new NetworkStream(socket, ownsSocket: false);
        Ticket ticket;
        string host;
        int port;
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            handshake.CancelAfter(HandshakeDeadline);
            var token = handshake.Token;
            var greeting = await ReadAsync(client, 2, token);
            if (greeting[0] != 5) return;
            var methods = await ReadAsync(client, greeting[1], token);
            if (!methods.Contains((byte)2))
            {
                await client.WriteAsync(new byte[] { 5, 0xff }, token);
                return;
            }
            await client.WriteAsync(new byte[] { 5, 2 }, token);
            var authVersion = await ReadAsync(client, 2, token);
            if (authVersion[0] != 1) return;
            var user = Encoding.ASCII.GetString(await ReadAsync(client, authVersion[1], token));
            var passwordLength = (await ReadAsync(client, 1, token))[0];
            var password = await ReadAsync(client, passwordLength, token);
            if (!_tickets.TryRemove(user, out var found) || found.Expires < DateTimeOffset.UtcNow
                || !CryptographicOperations.FixedTimeEquals(password, found.PasswordBytes))
            {
                await client.WriteAsync(new byte[] { 1, 1 }, token);
                return;
            }
            ticket = found;
            await client.WriteAsync(new byte[] { 1, 0 }, token);
            var request = await ReadAsync(client, 4, token);
            if (request[0] != 5 || request[1] != 1 || request[2] != 0) return;
            host = request[3] switch
            {
                1 => new IPAddress(await ReadAsync(client, 4, token)).ToString(),
                4 => new IPAddress(await ReadAsync(client, 16, token)).ToString(),
                3 => Encoding.ASCII.GetString(await ReadAsync(client, (await ReadAsync(client, 1, token))[0], token)),
                _ => ""
            };
            var portBytes = await ReadAsync(client, 2, token);
            port = portBytes[0] << 8 | portBytes[1];
            if (port != ticket.Port || !SameHost(host, ticket.Host))
            {
                // 0x02: connection not allowed by ruleset.
                await client.WriteAsync(Reply(2), token);
                return;
            }
        }
        var (upstream, failure) = await ticket.Runtime.OpenTcpRelayAsync(ticket.Host, ticket.Port, ticket.ConnectTimeout, stopping);
        if (upstream is null)
        {
            ticket.Failure = failure;
            await client.WriteAsync(Reply(failure?.Code switch
            {
                TcpRelay.Codes.Refused => 5,
                TcpRelay.Codes.TimedOut => 6,
                TcpRelay.Codes.DnsFailed or TcpRelay.Codes.Unreachable => 4,
                _ => 1
            }), stopping);
            return;
        }
        await using (upstream)
        {
            await client.WriteAsync(Reply(0), stopping);
            await TcpRelay.PumpAsync(client, upstream, stopping);
        }
    }

    private static bool SameHost(string requested, string ticketHost) =>
        IPAddress.TryParse(requested, out var a) && IPAddress.TryParse(ticketHost, out var b)
            ? a.Equals(b)
            : string.Equals(requested.TrimEnd('.'), ticketHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    // VER, REP, RSV, ATYP IPv4, BND.ADDR 0.0.0.0, BND.PORT 0.
    private static byte[] Reply(byte code) => [5, code, 0, 1, 0, 0, 0, 0, 0, 0];

    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        return buffer;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        Volatile.Read(ref _listener)?.Stop();
        if (_acceptLoop is { } loop)
        {
            try { await loop; }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
        }
        _stopping.Dispose();
    }
}
