internal sealed class ProviderStatusProbe
{
    private readonly IHttpClientFactory _httpClientFactory;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public ProviderStatusProbe(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// One <c>GET health</c>, and for a server without that route (or behind a proxy that passes only <c>/v1</c>) one
    /// <c>GET v1/models</c>: judged by the missing route alone, such a server would be down for good after one outage.
    /// An unavailable answer says why in <see cref="ProviderHealthStatus.Detail"/>, from fixed wording and the HTTP
    /// status only: nothing the server sent and no part of the request is repeated.
    /// </summary>
    internal async Task<ProviderHealthStatus> GetStatusAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var baseUrl = provider.Type == ProviderTypes.TensorFold ? TensorFoldEndpoint.Root(provider) : provider.RequireBaseUrl();
        var limit = provider.RequestTimeout < ProbeTimeout ? provider.RequestTimeout : ProbeTimeout;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            using var client = _httpClientFactory.CreateClient(
                OpenAiCompatibleContextService.HttpClientName);
            var health = await StatusAsync("health");
            if (health is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)) return Judged("health check (GET /health)", health);
            var models = await StatusAsync("v1/models");
            return models == System.Net.HttpStatusCode.NotFound ? Judged("health check (GET /health)", health) : Judged("model list (GET /v1/models)", models);

            async Task<System.Net.HttpStatusCode> StatusAsync(string path)
            {
                using var request = ProviderHttp.Request(provider, HttpMethod.Get, new Uri(baseUrl, path));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                return response.StatusCode;
            }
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
            return Unanswered("its health check", limit);
        }
    }

    // Shared with the other adapters' health checks (speech, AUTOMATIC1111, Stable Audio).
    internal static ProviderHealthStatus Unanswered(string request, TimeSpan limit) => new(ProviderHealthState.Unavailable,
        $"The server did not answer {request} within {limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s. It may be starting, overloaded or unreachable at this address.");

    /// <summary>
    /// A generation server's refusal of a health request: its credential (401, 403), an error of its own (5xx, where
    /// these servers answer when their model failed to load), or <paramref name="otherwise"/> for any other status.
    /// </summary>
    internal static ProviderHealthStatus GenerationServerRefused(string request, System.Net.HttpStatusCode status, string otherwise) =>
        new(ProviderHealthState.Unavailable, $"The server answered {request} with HTTP {(int)status}" + status switch
        {
            System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                $". It requires authentication: check the provider's credential in {GenerationProviderFailures.Settings}.",
            >= System.Net.HttpStatusCode.InternalServerError =>
                ": it is running but answers with an error. Its model may not be loaded, or it is starting or overloaded; check the server.",
            _ => $". {otherwise}"
        });

    internal static ProviderHealthStatus CredentialUnreadable(ProviderCredentialUnavailableException unusable) =>
        new(ProviderHealthState.Unavailable, Bounded($"{unusable.StatusDetail} Nothing was sent to the server."));

    internal static ProviderHealthStatus Unreached(HttpRequestException unreached)
    {
        // It answered, with a redirect the pipeline does not follow.
        if (unreached is ProviderRedirectRefusedException)
            return new(ProviderHealthState.Unavailable, ProviderRedirectRefusedException.StatusDetail);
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

    private static ProviderHealthStatus Judged(string request, System.Net.HttpStatusCode status) =>
        (int)status is >= 200 and < 300 ? new(ProviderHealthState.Reachable) : new(ProviderHealthState.Unavailable, Refused(request, status));

    private static string Refused(string request, System.Net.HttpStatusCode status) => $"The server answered its {request} with HTTP {(int)status}. " + status switch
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
