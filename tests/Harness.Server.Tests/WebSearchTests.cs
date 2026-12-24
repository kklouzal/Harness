using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WebSearchTests
{
    [Fact]
    public void MinimalRequestPreservesTheQueryAndHasBoundedDefaults()
    {
        const string query = "site:learn.microsoft.com \"Task<T>\" -legacy";
        Assert.True(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new { query }), out var args, out var error));
        Assert.Null(error); Assert.Equal(query, args!.Query); Assert.Equal(5, args.Count);
        Assert.Equal(0, args.Page); Assert.True(args.Spellcheck); Assert.False(args.Refresh);
        Assert.Null(args.Freshness); Assert.Null(args.Country); Assert.Null(args.Language);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"query\":\"\"}")]
    [InlineData("{\"query\":\" \"}")]
    [InlineData("{\"query\":\"x\",\"query\":\"y\"}")]
    [InlineData("{\"query\":\"x\",\"api_key\":\"DO_NOT_ECHO\"}")]
    [InlineData("{\"query\":\"x\",\"count\":11}")]
    [InlineData("{\"query\":\"x\",\"count\":0}")]
    [InlineData("{\"query\":\"x\",\"page\":10}")]
    [InlineData("{\"query\":\"x\",\"spellcheck\":1}")]
    [InlineData("{\"query\":\"x\",\"refresh\":null}")]
    [InlineData("{\"query\":\"\\u0000\"}")]
    [InlineData("{\"query\":\"\\uD800\"}")]
    [InlineData("{\"query\":\"x\",\"freshness\":\"2026-02-29to2026-03-01\"}")]
    [InlineData("{\"query\":\"x\",\"freshness\":\"2026-04-01to2026-03-01\"}")]
    [InlineData("{\"query\":\"x\",\"country\":\"ZZ\"}")]
    public void InvalidCallsFailLocallyWithoutEchoingUnknownFields(string json)
    {
        Assert.False(WebSearchTool.TryParseArguments(json, out var args, out var error));
        Assert.Null(args); Assert.NotNull(error); Assert.Contains("No search request was sent", error);
        Assert.DoesNotContain("DO_NOT_ECHO", error); Assert.True(TextBounds.IsPersistable(error));
    }

    [Theory]
    [InlineData("{\"query\":\"x\",\"num_results\":3}", "does not accept 'num_results'")]
    [InlineData("{\"query\":\"x\",\"site\":\"learn.microsoft.com\"}", "does not accept 'site'")]
    [InlineData("{\"query\":\"x\",\"BSAkey-91f2\":true}", "does not accept an unrecognized field")]
    [InlineData("{\"query\":\"x\",\"has space\":1}", "does not accept an unrecognized field")]
    [InlineData("{\"query\":\"x\",\"query\":\"y\"}", "repeat 'query'")]
    public void FieldErrorsNameParameterLikeKeysAndListAcceptedFields(string json, string expected)
    {
        Assert.False(WebSearchTool.TryParseArguments(json, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.DoesNotContain("BSAkey", error, StringComparison.Ordinal);
        Assert.DoesNotContain("learn.microsoft.com", error, StringComparison.Ordinal);
        if (!expected.StartsWith("repeat", StringComparison.Ordinal))
            Assert.Contains("accepted fields: query, count, freshness, country, language, page, spellcheck, refresh", error, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryLimitsCountUnicodeScalarsAndWhitespaceSeparatedWords()
    {
        var exact = string.Concat(Enumerable.Repeat("😀", 600));
        Assert.True(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new { query = exact }), out _, out _));
        Assert.False(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new { query = exact + "😀" }), out _, out _));
        Assert.True(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new { query = string.Join(' ', Enumerable.Repeat("a", 75)) }), out _, out _));
        Assert.False(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new { query = string.Join(' ', Enumerable.Repeat("a", 76)) }), out _, out _));
    }

    [Theory]
    [InlineData("day", "pd")]
    [InlineData("week", "pw")]
    [InlineData("month", "pm")]
    [InlineData("year", "py")]
    [InlineData("2024-02-29to2024-03-01", "2024-02-29to2024-03-01")]
    public void FreshnessAndPagingHaveOneWireMeaning(string freshness, string expected)
    {
        Assert.True(WebSearchTool.TryParseArguments(JsonSerializer.Serialize(new
        { query = "C# \"std::vector<T>\" & site:example.org", freshness, page = 2, count = 3, country = "gb", language = "EN", spellcheck = false }), out var args, out _));
        var uri = BraveSearchClient.RequestUri(args!, new(true, "strict", "US", "en"));
        var values = uri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));
        Assert.Equal(expected, values["freshness"]); Assert.Equal("2", values["offset"]); Assert.Equal("3", values["count"]);
        Assert.Equal(args!.Query, values["q"]); Assert.Equal("GB", values["country"]); Assert.Equal("en", values["search_lang"]);
        Assert.Equal("strict", values["safesearch"]); Assert.Equal("false", values["spellcheck"]);
        Assert.Equal("web", values["result_filter"]); Assert.Equal("false", values["text_decorations"]); Assert.Equal("true", values["extra_snippets"]);
        Assert.Equal("api.search.brave.com", uri.Host); Assert.Empty(uri.UserInfo);
    }

    [Fact]
    public void ResultsPreserveUsableUrlsDatesCaveatsAndExactSymbols()
    {
        using var json = JsonDocument.Parse("""
            {"type":"search","query":{"original":"q","altered":"corrected q","more_results_available":true,"bad_results":true},
             "web":{"results":[{"title":"Reference &amp; example","url":"https://docs.example.org/a?mode=1#details",
               "description":"Task<T> &lt;value&gt; is supported; verification is still required.",
               "page_age":"2026-09-10","extra_snippets":["Task<T> &lt;value&gt; is supported; verification is still required.","A separate restriction."]},
               {"title":"Duplicate","url":"https://docs.example.org/a?mode=1#details","description":"same URL"},
               {"title":"Another page on same domain","url":"https://docs.example.org/b","description":"Additional details."}]}}
            """);
        var at = DateTimeOffset.Parse("2026-09-13T12:00:00Z");
        var result = BraveSearchResults.Parse(json.RootElement, new("q"), new(true, "moderate", "US", "en"), at, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Results.Length); Assert.Equal(at, result.SearchedAt); Assert.True(result.HasMore);
        Assert.Equal(1, result.NextPage); Assert.Equal("corrected q", result.AlteredQuery);
        Assert.Equal("https://docs.example.org/a?mode=1#details", result.Results[0].Url);
        Assert.Contains("Task<T> <value>", result.Results[0].Snippets[0]); Assert.Equal(2, result.Results[0].Snippets.Length);
        Assert.Equal("2026-09-10", result.Results[0].PageDate); Assert.Null(result.Results[1].PageDate);
        Assert.Contains("source claims", result.Notice);
        Assert.Equal(["Brave reported low-quality matches; consider refining the query.", "Brave returned only 2 distinct results here, not 5."], result.Warnings);
    }

    [Fact]
    public void AShortExcerptAndTooFewResultsAreToldApart()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "search",
            query = new { original = "q" },
            web = new
            {
                results = new object[]
                {
                    new { title = "Long", url = "https://example.org/long", description = new string('x', 900) },
                    // More passages than the three shown is the documented bound, not a cut excerpt.
                    new { title = "Short", url = "https://example.org/short", description = "One.", extra_snippets = new[] { "Two.", "Three.", "Four." } },
                    new { title = "Beyond count", url = "https://example.org/beyond", description = "Not asked for." }
                }
            }
        }));
        JsonElement Search(int count) => JsonDocument.Parse(BraveSearchResults.Serialize(BraveSearchResults.Parse(json.RootElement, new("q", Count: count),
            new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken))).RootElement;

        var full = Search(2);
        var rows = full.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.True(rows[0].GetProperty("snippet_truncated").GetBoolean());
        Assert.False(rows[1].TryGetProperty("snippet_truncated", out _));
        Assert.Empty(full.GetProperty("warnings").EnumerateArray());
        Assert.False(full.TryGetProperty("truncated", out _));
        Assert.Equal(["Brave returned only 3 distinct results here, not 4."], Search(4).GetProperty("warnings").EnumerateArray().Select(item => item.GetString()));
    }

    [Theory]
    [InlineData("{\"type\":\"search\",\"query\":{\"original\":\"q\"}}")]
    [InlineData("{\"type\":\"search\",\"query\":{\"original\":\"q\"},\"web\":null}")]
    [InlineData("{\"type\":\"search\",\"query\":{\"original\":\"q\"},\"web\":{\"results\":[]}}")]
    public void ValidAbsentOrEmptyWebResultsAreNotFailures(string body)
    {
        using var json = JsonDocument.Parse(body);
        var result = BraveSearchResults.Parse(json.RootElement, new("q"), new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.Empty(result.Results); Assert.Null(result.HasMore); Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":\"search\"}")]
    [InlineData("{\"type\":\"error\",\"query\":{\"original\":\"q\"}}")]
    [InlineData("{\"type\":\"search\",\"query\":{\"original\":\"q\"},\"web\":{}}")]
    [InlineData("{\"type\":\"search\",\"query\":{\"original\":\"q\"},\"web\":{\"results\":[{\"title\":\"bad\",\"url\":\"javascript:PRIVATE\"}]}}")]
    public void BrokenResponsesCannotBecomeEmptySuccess(string body)
    {
        using var json = JsonDocument.Parse(body);
        var error = Assert.Throws<WebSearchException>(() => BraveSearchResults.Parse(json.RootElement, new("q"), new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken));
        Assert.Equal("invalid_response", error.Code); Assert.DoesNotContain("PRIVATE", error.ToolResult());
    }

    [Fact]
    public void MaximumResultsFitTheSerializedByteBudgetWithoutBrokenUrlsOrUnicode()
    {
        var rows = Enumerable.Range(0, 20).Select(i => new
        {
            title = new string('文', 400),
            url = "https://example.org/" + i + "?query=" + new string('a', 1600),
            description = string.Concat(Enumerable.Repeat("😀漢字", 600)),
            extra_snippets = new[] { new string('中', 1500), new string('文', 1500), "Further limitation." }
        }).ToArray();
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "search", query = new { original = "q", more_results_available = true }, web = new { results = rows } }));
        var result = BraveSearchResults.Parse(json.RootElement, new("q", Count: 10, Page: 9), new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var output = BraveSearchResults.Serialize(result);
        Assert.InRange(Encoding.UTF8.GetByteCount(output), 1, WebSearchTool.MaximumResultBytes);
        Assert.Null(result.NextPage); Assert.NotEmpty(result.Results);
        Assert.All(result.Results, row => Assert.True(row.SnippetTruncated));
        foreach (var row in result.Results)
        {
            Assert.True(BraveSearchResults.ValidUrl(row.Url)); Assert.EndsWith(new string('a', 1600), row.Url);
            Assert.All(row.Snippets, snippet => Assert.True(TextBounds.IsPersistable(snippet)));
            Assert.True(row.Snippets.Sum(snippet => snippet.EnumerateRunes().Count()) <= 1200);
        }
    }

    [Fact]
    public void PresentationCleanupPreservesUnpairedGenericTypeNamesAndDecodesOnlyOnce()
    {
        var value = BraveSearchResults.Text("Task<B> Func<EM> Task<T> <b>bold</b> &amp;lt;value&amp;gt;", 800, out var cut);
        Assert.False(cut);
        Assert.Contains("Task<B> Func<EM> Task<T>", value);
        Assert.Equal("Task<B> Func<EM> Task<T>", BraveSearchResults.Text("Task<B> Func<EM> Task<T>", 800, out _));
        Assert.Contains("bold", value);
        Assert.Contains("&lt;value&gt;", value);
        Assert.Equal("bold text", BraveSearchResults.Text("<strong>bold</strong><br/>text", 800, out _));
    }

    [Fact]
    public void RateWindowsUseTheExhaustedWindowRatherThanTheShortestHeader()
    {
        var now = DateTimeOffset.UtcNow;
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "1, 15000");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0, 0");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "1, 1419704");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Policy", "1;w=1, 15000;w=2592000");
        Assert.Equal(TimeSpan.FromSeconds(1419704), BraveSearchClient.Rates(response, now).BlockedFor);
        using var unlimited = new HttpResponseMessage(HttpStatusCode.OK);
        unlimited.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "10, 0");
        unlimited.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "5, 0");
        unlimited.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "1, 2592000");
        unlimited.Headers.TryAddWithoutValidation("X-RateLimit-Policy", "10;w=1, 0;w=2592000");
        Assert.Null(BraveSearchClient.Rates(unlimited, now).BlockedFor);
        Assert.Equal(.1, BraveSearchClient.Rates(unlimited, now).MinimumIntervalSeconds);
    }
}
