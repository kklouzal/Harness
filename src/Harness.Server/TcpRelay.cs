using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// A raw TCP connection made from the owner's execution Pod (docs/design/ssh-implementation.md section 2), so the
/// cluster's network policy decides what it may reach. The execution runtime dials and pumps bytes; it never sees what the
/// bytes mean. The server reaches it over the generation's control socket with an HTTP/1.1 Upgrade.
/// </summary>
internal static partial class TcpRelay
{
    internal const string Path = "/v1/tcp-relay";
    internal const string UpgradeToken = "harness-tcp-relay";
    internal const int MaximumOpen = 32;
    internal static readonly TimeSpan MaximumConnectTimeout = TimeSpan.FromSeconds(30);
    private const int MaximumHeadBytes = 8192;
    private const int MaximumErrorBodyBytes = 4096;
    private const int PumpBufferBytes = 65_536;

    internal static class Codes
    {
        internal const string DnsFailed = "dns_failed";
        internal const string Refused = "refused";
        internal const string TimedOut = "timed_out";
        internal const string Unreachable = "unreachable";
        internal const string InvalidTarget = "invalid_target";
        internal const string Overload = "overload";
        internal const string RuntimeRefused = "runtime_refused";
    }

    internal sealed record Failure(string Code, string Message);

    /// <summary>A DNS name (at most 253 characters, LDH labels) or an IP literal, and a port in 1–65535.</summary>
    internal static bool IsValidTarget(string? host, int port) =>
        port is >= 1 and <= 65_535 && host is { Length: > 0 and <= 253 }
        && (IPAddress.TryParse(host, out _) ? !host.Contains('%') : HostName().IsMatch(host));

    [GeneratedRegex(@"^(?=.{1,253}\z)([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\.?\z")]
    private static partial Regex HostName();

    // ---- Execution-runtime side ----

    private static int _open;

    internal static void Map(WebApplication app) => app.MapGet(Path, HandleAsync);

