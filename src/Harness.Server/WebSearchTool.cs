using System.Globalization;
using System.Text;
using System.Text.Json;

// One concrete search service, not a model/provider plugin. Descriptions stay
// compact; validation owns the real limits. Errors name a rejected key only when it is
// a short snake_case parameter name, never arbitrary JSON text or values.
internal static class WebSearchTool
{
    internal const string Name = "web_search";
    internal const int MaximumArgumentsBytes = 8192;
    internal const int MaximumResultBytes = 16 * 1024;
    internal static readonly string[] Countries =
        "AR AU AT BE BR CA CL DK FI FR DE HK IN ID IT JP KR MY MX NL NZ NO CN PL PT PH RU SA ZA ES SE CH TW TR GB US ALL".Split(' ');
    internal static readonly string[] Languages =
        "ar eu bn bg ca zh-hans zh-hant hr cs da nl en en-gb et fi fr gl de gu he hi hu is it jp kn ko lv lt ms ml mr nb pl pt-br pt-pt pa ro ru sr sk sl es sv ta te th tr uk vi".Split(' ');
    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Search the public web for current facts, documentation, error explanations and sources. Call it " +
        "whenever an answer depends on recent or changing information (news, weather, scores, prices, " +
        "release dates); do not answer those from memory or an earlier reply. Returns links and excerpts, " +
        "not full pages; read important pages with web_fetch (playwright_page if interactive). Use targeted " +
        "queries, quotes and site: filters. Keep secrets/private records out of queries.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", minLength = 1, maxLength = 600, description = "Search text; at most 75 whitespace-separated words. Preserve exact identifiers/operators." },
                count = new { type = "integer", minimum = 1, maximum = 10, description = "Results per page; default 5. Keep unchanged while paging." },
                freshness = new { type = "string", description = "day, week, month, year, or YYYY-MM-DDtoYYYY-MM-DD; omit for unrestricted dates." },
                country = new { type = "string", description = "Supported Brave country code (e.g. US, GB, ALL); defaults to owner setting." },
                language = new { type = "string", description = "Supported Brave search language (e.g. en, de, zh-hans); defaults to owner setting." },
                page = new { type = "integer", minimum = 0, maximum = 9, description = "Zero-based result page, not individual-result offset. Default 0; pages may overlap." },
                spellcheck = new { type = "boolean", description = "Default true; false preserves unusual exact identifiers from spelling correction." },
                refresh = new { type = "boolean", description = "Default false. True deliberately bypasses local cache; upstream freshness is best effort." }
            },
            required = new[] { "query" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal sealed record Arguments(string Query, int Count = 5, string? Freshness = null,
        string? Country = null, string? Language = null, int Page = 0, bool Spellcheck = true, bool Refresh = false);

    internal static bool TryParseArguments(string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        error = null;
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > MaximumArgumentsBytes)
                throw Invalid("arguments exceed 8 KiB");
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("arguments must be a JSON object");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!Fields.Contains(property.Name, StringComparer.Ordinal))
                    throw Invalid($"does not accept {DescribeField(property.Name)}; accepted fields: {string.Join(", ", Fields)}. " +
                                  "Put site:, quotes and exclusions inside query");
                if (!seen.Add(property.Name))
                    throw Invalid($"arguments repeat '{property.Name}'; send each field once");
            }
            var query = String(root, "query", required: true)!.Trim();
            if (!TextBounds.IsPersistable(query) || query.Length == 0 || query.EnumerateRunes().Count() > 600
                || query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 75)
                throw Invalid("query must contain 1–600 Unicode characters and at most 75 words, with no NUL or malformed Unicode");
            var freshness = String(root, "freshness");
            if (freshness is not null && !ValidFreshness(freshness))
                throw Invalid("freshness must be day, week, month, year, or a valid ordered YYYY-MM-DDtoYYYY-MM-DD range");
            var country = String(root, "country")?.ToUpperInvariant();
            var language = String(root, "language")?.ToLowerInvariant();
            if (country is not null && !Countries.Contains(country, StringComparer.Ordinal))
                throw Invalid("country is unsupported; use a supported Brave country code such as US, GB or ALL");
            if (language is not null && !Languages.Contains(language, StringComparer.Ordinal))
                throw Invalid("language is unsupported; use a supported Brave search-language code such as en, de or zh-hans");
            arguments = new(query, Integer(root, "count", 5, 1, 10), freshness, country, language,
                Integer(root, "page", 0, 0, 9), Boolean(root, "spellcheck", true), Boolean(root, "refresh", false));
            return true;
        }
        catch (WebSearchException failure) { error = failure.Message; return false; }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or ArgumentException)
        { error = "web_search arguments must be valid JSON with valid Unicode. No search request was sent."; return false; }
    }

    private static readonly string[] Fields =
        ["query", "count", "freshness", "country", "language", "page", "spellcheck", "refresh"];

    // Only lowercase snake_case parameter-like names (num_results, limit) are repeated
    // back; anything else, including token-shaped keys, is described generically.
    private static string DescribeField(string name) =>
        name.Length is > 0 and <= 32 && char.IsAsciiLetterLower(name[0])
        && name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_')
            ? $"'{name}'"
            : "an unrecognized field";

    internal static WebSearchException Invalid(string detail) => new("invalid_arguments", $"web_search {detail}. No search request was sent.");
    internal static bool ValidFreshness(string value)
    {
        if (value is "day" or "week" or "month" or "year") return true;
        return value.Length == 22 && value.AsSpan(10, 2).SequenceEqual("to")
            && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && DateOnly.TryParseExact(value[12..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && start <= end;
    }
    internal static string? WireFreshness(string? value) => value switch
    { "day" => "pd", "week" => "pw", "month" => "pm", "year" => "py", _ => value };
    private static string? String(JsonElement root, string key, bool required = false)
    {
        if (!root.TryGetProperty(key, out var value)) return required ? throw Invalid($"requires {key}") : null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid($"{key} must be a string, not null");
        var text = value.GetString()!;
        if (!TextBounds.IsPersistable(text)) throw Invalid($"{key} must contain valid Unicode without NUL");
        return text;
    }
    private static int Integer(JsonElement root, string key, int fallback, int min, int max)
    {
        if (!root.TryGetProperty(key, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < min || number > max)
            throw Invalid($"{key} must be an integer from {min} to {max}");
        return number;
    }
    private static bool Boolean(JsonElement root, string key, bool fallback)
    {
        if (!root.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid($"{key} must be a boolean");
    }
}

// Messages are fixed or derived solely from validated limits/times, never raw
// response bodies, query URLs, transport exception messages, or credentials.
internal sealed class WebSearchException(string code, string message, DateTimeOffset? retryAt = null,
    Exception? persistenceFailure = null) : Exception(message, persistenceFailure)
{
    internal string Code { get; } = code;
    internal DateTimeOffset? RetryAt { get; } = retryAt;
    internal string ToolResult() => JsonSerializer.Serialize(new
    { status = "failed", code = Code, error = Message, retry_at = RetryAt }, BraveSearchResults.Json);

    // I/O causes remain available to the owning debugger/diagnostic path, but
    // ordinary exception logging must not interpolate protected file/foreign text.
    public override string ToString() => GetType().FullName + ": " + Message
        + (StackTrace is { Length: > 0 } stack ? Environment.NewLine + stack : string.Empty);
}
