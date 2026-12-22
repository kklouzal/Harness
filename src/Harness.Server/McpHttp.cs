using System.Net;

/// <summary>
/// The HTTP client of one MCP connection (docs/mcp.md#network). Destinations go through the shared
/// <see cref="GuardedConnector"/>: every resolved address must be public, or — with the server's
/// <c>allowPrivateNetwork</c> — private (loopback, RFC 1918, CGNAT, unique-local); plain http admits
/// only private addresses. There is no proxy, HTTP/1.1 is pinned, redirects are followed here hop by
/// hop (same origin only; each hop reconnects through the guard), and response bodies are bounded.
/// Credentials stay with the server's origin: a request elsewhere that carries a bearer token or one
/// of the server's static headers is refused (a legacy SSE server names its message endpoint itself).
/// OAuth discovery uses the same client.
/// </summary>
internal static class McpHttp
{
    internal const int MaximumRedirects = 5;
    // A non-streaming response, or one server-sent event of a streaming response.
    internal const int MaximumMessageBytes = 32 * 1024 * 1024;

    /// <summary>Address classification; tests substitute their own (production: <see cref="WebFetchAddressPolicy"/>).</summary>
    internal sealed record AddressPolicy(Func<IPAddress, bool> IsPublic, Func<IPAddress, bool> IsPrivateNetwork,
        Func<string, CancellationToken, Task<IPAddress[]>> Resolve)
    {
        internal static readonly AddressPolicy Production = new(WebFetchAddressPolicy.IsPublic,
            WebFetchAddressPolicy.IsPrivateNetwork, GuardedConnector.SystemResolver);
    }

