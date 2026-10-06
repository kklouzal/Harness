internal sealed class ProviderStatusProbe
{
    private readonly IHttpClientFactory _httpClientFactory;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public ProviderStatusProbe(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    internal async Task<ProviderHealthState> GetStatusAsync(ProviderConfig provider, CancellationToken cancellationToken)
        => await GetStatusAsync(provider.Type == ProviderTypes.TensorFold
            ? TensorFoldEndpoint.Root(provider) : provider.RequireBaseUrl(), provider.RequestTimeout, cancellationToken);

    private async Task<ProviderHealthState> GetStatusAsync(
        Uri baseUrl,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(requestTimeout < ProbeTimeout ? requestTimeout : ProbeTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl, "health"));
            using var client = _httpClientFactory.CreateClient(
                OpenAiCompatibleContextService.HttpClientName);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            return response.IsSuccessStatusCode
                ? ProviderHealthState.Reachable
                : ProviderHealthState.Unavailable;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return ProviderHealthState.Unavailable;
        }
    }
}
