using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>The saved keyset an operation uses: production only (docs/ebay.md). Never logged or serialized.</summary>
internal sealed record EbayCredentials(string ClientId, string ClientSecret, string Marketplace)
{
    public override string ToString() => "EbayCredentials [credential redacted]";
}

// The Browse API over one fixed host (https://api.ebay.com). Like BraveSearchClient it builds its own HttpClient without
// IHttpClientFactory's logging, because request URIs carry the user's query and headers carry tokens. The application
// access token (OAuth client credentials grant, valid for expires_in = 7,200 s) is kept in memory per keyset, replaced
// shortly before it expires, minted by one caller at a time, and never logged or returned.
internal sealed class EbayClient : IDisposable
{
    internal const string TokenEndpoint = "https://api.ebay.com/identity/v1/oauth2/token";
    internal const string BrowseEndpoint = "https://api.ebay.com/buy/browse/v1";
    // The Browse API's search and item methods need only the public-data scope.
    internal const string Scope = "https://api.ebay.com/oauth/api_scope";
    internal const int MaximumTokenResponseBytes = 64 * 1024;
    internal const int MaximumSearchResponseBytes = 1_048_576;
    // An item carries the seller's full HTML description, which can be large.
    internal const int MaximumItemResponseBytes = 4 * 1_048_576;
    internal const int MaximumTokenBytes = 16 * 1024;
    // A token is replaced once less than this remains, so a request never starts with one about to expire.
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim minting = new(1, 1);
    private readonly object sync = new();
    private CachedToken? token;

    public EbayClient(TimeProvider clock) : this(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseHeadersLength = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    { Timeout = Timeout.InfiniteTimeSpan }, clock) => ownsClient = true;

    internal EbayClient(HttpClient client, TimeProvider clock) { this.client = client; this.clock = clock; }

    /// <summary>Forgets the cached token (the keyset was replaced or removed).</summary>
    internal void Invalidate() { lock (sync) token = null; }

    internal async Task<EbaySearchResult> SearchAsync(EbayCredentials credentials, EbayTool.Arguments arguments, CancellationToken cancellationToken)
    {
        using var document = await GetAsync(credentials, SearchUri(arguments, credentials.Marketplace), MaximumSearchResponseBytes, item: false,
            forceNewToken: false, cancellationToken);
        return EbayResults.ParseSearch(document.RootElement, arguments, credentials.Marketplace);
    }

    internal async Task<EbayItemDetails> GetItemAsync(EbayCredentials credentials, string itemId, CancellationToken cancellationToken)
    {
        using var document = await GetAsync(credentials, ItemUri(itemId), MaximumItemResponseBytes, item: true, forceNewToken: false, cancellationToken);
        return EbayResults.ParseItem(document.RootElement, credentials.Marketplace, cancellationToken);
    }

    /// <summary>The Settings test: a newly minted token, then a one-result search.</summary>
    internal async Task TestAsync(EbayCredentials credentials, CancellationToken cancellationToken)
    {
        var arguments = new EbayTool.Arguments("phone", Limit: 1);
        using var document = await GetAsync(credentials, SearchUri(arguments, credentials.Marketplace), MaximumSearchResponseBytes, item: false,
            forceNewToken: true, cancellationToken);
        EbayResults.ParseSearch(document.RootElement, arguments, credentials.Marketplace);
    }