    private static async Task HandleAsync(HttpContext context)
    {
        var upgrade = context.Features.Get<IHttpUpgradeFeature>();
        if (upgrade is not { IsUpgradableRequest: true }
            || !string.Equals(context.Request.Headers.Upgrade.ToString(), UpgradeToken, StringComparison.OrdinalIgnoreCase))
        {
            await WriteFailureAsync(context, StatusCodes.Status400BadRequest, new(Codes.InvalidTarget, "The relay needs an upgrade request."));
            return;
        }
        var host = context.Request.Query["host"].ToString();
        if (!int.TryParse(context.Request.Query["port"], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || !int.TryParse(context.Request.Query["connectTimeoutMs"], NumberStyles.None, CultureInfo.InvariantCulture, out var timeoutMs)
            || timeoutMs is < 1 || timeoutMs > MaximumConnectTimeout.TotalMilliseconds || !IsValidTarget(host, port))
        {
            await WriteFailureAsync(context, StatusCodes.Status400BadRequest, new(Codes.InvalidTarget, "The host, port or timeout is not valid."));
            return;
        }
        if (Interlocked.Increment(ref _open) > MaximumOpen)
        {
            Interlocked.Decrement(ref _open);
            await WriteFailureAsync(context, StatusCodes.Status503ServiceUnavailable, new(Codes.Overload, $"At most {MaximumOpen} relays can be open."));
            return;
        }
        try
        {
            var (socket, failure) = await ConnectAsync(host, port, TimeSpan.FromMilliseconds(timeoutMs), context.RequestAborted);
            if (socket is null)
            {
                await WriteFailureAsync(context, StatusCodes.Status502BadGateway, failure!);
                return;
            }
            await using var network = new NetworkStream(socket, ownsSocket: true);
            context.Response.Headers.Upgrade = UpgradeToken;
            await using var opaque = await upgrade.UpgradeAsync();
            await PumpAsync(opaque, network, context.RequestAborted);
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    private static async Task WriteFailureAsync(HttpContext context, int status, Failure failure)
    {
        // An explicit length, never chunked: the client reads exactly this many bytes.
        var body = JsonSerializer.SerializeToUtf8Bytes(new { code = failure.Code, message = failure.Message });
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    /// <summary>Resolves through this process's resolver and tries each address in order within one deadline.</summary>
    internal static async Task<(Socket? Socket, Failure? Failure)> ConnectAsync(string host, int port, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal)) addresses = [literal];
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(host.TrimEnd('.'), deadline.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, new(Codes.TimedOut, $"Resolving {host} did not finish within {timeout.TotalSeconds:0} s."));
            }
            catch (SocketException)
            {
                return (null, new(Codes.DnsFailed, $"{host} does not resolve from the execution environment."));
            }
            if (addresses.Length == 0) return (null, new(Codes.DnsFailed, $"{host} does not resolve from the execution environment."));
        }
        Failure? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), deadline.Token);
                return (socket, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                return (null, new(Codes.TimedOut, $"Connecting to {host}:{port} timed out after {timeout.TotalSeconds:0} s."));
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => new(Codes.Refused, $"{host}:{port} refused the connection."),
                    SocketError.TimedOut => new(Codes.TimedOut, $"Connecting to {host}:{port} timed out."),
                    _ => new(Codes.Unreachable, $"{host}:{port} is unreachable ({exception.SocketErrorCode}).")
                };
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        return (null, last ?? new(Codes.Unreachable, $"{host}:{port} is unreachable."));
    }

    /// <summary>Copies both directions until either ends, then closes both. SSH needs no half-close.</summary>
    internal static async Task PumpAsync(Stream left, Stream right, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var forward = CopyAsync(left, right, stop.Token);
        var backward = CopyAsync(right, left, stop.Token);
        await Task.WhenAny(forward, backward);
        await stop.CancelAsync();
        await Task.WhenAll(Settle(forward), Settle(backward));
    }

    private static async Task CopyAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[PumpBufferBytes];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) return;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }
    }

    // Either direction ends by EOF, a reset or cancellation; none of those is an error for the other.
    private static async Task Settle(Task copy)
    {
        try { await copy; }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    // ---- Server side ----

    /// <summary>
    /// Opens a relay on the generation's control socket. Returns the connected stream after <c>101</c>, or the
    /// execution runtime's failure. The head is read byte by byte so no byte of the relayed stream is consumed with it.
    /// </summary>
    internal static async Task<(Stream? Stream, Failure? Failure)> OpenAsync(string socketPath, string authorization,
        string host, int port, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        if (!IsValidTarget(host, port)) return (null, new(Codes.InvalidTarget, "The host or port is not valid."));
        if (connectTimeout <= TimeSpan.Zero || connectTimeout > MaximumConnectTimeout)
            throw new ArgumentOutOfRangeException(nameof(connectTimeout));
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // The execution runtime answers after its own connect deadline; the grace covers the control round trip.
            deadline.CancelAfter(connectTimeout + TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), deadline.Token);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var request = $"GET {Path}?host={Uri.EscapeDataString(host)}&port={port}&connectTimeoutMs={(int)connectTimeout.TotalMilliseconds} HTTP/1.1\r\n" +
                          $"Host: harness-exec-runtime\r\nAuthorization: {authorization}\r\nConnection: Upgrade\r\nUpgrade: {UpgradeToken}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
            var head = await ReadHeadAsync(stream, deadline.Token);
            var (status, contentLength) = ParseHead(head);
            if (status == StatusCodes.Status101SwitchingProtocols) return (stream, null);
            await using (stream)
            {
                if (status == StatusCodes.Status401Unauthorized)
                    return (null, new(Codes.RuntimeRefused, "The execution runtime refused the relay request."));
                if (contentLength is null or < 1 or > MaximumErrorBodyBytes)
                    return (null, new(Codes.Unreachable, $"The execution runtime answered {status} without a usable reason."));
                var body = new byte[contentLength.Value];
                await stream.ReadExactlyAsync(body, deadline.Token);
                try
                {
                    using var document = JsonDocument.Parse(body);
                    var code = document.RootElement.GetProperty("code").GetString();
                    var message = document.RootElement.GetProperty("message").GetString();
                    if (code is { Length: > 0 and <= 64 } && message is { Length: > 0 and <= 1000 }) return (null, new(code, message));
                }
                catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException) { }
                return (null, new(Codes.Unreachable, $"The execution runtime answered {status} without a usable reason."));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            return (null, new(Codes.TimedOut, "The execution runtime did not answer the relay request in time."));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = new byte[MaximumHeadBytes];
        var length = 0;
        while (length < 4 || head[length - 4] != '\r' || head[length - 3] != '\n' || head[length - 2] != '\r' || head[length - 1] != '\n')
        {
            if (length == head.Length) throw new IOException("The execution runtime's relay response head is too large.");
            var read = await stream.ReadAsync(head.AsMemory(length, 1), cancellationToken);
            if (read == 0) throw new IOException("The execution runtime closed the relay before answering.");
            length += read;
        }
        return Encoding.ASCII.GetString(head, 0, length);
    }

    internal static (int Status, int? ContentLength) ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        var statusParts = lines[0].Split(' ', 3);
        if (statusParts.Length < 2 || statusParts[0] != "HTTP/1.1"
            || !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
            throw new IOException("The execution runtime's relay response is not HTTP/1.1.");
        int? contentLength = null;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line.AsSpan(0, colon).Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (int.TryParse(line.AsSpan(colon + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) contentLength = value;
        }
        return (status, contentLength);
    }
}
