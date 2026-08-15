internal sealed class ProviderStatusProbe(
    IHttpClientFactory httpClientFactory,
    LlamaCppSettings settings)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    internal async Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.BaseUrl, "health"));
            using var client = httpClientFactory.CreateClient("llama.cpp");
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