    internal static Uri SearchUri(EbayTool.Arguments arguments, string marketplace)
    {
        var query = new List<KeyValuePair<string, string>> { new("q", arguments.Query!) };
        if (EbayTool.Filter(arguments, EbayMarketplaces.Currency(marketplace)) is { } filter) query.Add(new("filter", filter));
        if (EbayTool.Sorts[arguments.Sort] is { } sort) query.Add(new("sort", sort));
        query.Add(new("limit", arguments.Limit.ToString(CultureInfo.InvariantCulture)));
        // offset must be zero or a multiple of limit (error 12515).
        if (arguments.Page > 0) query.Add(new("offset", (arguments.Page * arguments.Limit).ToString(CultureInfo.InvariantCulture)));
        return new Uri(BrowseEndpoint + "/item_summary/search?" + string.Join("&",
            query.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))));
    }

    internal static Uri ItemUri(string itemId) => EbayTool.IsLegacyItemId(itemId)
        ? new Uri(BrowseEndpoint + "/item/get_item_by_legacy_id?legacy_item_id=" + itemId)
        : new Uri(BrowseEndpoint + "/item/" + Uri.EscapeDataString(itemId));

    private async Task<JsonDocument> GetAsync(EbayCredentials credentials, Uri uri, int maximumBytes, bool item, bool forceNewToken,
        CancellationToken cancellationToken)
    {
        var access = await TokenAsync(credentials, forceNewToken, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            request.Headers.Add("X-EBAY-C-MARKETPLACE-ID", credentials.Marketplace);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            // A token eBay no longer accepts (revoked, or expired early) is replaced once; a second refusal is the keyset's.
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                access = await TokenAsync(credentials, forceNew: true, cancellationToken, rejected: access);
                continue;
            }
            if (!response.IsSuccessStatusCode) throw await FailureAsync(response, item, cancellationToken);
            return await ReadJsonAsync(response, maximumBytes, cancellationToken);
        }
    }

    // One mint at a time (single flight): a caller that waited behind another's mint reuses that token when it was received
    // after this caller asked, or, after a rejection, when it is not the rejected one. Otherwise a token is replaced only
    // once it is close to expiry, or when the caller asks for a new one (the Settings test).
    private async Task<string> TokenAsync(EbayCredentials credentials, bool forceNew, CancellationToken cancellationToken, string? rejected = null)
    {
        var key = KeyOf(credentials);
        if (!forceNew && Usable(key) is { } cached) return cached;
        var requested = clock.GetTimestamp();
        await minting.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
            {
                if (token is { } current && current.Key == key && clock.GetTimestamp() < current.RefreshAt
                    && (rejected is not null ? current.Value != rejected : !forceNew || current.ReceivedAt > requested))
                    return current.Value;
            }
            var minted = await MintAsync(credentials, cancellationToken);
            lock (sync) token = minted with { Key = key };
            return minted.Value;
        }
        finally { minting.Release(); }
    }

    private string? Usable(string key)
    {
        lock (sync)
            return token is { } current && current.Key == key && clock.GetTimestamp() < current.RefreshAt ? current.Value : null;
    }

    private async Task<CachedToken> MintAsync(EbayCredentials credentials, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials"), new("scope", Scope)])
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.ClientId + ":" + credentials.ClientSecret)));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var received = clock.GetTimestamp();
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (status == 429) throw RateLimited(response);
            if (status >= 500) throw Unavailable();
            if (status is >= 300 and < 400) throw Redirected();
            // The OAuth error code (RFC 6749 5.2) decides the message; its description and the body are not repeated.
            var error = await OAuthErrorAsync(response, cancellationToken);
            throw error is "invalid_scope" or "unauthorized_client"
                ? new EbayException("access_denied", "eBay refused this keyset the Browse API's public-data scope. Check the keyset's production API access on developer.ebay.com.")
                : new EbayException("credentials_rejected", "eBay rejected the saved Client ID or Client Secret. Check the production keyset in Settings → eBay.");
        }
        using var document = await ReadJsonAsync(response, MaximumTokenResponseBytes, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || EbayResults.Raw(root, "access_token") is not { } value
            || !root.TryGetProperty("expires_in", out var expiresIn) || expiresIn.ValueKind != JsonValueKind.Number || !expiresIn.TryGetInt32(out var seconds) || seconds is < 60 or > 7 * 86400)
            throw EbayResults.Protocol();
        if (value.Length is 0 or > MaximumTokenBytes || value.Any(character => character is < '!' or > '~')) throw EbayResults.Protocol();
        // Replaced RefreshMargin before expiry (or at half its life for an unusually short token), measured from receipt.
        var lifetime = TimeSpan.FromSeconds(seconds);
        var usable = lifetime > RefreshMargin * 2 ? lifetime - RefreshMargin : lifetime / 2;
        return new CachedToken("", value, received + (long)(usable.TotalSeconds * clock.TimestampFrequency), received);
    }

    private static async Task<string?> OAuthErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await ReadJsonAsync(response, MaximumTokenResponseBytes, cancellationToken);
            return document.RootElement.ValueKind == JsonValueKind.Object && EbayResults.Raw(document.RootElement, "error") is { Length: <= 64 } code
                ? code : null;
        }
        catch (EbayException) { return null; }
    }

    private async Task<EbayException> FailureAsync(HttpResponseMessage response, bool item, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (status == 429) return RateLimited(response);
        if (status >= 500) return Unavailable();
        if (status is >= 300 and < 400) return Redirected();
        if (status == 401) return new("credentials_rejected", "eBay rejected Harness's access token twice. Check the production keyset in Settings → eBay.");
        if (status == 403) return new("access_denied", "eBay refused this keyset access to the Browse API. Check the keyset's production API access on developer.ebay.com.");
        // Browse errors carry an errorId (the Error schema); only that number is used, never eBay's text.
        var errorId = await ErrorIdAsync(response, cancellationToken);
        return errorId switch
        {
            11001 or 11003 => new("not_found", "eBay has no listing with that item_id. Use an item_id from a recent ebay_search result."),
            11004 or 11008 => new("item_unavailable", "That eBay listing is no longer available for purchase (ended, sold or withdrawn)."),
            11006 => new("not_found", "That item number is a listing with variations; use the item_id of one variation from an ebay_search result."),
            12023 => new("request_rejected", "eBay found too many matches to return for this search. Add keywords, a price range or a condition."),
            _ when status == 404 => new("not_found", "eBay has no listing with that item_id. Use an item_id from a recent ebay_search result."),
            { } id => new("request_rejected", $"eBay rejected the request (eBay error {id.ToString(CultureInfo.InvariantCulture)}). Change the query or filters; Harness did not retry it."),
            _ => new("request_rejected", $"eBay rejected the request (HTTP {status.ToString(CultureInfo.InvariantCulture)}). Change the query or filters; Harness did not retry it.")
        };
    }

    private static async Task<int?> ErrorIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await ReadJsonAsync(response, 64 * 1024, cancellationToken);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 && errors[0].ValueKind == JsonValueKind.Object
                && errors[0].TryGetProperty("errorId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number) && number is > 0 and < 1_000_000 ? number : null;
        }
        catch (EbayException) { return null; }
    }

    // The daily call limit (5,000 Browse calls, 1,000 client-credentials tokens) or a burst refusal. Retry-After, when
    // present, sets retry_at; otherwise a minute, so the next calls do not hammer a refusal.
    private EbayException RateLimited(HttpResponseMessage response)
    {
        var now = clock.GetUtcNow();
        var wait = response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero ? delta
            : response.Headers.RetryAfter?.Date is { } date && date > now ? date - now : DefaultRateLimitWait;
        if (wait > TimeSpan.FromDays(2)) wait = TimeSpan.FromDays(2);
        return new("rate_limited", "eBay's call limit for this keyset is used up for now (5,000 searches a day by default). Wait until retry_at; do not repeat the call.", now + wait);
    }
    internal static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromMinutes(1);

    private static EbayException Unavailable() => new("provider_unavailable", "eBay is temporarily unavailable. No listings were obtained; try again later.");
    private static EbayException Redirected() => new("redirect_rejected", "eBay answered with a redirect. Harness did not send the credential elsewhere.");

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, int maximumBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maximumBytes) throw TooLarge();
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))) throw EbayResults.Protocol();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(stream, maximumBytes, TooLarge, leaveOpen: true);
        try { return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken); }
        // InvalidData and InvalidOperation: a body that is not what its Content-Encoding says.
        catch (Exception failure) when (failure is JsonException or InvalidDataException or InvalidOperationException) { throw EbayResults.Protocol(); }
    }

    private static EbayException TooLarge() => new("response_too_large", "eBay's response exceeded Harness's size limit. No listings were obtained.");

    // The cache key is a hash of the keyset, so a replaced keyset never reuses the old one's token.
    private static string KeyOf(EbayCredentials credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.ClientId + "\n" + credentials.ClientSecret)));

    public void Dispose() { if (ownsClient) client.Dispose(); }

    // Timestamps are monotonic (TimeProvider.GetTimestamp), so a wall-clock step neither extends nor shortens a token.
    private sealed record CachedToken(string Key, string Value, long RefreshAt, long ReceivedAt)
    {
        public override string ToString() => "CachedToken [redacted]";
    }
}

/// <summary>The marketplaces the Buy APIs serve (Buy API Support by Marketplace) and each one's listing currency.</summary>
internal static class EbayMarketplaces
{
    internal const string Default = "EBAY_US";
    internal static readonly IReadOnlyDictionary<string, string> Currencies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["EBAY_US"] = "USD",
        ["EBAY_AT"] = "EUR",
        ["EBAY_AU"] = "AUD",
        ["EBAY_BE"] = "EUR",
        ["EBAY_CA"] = "CAD",
        ["EBAY_CH"] = "CHF",
        ["EBAY_DE"] = "EUR",
        ["EBAY_ES"] = "EUR",
        ["EBAY_FR"] = "EUR",
        ["EBAY_GB"] = "GBP",
        ["EBAY_HK"] = "HKD",
        ["EBAY_IE"] = "EUR",
        ["EBAY_IT"] = "EUR",
        ["EBAY_NL"] = "EUR",
        ["EBAY_PL"] = "PLN",
        ["EBAY_SG"] = "SGD"
    };
    internal static readonly string[] All = [.. Currencies.Keys];
    internal static string Currency(string marketplace) => Currencies[marketplace];
}
