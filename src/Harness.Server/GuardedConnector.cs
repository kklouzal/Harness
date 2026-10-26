using System.Net;
using System.Net.Sockets;

/// <summary>
/// The destination guard shared by outbound HTTP clients that Core opens for agents or owners
/// (web_fetch, MCP servers). Safety does not rely on the URL text: each connection resolves the host
/// once inside <see cref="SocketsHttpHandler.ConnectCallback"/>, rejects the whole answer if any
/// address fails the caller's policy, and connects to exactly an address that passed, so a DNS answer
/// cannot change between validation and connection. Clients using it disable proxies, follow
/// redirects themselves (every hop reconnects through this guard) and pin HTTP/1.1, because HTTP/3
/// would use QUIC and bypass the callback.
/// </summary>
internal sealed class GuardedConnector(Func<IPEndPoint, bool> allowDestination,
    Func<string, CancellationToken, Task<IPAddress[]>> resolve)
{
    internal static readonly Func<string, CancellationToken, Task<IPAddress[]>> SystemResolver =
        (host, token) => Dns.GetHostAddressesAsync(host, token);

    internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) addresses = [literal];
        else
        {
            try { addresses = await resolve(host, token); }
            catch (SocketException) { throw new GuardedConnectionException(GuardedConnectionFailure.DnsFailed); }
        }
        var endpoints = addresses.Select(address => new IPEndPoint(address, context.DnsEndPoint.Port)).ToArray();
        if (endpoints.Length == 0) throw new GuardedConnectionException(GuardedConnectionFailure.NoAddress);
        if (!endpoints.All(allowDestination)) throw new GuardedConnectionException(GuardedConnectionFailure.BlockedDestination);

        SocketException? last = null;
        foreach (var endpoint in endpoints)
        {
            var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(endpoint, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException failure)
            {
                socket.Dispose();
                last = failure;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new GuardedConnectionException(GuardedConnectionFailure.ConnectFailed, last?.SocketErrorCode.ToString() ?? "no address");
    }
}

internal enum GuardedConnectionFailure { DnsFailed, NoAddress, BlockedDestination, ConnectFailed }

/// <summary>A refused or failed guarded connection; each client words it for its own surface.</summary>
internal sealed class GuardedConnectionException(GuardedConnectionFailure failure, string? socketError = null)
    : IOException($"Guarded connection failed: {failure}.")
{
    internal GuardedConnectionFailure Failure { get; } = failure;
    internal string? SocketError { get; } = socketError;

    internal static GuardedConnectionException? Find(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
            if (cause is GuardedConnectionException guarded) return guarded;
        return null;
    }
}
