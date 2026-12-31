using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// BlockedFor is relative to the response's receipt (TimeSpan.MaxValue: beyond a year, treated as
// indefinite), so callers measure it on monotonic time; wall time is only for a displayed retry_at.
// Burst is how many requests the provider takes in a second.
internal sealed record BraveRateObservation(TimeSpan? BlockedFor, int Burst);

// Concrete fixed-host transport. It deliberately avoids IHttpClientFactory's
// URI logging: a request URI contains the user's search query.
internal sealed class BraveSearchClient : IDisposable
{
    internal const int MaximumResponseBytes = 1_048_576;
    internal const string Endpoint = "https://api.search.brave.com/res/v1/web/search";
    private readonly HttpClient client;
    private readonly bool ownsClient;
    public BraveSearchClient()
    {
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxResponseHeadersLength = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        ownsClient = true;
    }
    internal BraveSearchClient(HttpClient client) { this.client = client; }

    internal async Task<WebSearchResult> SearchAsync(WebSearchConfiguration settings, WebSearchTool.Arguments args,
        TimeProvider clock, Action<BraveRateObservation> observeRate, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, RequestUri(args, settings.Preferences));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("X-Subscription-Token", settings.Key);
        if (args.Refresh) request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var now = clock.GetUtcNow();
        var rates = Rates(response, now);
        observeRate(rates);
        if (!response.IsSuccessStatusCode)
        {
            // No error body is read or interpolated. It may contain request
            // credentials, user query text, HTML, or arbitrary provider content.
            throw (int)response.StatusCode switch
            {
                401 or 403 => new WebSearchException("credentials_rejected", "Brave rejected Web Search access. Check the saved API key and subscription in Settings → Web Search."),
                429 => new WebSearchException("rate_limited", "Brave rate or quota allowance is exhausted. Respect retry_at; do not immediately repeat the search.", rates.BlockedFor is { } blocked ? RetryAt(now, blocked) : null),
                400 or 422 => new WebSearchException("request_rejected", "Brave rejected the validated search options. Review query, locale and freshness; Harness did not broaden or retry the search."),
                >= 300 and < 400 => new WebSearchException("redirect_rejected", "Brave returned a redirect. Harness did not forward the credential to another destination."),
                _ => new WebSearchException("provider_unavailable", "Brave Search is temporarily unavailable. No usable search result was obtained.")
            };
        }
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new WebSearchException("response_too_large", "Brave response exceeded the 1 MiB decoded-body safety limit.");
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))) throw BraveSearchResults.Protocol();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await using var bounded = new BoundedReadStream(stream, MaximumResponseBytes,
            () => new WebSearchException("response_too_large", "Brave response exceeded the 1 MiB decoded-body safety limit."), leaveOpen: true);
        using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 48 }, token);
        token.ThrowIfCancellationRequested();
        return BraveSearchResults.Parse(document.RootElement, args, settings.Preferences, clock.GetUtcNow(), token);
    }

    internal static Uri RequestUri(WebSearchTool.Arguments args, WebSearchPreferences defaults)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("q", args.Query), new("count", args.Count.ToString(CultureInfo.InvariantCulture)),
            new("offset", args.Page.ToString(CultureInfo.InvariantCulture)), new("country", args.Country ?? defaults.Country),
            new("search_lang", args.Language ?? defaults.Language), new("safesearch", defaults.SafeSearch),
            new("spellcheck", args.Spellcheck ? "true" : "false"), new("result_filter", "web"),
            new("text_decorations", "false"), new("extra_snippets", "true")
        };
        if (args.Freshness is not null) query.Add(new("freshness", WebSearchTool.WireFreshness(args.Freshness)!));
        return new Uri(Endpoint + "?" + string.Join("&", query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
    }
    internal static BraveRateObservation Rates(HttpResponseMessage response, DateTimeOffset now)
    {
        var limits = Numbers(response, "X-RateLimit-Limit");
        var left = Numbers(response, "X-RateLimit-Remaining");
        var reset = Numbers(response, "X-RateLimit-Reset");
        // Durations from now; an HTTP-date Retry-After is the only wall-clock input.
        TimeSpan? blocked = null;
        for (var i = 0; i < Math.Min(left.Length, reset.Length); i++)
        {
            if (left[i] != 0 || i < limits.Length && limits[i] == 0) continue; // limit zero means unlimited
            if (reset[i] > 0) blocked = Longer(blocked, reset[i] > 366 * 86400d ? TimeSpan.MaxValue : TimeSpan.FromSeconds(reset[i]));
        }
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            blocked = Longer(blocked, delta.TotalSeconds > 366 * 86400d ? TimeSpan.MaxValue : delta);
        else if (response.Headers.RetryAfter?.Date is { } date && date > now)
            blocked = Longer(blocked, (date - now).TotalSeconds > 366 * 86400d ? TimeSpan.MaxValue : date - now);
        if ((int)response.StatusCode == 429 && blocked is null) blocked = TimeSpan.FromSeconds(60);
        var burst = 1; // safe default until a valid burst-window policy is reported
        if (response.Headers.TryGetValues("X-RateLimit-Policy", out var policy))
        {
            var first = string.Join(",", policy).Split(',')[0].Split(';');
            if (first.Length == 2 && first[1].Trim() == "w=1" && long.TryParse(first[0].Trim(), out var reported) && reported is > 0 and <= 1000)
                burst = (int)reported;
        }
        return new(blocked, burst);
    }
    // The displayed retry_at for a block measured from now.
    internal static DateTimeOffset RetryAt(DateTimeOffset now, TimeSpan blocked) =>
        blocked >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + blocked;
    private static TimeSpan Longer(TimeSpan? old, TimeSpan value) => old is null || value > old ? value : old.Value;
    private static double[] Numbers(HttpResponseMessage response, string header)
    {
        if (!response.Headers.TryGetValues(header, out var fields)) return [];
        var raw = string.Join(",", fields);
        if (raw.Length > 1024) return [];
        var values = raw.Split(',');
        if (values.Length > 8) return [];
        var result = new double[values.Length];
        for (var i = 0; i < result.Length; i++)
            if (!double.TryParse(values[i].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result[i])
                || !double.IsFinite(result[i]) || result[i] < 0 || result[i] > long.MaxValue) return [];
        return result;
    }
    public void Dispose() { if (ownsClient) client.Dispose(); }
}
