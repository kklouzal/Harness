internal sealed class ProviderStatusProbe
{
    private readonly IHttpClientFactory _httpClientFactory;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public ProviderStatusProbe(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// One <c>GET health</c>. An unavailable answer says why in <see cref="ProviderHealthStatus.Detail"/>, from fixed
    /// wording and the HTTP status only: nothing the server sent and no part of the request is repeated.
    /// </summary>
    internal async Task<ProviderHealthStatus> GetStatusAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var baseUrl = provider.Type == ProviderTypes.TensorFold ? TensorFoldEndpoint.Root(provider) : provider.RequireBaseUrl();
        var limit = provider.RequestTimeout < ProbeTimeout ? provider.RequestTimeout : ProbeTimeout;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            using var request = ProviderHttp.Request(provider, HttpMethod.Get, new Uri(baseUrl, "health"));
            using var client = _httpClientFactory.CreateClient(
                OpenAiCompatibleContextService.HttpClientName);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            return response.IsSuccessStatusCode
                ? new(ProviderHealthState.Reachable)
                : new(ProviderHealthState.Unavailable, Refused(response.StatusCode));
        }
        // The stored credential cannot be read (no credential key, or another key): nothing was sent, and the message names the fix.
        catch (ProviderCredentialUnavailableException unusable)
        {
            return CredentialUnreadable(unusable);
        }
        catch (HttpRequestException unreached)
        {
            return Unreached(unreached);
        }
        catch (Exception exception) when (
            exception is TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new(ProviderHealthState.Unavailable,
                $"The server did not answer its health check within {limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s. It may be starting, overloaded or unreachable at this address.");
        }
    }

    // Shared with the other adapters whose health check is one request (OpenAiSpeechTransport).
    internal static ProviderHealthStatus CredentialUnreadable(ProviderCredentialUnavailableException unusable) =>
        new(ProviderHealthState.Unavailable, Bounded($"{unusable.StatusDetail} Nothing was sent to the server."));

    internal static ProviderHealthStatus Unreached(HttpRequestException unreached)
    {
        var reason = unreached.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "its host name did not resolve",
            HttpRequestError.SecureConnectionError => "the TLS connection failed; check the https address and the server's certificate",
            HttpRequestError.ConnectionError => "the connection was refused or timed out",
            _ => "the request failed before an answer arrived"
        };
        return new(ProviderHealthState.Unavailable,
            $"The server could not be reached: {reason}. Check that it is running and the Base URL in {GenerationProviderFailures.Settings}.");
    }

    private static string Refused(System.Net.HttpStatusCode status) => $"The server answered its health check (GET /health) with HTTP {(int)status}. " + status switch
    {
        System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
            $"It requires authentication: check the provider's credential in {GenerationProviderFailures.Settings}.",
        System.Net.HttpStatusCode.NotFound =>
            "The address answers but has no health route: check the Base URL (the server address without /v1) and that the provider type matches the server.",
        System.Net.HttpStatusCode.ServiceUnavailable => "The server is up but not ready; its model may still be loading.",
        >= System.Net.HttpStatusCode.MultipleChoices and < System.Net.HttpStatusCode.BadRequest =>
            "It redirects elsewhere: enter the address the redirect leads to as the Base URL.",
        _ => "Check the server's own log."
    };

    private static string Bounded(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= ProviderHealthStatus.MaxDetailLength ? line : line[..ProviderHealthStatus.MaxDetailLength];
    }
}
