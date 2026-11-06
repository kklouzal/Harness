using System.Net.Sockets;

// HTTP to a local control service listening on a Unix domain socket (an owner Pod's
// execution runtime, the storage-mount helper). Every connection goes to the socket;
// the request URI's host is only a label.
internal static class UnixSocketHttp
{
    internal static SocketsHttpHandler Handler(string socketPath) => new()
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
}
