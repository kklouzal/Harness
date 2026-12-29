using System.Globalization;
using System.Net;

/// <summary>
/// What a vLLM server is doing now, from its Prometheus gauges (<c>GET /metrics</c>): the requests it runs and the ones that
/// wait for it, summed over its engines. vLLM reports no number of requests it serves at once; it admits until its KV cache
/// is full, so requests that wait are the only sign that it has enough. Volatile, like TensorFold's statistics.
/// </summary>
internal sealed class VllmLoadReader(IHttpClientFactory httpClientFactory)
{
    // A single engine's exposition is about 100 KiB; this leaves room for many engines and future histograms.
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    private const string RunningGauge = "vllm:num_requests_running";
    private const string WaitingGauge = "vllm:num_requests_waiting";

    /// <summary>Null from a server that does not publish them (no route, no access, or metrics without both gauges).</summary>
    internal async Task<VllmLoad?> ReadAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        using var request = ProviderHttp.Request(provider.Id, HttpMethod.Get, new Uri(provider.RequireBaseUrl(), "metrics"));
        using var client = httpClientFactory.CreateClient(OpenAiCompatibleContextService.HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
            or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(stream, MaxResponseBytes,
            () => new InvalidDataException($"The metrics are larger than {MaxResponseBytes} bytes."));
        using var reader = new StreamReader(bounded);
        double? running = null, waiting = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            running = Sum(running, line, RunningGauge);
            waiting = Sum(waiting, line, WaitingGauge);
        }
        return running is { } runs && waiting is { } waits ? new((long)runs, (long)waits) : null;
    }

    // One sample line: name, optional {labels}, a space and the value (Prometheus text format 0.0.4). A longer name, such as
    // vllm:num_requests_waiting_by_reason, is another metric.
    private static double? Sum(double? total, string line, string gauge)
    {
        if (!line.StartsWith(gauge, StringComparison.Ordinal) || line.Length == gauge.Length || line[gauge.Length] is not ('{' or ' '))
            return total;
        var labels = line[gauge.Length] == '{' ? line.LastIndexOf('}') : gauge.Length - 1;
        var sample = labels < 0 ? default : line.AsSpan(labels + 1).Trim();
        var end = sample.IndexOf(' '); // An optional timestamp follows the value.
        return double.TryParse(end < 0 ? sample : sample[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && value is >= 0 and <= int.MaxValue ? (total ?? 0) + value : total;
    }
}

internal sealed record VllmLoad(long Running, long Waiting);
