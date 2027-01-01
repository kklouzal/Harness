using System.Net;
using System.Net.Sockets;

/// <summary>
/// The HTTP clients of shared providers (chat, streaming, counting and metadata, health, embeddings, speech, images,
/// generated audio, reranking) and the one place their credential is applied (docs/providers.md#credentials). A request
/// names its provider with <see cref="Request(Guid, HttpMethod, Uri)"/>; <see cref="ProviderCredentialHandler"/> adds that
/// provider's credential only to its own origin and follows redirects itself, so a credential never reaches another
/// origin. Logged request headers are redacted.
/// </summary>
internal static class ProviderHttp
{
    /// <summary>
    /// A provider's whole JSON response body, read through <see cref="BoundedReadStream"/>: more than
    /// <paramref name="maxBytes"/> throws <paramref name="tooLarge"/>'s exception, and invalid JSON is a
    /// <see cref="ProviderProtocolException"/> with <paramref name="invalidJsonMessage"/>. The stream stays open.
    /// </summary>
    internal static async Task<System.Text.Json.JsonDocument> ReadBoundedJsonAsync(Stream stream, int maxBytes,
        Func<Exception> tooLarge, string invalidJsonMessage, System.Text.Json.JsonDocumentOptions options,
        CancellationToken cancellationToken)
    {
        await using var bounded = new BoundedReadStream(stream, maxBytes, tooLarge, leaveOpen: true);
        try { return await System.Text.Json.JsonDocument.ParseAsync(bounded, options, cancellationToken); }
        catch (System.Text.Json.JsonException exception) { throw new ProviderProtocolException(invalidJsonMessage, exception); }
    }

    internal static readonly HttpRequestOptionsKey<Guid> ProviderIdOption = new("Harness.ProviderId");

    /// <summary>Set on a request whose every hop must stay on its first origin, credential or not (generated-audio downloads).</summary>
    internal static readonly HttpRequestOptionsKey<bool> SameOriginOnlyOption = new("Harness.SameOriginOnly");

    internal static readonly string[] ClientNames =
    [
        OpenAiCompatibleContextService.HttpClientName, OpenAiChatTransport.HttpClientName, OpenAiEmbeddingTransport.HttpClientName,
        OpenAiSpeechTransport.HttpClientName, Automatic1111Transport.HttpClientName, GradioAudioTransport.HttpClientName,
        LlamaCppRerankTransport.HttpClientName
    ];

    internal static IServiceCollection AddProviderHttpClients(this IServiceCollection services)
    {
        services.AddTransient<ProviderCredentialHandler>();
        foreach (var name in ClientNames)
            services.AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
                // Redirects are followed by ProviderCredentialHandler, which knows where the credential may go.
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectCallback = ConnectAsync })
                .AddHttpMessageHandler<ProviderCredentialHandler>()
                .RedactLoggedHeaders(_ => true);
        return services;
    }

    // A provider may work in silence for as long as its timeout allows, up to a day. The timeout therefore cannot tell a
    // busy server from one that is gone without closing the connection; the kernel's probes can, within about two minutes.
    // They also keep an idle connection known to the address translation and firewalls on its way.
    internal const int KeepAliveIdleSeconds = 60;
    internal const int KeepAliveIntervalSeconds = 15;
    internal const int KeepAliveProbes = 4;

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        // As the handler connects by itself, with the probes added.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveIdleSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveProbes);
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static HttpRequestMessage Request(Guid providerId, HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Options.Set(ProviderIdOption, providerId);
        return request;
    }

    internal static HttpRequestMessage Request(ProviderConfig provider, HttpMethod method, Uri uri) => Request(provider.Id, method, uri);

    /// <summary>
    /// RFC 9110 Retry-After: delay-seconds or an HTTP-date. A date already past means "now"; an absent or unparsable
    /// header is no hint.
    /// </summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is not { } retryAfter) return null;
        if ((retryAfter.Delta ?? retryAfter.Date - now) is not { } wait) return null;
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    internal static Uri Origin(Uri uri) => new(uri.GetLeftPart(UriPartial.Authority) + "/");

    internal static bool SameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    /// <summary>
    /// What an Administrator must change before the provider can be used, when the pipeline refused a request for its
    /// configuration (an unusable credential, a redirect it does not follow); null for any other failure. Waiting cures
    /// neither, so neither is a provider outage. Fixed wording: any account that may use the provider can read it.
    /// </summary>
    internal static string? ConfigurationFault(Exception exception) => exception switch
    {
        ProviderCredentialUnavailableException unusable => unusable.StatusDetail,
        ProviderRedirectRefusedException => ProviderRedirectRefusedException.StatusDetail,
        _ => null
    };
}

/// <summary>A redirect to another origin that Harness does not follow. The message names the target, for logs only.</summary>
internal sealed class ProviderRedirectRefusedException(string message) : HttpRequestException(message)
{
    internal const string StatusDetail =
        "The server redirects to another address, which Harness does not follow. An Administrator can enter that address as the base URL in "
        + GenerationProviderFailures.Settings + ".";
}

/// <summary>
/// Applies a provider's credential to requests for its origin and follows redirects with the platform's rules
/// (at most 50; 300/301/302 turn POST into GET, 303 turns everything but HEAD into GET, 307/308 resend; never
/// https to http). A redirect that would carry the credential to another origin is refused.
/// </summary>
internal sealed class ProviderCredentialHandler(IProviderCredentialSource credentials) : DelegatingHandler
{
    internal const int MaximumRedirects = 50;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var binding = request.Options.TryGetValue(ProviderHttp.ProviderIdOption, out var providerId)
            ? await credentials.ResolveAsync(providerId, cancellationToken) : null;
        var carries = Apply(request, binding);
        var response = await base.SendAsync(request, cancellationToken);
        for (var redirects = 0; redirects < MaximumRedirects; redirects++)
        {
            if (response.StatusCode is not (HttpStatusCode.MultipleChoices or HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                || response.Headers.Location is not { } location) return response;
            var current = request.RequestUri!;
            var target = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps
                || current.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp) return response;
            if (request.Options.TryGetValue(ProviderHttp.SameOriginOnlyOption, out var sameOrigin) && sameOrigin
                && !ProviderHttp.SameOrigin(current, target))
            {
                response.Dispose();
                throw new ProviderRedirectRefusedException(
                    $"The provider redirected a request to another origin ({target.Scheme}://{target.Authority}); this request must stay on the provider's own origin.");
            }
            if (carries && !binding!.Covers(target))
            {
                response.Dispose();
                throw new ProviderRedirectRefusedException(
                    $"The provider redirected a request to another origin ({target.Scheme}://{target.Authority}); Harness sends a provider's credential only to its own origin. Set the provider's base URL to the final address.");
            }
            var status = response.StatusCode;
            response.Dispose();
            if (status is HttpStatusCode.MultipleChoices or HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    && request.Method == HttpMethod.Post
                || status == HttpStatusCode.SeeOther && request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            {
                request.Method = HttpMethod.Get;
                request.Content = null;
                if (request.Headers.TransferEncodingChunked == true) request.Headers.TransferEncodingChunked = false;
            }
            request.RequestUri = target;
            carries = Apply(request, binding);
            response = await base.SendAsync(request, cancellationToken);
        }
        return response;
    }

    private static bool Apply(HttpRequestMessage request, ProviderCredentialBinding? binding)
    {
        if (binding is null) return false;
        binding.Credential.Remove(request.Headers);
        if (!binding.Covers(request.RequestUri!)) return false;
        binding.Credential.Apply(request.Headers);
        return true;
    }
}