    internal static HttpClient Create(bool allowPrivateNetwork, TimeSpan connectTimeout, AddressPolicy policy, Uri server,
        IReadOnlyCollection<string> credentialHeaders)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = connectTimeout,
            MaxResponseHeadersLength = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, token) =>
            {
                var https = context.InitialRequestMessage.RequestUri?.Scheme == Uri.UriSchemeHttps;
                var connector = new GuardedConnector(endpoint => https
                    ? policy.IsPublic(endpoint.Address) || allowPrivateNetwork && policy.IsPrivateNetwork(endpoint.Address)
                    : allowPrivateNetwork && policy.IsPrivateNetwork(endpoint.Address), policy.Resolve);
                return await connector.ConnectAsync(context, token);
            }
        };
        return new HttpClient(new CredentialOriginHandler(server, credentialHeaders,
            new ChallengeHandler(new RedirectHandler(new BoundedResponseHandler(handler)))))
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    /// <summary>
    /// What the server refused during one MCP request flow (set by the caller, filled by
    /// <see cref="ChallengeHandler"/>): the scope of the last 403 <c>insufficient_scope</c> challenge.
    /// The SDK turns a challenge it will not step up again into a generic failure, so the caller
    /// classifies that failure from this observation, not from the message.
    /// </summary>
    internal sealed class ChallengeObservation
    {
        private static readonly AsyncLocal<ChallengeObservation?> CurrentFlow = new();
        private string? scope;

        internal string? InsufficientScope => Volatile.Read(ref scope);

        internal static ChallengeObservation Begin() => CurrentFlow.Value = new();

        /// <summary>Whether the request flow running now was refused with 403 <c>insufficient_scope</c>.</summary>
        internal static bool InsufficientScopeObserved => CurrentFlow.Value?.InsufficientScope is not null;

        internal static void Record(string scope)
        {
            if (CurrentFlow.Value is { } observation) Volatile.Write(ref observation.scope, scope);
        }
    }

    private sealed class ChallengeHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.Forbidden && InsufficientScope(response) is { } scope)
                ChallengeObservation.Record(scope);
            return response;
        }
    }

    // RFC 6750 §3: Bearer error="insufficient_scope" with the scope the request needs.
    internal static string? InsufficientScope(HttpResponseMessage response)
    {
        foreach (var challenge in response.Headers.WwwAuthenticate)
        {
            if (!string.Equals(challenge.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || challenge.Parameter is not { } parameters)
                continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(parameters, @"(?:^|,)\s*error\s*=\s*""?insufficient_scope""?\s*(?:,|$)"))
                continue;
            var match = System.Text.RegularExpressions.Regex.Match(parameters, @"(?:^|,)\s*scope\s*=\s*""([^""]*)""");
            // A scope that is not a bounded scope list counts as unnamed.
            return match.Success ? ValidScope(match.Groups[1].Value) ?? "" : "";
        }
        return null;
    }

    /// <summary>The longest scope Harness keeps (the API's and the web's bound for <c>oauth.stepUpScope</c>).</summary>
    internal const int MaximumScopeLength = 4096;

    /// <summary>A server-named scope as RFC 6749 §3.3 defines it (space-separated tokens of %x21 / %x23-5B / %x5D-7E), bounded; otherwise null.</summary>
    internal static string? ValidScope(string? scope) =>
        scope is { Length: > 0 and <= MaximumScopeLength }
        && System.Text.RegularExpressions.Regex.IsMatch(scope, @"\A[\x21\x23-\x5B\x5D-\x7E]+(?: [\x21\x23-\x5B\x5D-\x7E]+)*\z")
            ? scope : null;

    // The SDK sends every request of a connection through this client: MCP messages to the endpoints
    // the server names (a legacy SSE server's endpoint event may name any URL) and OAuth discovery and
    // token requests to the authorization server. Only the server's own origin may receive its bearer
    // token or static headers; OAuth client authentication (Basic) at the authorization server is unaffected.
    private sealed class CredentialOriginHandler(Uri server, IReadOnlyCollection<string> credentialHeaders, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is { } target && !SameOrigin(server, target)
                && (string.Equals(request.Headers.Authorization?.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                    || credentialHeaders.Any(request.Headers.Contains)))
                throw new RefusedException($"The MCP server directed a request with its credentials to another origin ({target.Scheme}://{target.Authority}); Harness sends credentials only to the server's own origin.");
            return base.SendAsync(request, token);
        }
    }

    private static bool SameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    /// <summary>A refused redirect or response; the message names the reason, never credentials.</summary>
    internal sealed class RefusedException(string message) : HttpRequestException(message);

    // Follows same-origin redirects: 307/308 resend the request, 301/302/303 are followed only
    // for GET. A cross-origin redirect is refused so credentials never reach another origin.
    private sealed class RedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            if (request.Content is not null) await request.Content.LoadIntoBufferAsync(token);
            var current = request;
            try
            {
                for (var hop = 0; ; hop++)
                {
                    var response = await base.SendAsync(current, token);
                    var status = (int)response.StatusCode;
                    if (status is not (301 or 302 or 303 or 307 or 308)) return response;
                    var location = response.Headers.Location;
                    response.Dispose();
                    if (location is null) throw new RefusedException($"The MCP server sent HTTP {status} without a Location.");
                    var next = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
                    if (!SameOrigin(current.RequestUri!, next))
                        throw new RefusedException($"The MCP server redirected to another origin ({next.Scheme}://{next.Authority}); Harness does not follow cross-origin redirects.");
                    if (hop == MaximumRedirects) throw new RefusedException($"The MCP server redirected more than {MaximumRedirects} times.");
                    var resend = status is 307 or 308;
                    if (!resend && current.Method != HttpMethod.Get && current.Method != HttpMethod.Head)
                        throw new RefusedException($"The MCP server answered a {current.Method} with HTTP {status}; only 307 and 308 redirects keep the request.");
                    var copy = new HttpRequestMessage(current.Method, next)
                    {
                        Version = HttpVersion.Version11,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    foreach (var header in current.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    foreach (var option in current.Options) ((IDictionary<string, object?>)copy.Options)[option.Key] = option.Value;
                    if (current.Content is not null)
                    {
                        var content = new ByteArrayContent(await current.Content.ReadAsByteArrayAsync(token));
                        foreach (var header in current.Content.Headers) content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        copy.Content = content;
                    }
                    if (!ReferenceEquals(current, request)) current.Dispose();
                    current = copy;
                }
            }
            finally
            {
                if (!ReferenceEquals(current, request)) current.Dispose();
            }
        }
    }

    private sealed class BoundedResponseHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            var streaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
            response.Content = new BoundedContent(response.Content, streaming);
            return response;
        }
    }

    private sealed class BoundedContent : HttpContent
    {
        private readonly HttpContent inner;
        private readonly bool streaming;

        internal BoundedContent(HttpContent inner, bool streaming)
        {
            this.inner = inner;
            this.streaming = streaming;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token) =>
            new MessageBoundStream(await inner.ReadAsStreamAsync(token), streaming);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            await using var source = await CreateContentReadStreamAsync(token);
            await source.CopyToAsync(stream, token);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // Bounds one message: the whole body, or for an event stream the bytes between blank lines
    // (one event), so a long-lived stream is not cut while a single event cannot grow unbounded.
    // It also repairs escaped halves of surrogate pairs (JsonEscapes), which would lose the whole message: the SDK's
    // parser refuses them and the call would end as a broken connection. An escape cut by a read waits for its rest,
    // which never delays a complete event: one ends with a blank line.
    internal sealed class MessageBoundStream(Stream inner, bool streaming) : Stream
    {
        private readonly byte[] buffer = new byte[16 * 1024];
        private long current;
        private int lineLength;
        // buffer[start..settled] is ready for the reader; buffer[settled..end] is an escape still arriving.
        private int start, settled, end;
        private bool ended;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] destination, int offset, int count)
        {
            while (start == settled && !ended) Accept(inner.Read(Free().Span));
            return Take(destination.AsSpan(offset, count));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
        {
            while (start == settled && !ended) Accept(await inner.ReadAsync(Free(), token));
            return Take(destination.Span);
        }

        public override Task<int> ReadAsync(byte[] destination, int offset, int count, CancellationToken token) =>
            ReadAsync(destination.AsMemory(offset, count), token).AsTask();

        private int Take(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, settled - start);
            buffer.AsSpan(start, count).CopyTo(destination);
            start += count;
            return count;
        }

        // Everything settled was taken: what is left moves to the front.
        private Memory<byte> Free()
        {
            buffer.AsSpan(settled, end - settled).CopyTo(buffer);
            end -= settled;
            start = settled = 0;
            return buffer.AsMemory(end);
        }

        private void Accept(int read)
        {
            Account(buffer.AsSpan(end, read));
            end += read;
            ended = read == 0;
            settled = JsonEscapes.RepairSurrogates(buffer.AsSpan(0, end), ended);
        }

        private void Account(ReadOnlySpan<byte> read)
        {
            foreach (var value in read)
            {
                current++;
                if (!streaming) continue;
                if (value == (byte)'\n')
                {
                    if (lineLength == 0) current = 0; // A blank line ends the event.
                    lineLength = 0;
                }
                else if (value != (byte)'\r') lineLength++;
            }
            if (current > MaximumMessageBytes)
                throw new RefusedException($"An MCP server message exceeded {MaximumMessageBytes / (1024 * 1024)} MiB.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
