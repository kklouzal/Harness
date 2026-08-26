internal sealed class ProviderStatusProbe
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly LlamaCppSettings? _legacySettings;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public ProviderStatusProbe(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    internal ProviderStatusProbe(IHttpClientFactory httpClientFactory, LlamaCppSettings settings)
        : this(httpClientFactory)
    {
        _legacySettings = settings;
    }

    internal Task<string> GetStatusAsync(CancellationToken cancellationToken) =>
        GetStatusAsync(
            _legacySettings?.BaseUrl
                ?? throw new InvalidOperationException("A provider must be supplied for the status probe."),
            _legacySettings.RequestTimeout,
            cancellationToken);

    internal async Task<string> GetStatusAsync(ProviderConfig provider, CancellationToken cancellationToken)
        => await GetStatusAsync(provider.RequireHttpBaseUrl(), provider.RequestTimeout, cancellationToken);

    private async Task<string> GetStatusAsync(
        Uri baseUrl,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(requestTimeout < ProbeTimeout ? requestTimeout : ProbeTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl, "health"));
            using var client = _httpClientFactory.CreateClient("llama.cpp");
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            return response.IsSuccessStatusCode ? "reachable" : "unavailable";
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return "unavailable";
        }
    }
}
