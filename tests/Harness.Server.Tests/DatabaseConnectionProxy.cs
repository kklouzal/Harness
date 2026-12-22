using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Harness.Server.Tests;

/// <summary>A TCP proxy in front of the test PostgreSQL that loses connections where a test asks for it.</summary>
internal sealed class DatabaseConnectionProxy : IAsyncDisposable
{
    internal enum Loss { None, CommitRequest, CommitReply }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly (string Host, int Port) _server;
    private readonly Task _accepting;
    private int _loss;
    private int _refused;
    private volatile bool _refusing;

    internal DatabaseConnectionProxy(string connectionString)
    {
        var server = new NpgsqlConnectionStringBuilder(connectionString);
        _server = (server.Host!, server.Port);
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            SslMode = SslMode.Disable,
        }.ConnectionString;
        _accepting = AcceptAsync();
    }

    internal string ConnectionString { get; }
    internal int Refused => Volatile.Read(ref _refused);

    /// <summary>The connection of the next COMMIT breaks before the server gets it, or before its reply arrives.</summary>
    internal void Lose(Loss loss) => Volatile.Write(ref _loss, (int)loss);

    /// <summary>Whether the database is away: breaks every connection and refuses new ones.</summary>
    internal bool Refusing
    {
        set
        {
            _refusing = value;
            if (value) foreach (var client in _clients.Keys) client.Dispose();
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException) { return; }
            _clients[client] = 0;
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var server = new TcpClient();
        try
        {
            if (_refusing) { Interlocked.Increment(ref _refused); return; }
            await server.ConnectAsync(_server.Host, _server.Port);
            var losesReply = false;
            await await Task.WhenAny(
                CopyAsync(client, server, request =>
                {
                    if (request.IndexOf("COMMIT\0"u8) < 0) return true;
                    var loss = (Loss)Interlocked.Exchange(ref _loss, 0);
                    Volatile.Write(ref losesReply, loss == Loss.CommitReply);
                    return loss != Loss.CommitRequest;
                }),
                CopyAsync(server, client, _ => !Volatile.Read(ref losesReply)));
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            client.Dispose();
            _clients.TryRemove(client, out _);
        }
    }

    private static async Task CopyAsync(TcpClient from, TcpClient to, Func<ReadOnlySpan<byte>, bool> forwards)
    {
        try
        {
            var buffer = new byte[65_536];
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0 && forwards(buffer.AsSpan(0, read)))
                await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        await _accepting;
        foreach (var client in _clients.Keys) client.Dispose();
        await using var connection = new NpgsqlConnection(ConnectionString);
        NpgsqlConnection.ClearPool(connection);
    }
}
