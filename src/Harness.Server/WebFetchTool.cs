using System.Text;
using System.Text.Json;

// One public-page reader executed by Core. Validation owns the limits; transport and
// destination checks live in WebFetchService and WebFetchAddressPolicy. Errors name a
// rejected key only when it is a short snake_case parameter name, never echo values.
internal static class WebFetchTool
{
    internal const string Name = "web_fetch";
    internal const int MaximumArgumentsBytes = 8192;
    internal const int MaximumUrlLength = 2048;

    internal static readonly HarnessToolDefinition ToolDefinition = new(Name,
        "Read a web page or document at a URL: articles, documentation, READMEs, API specs, changelogs or a " +
        "web_search result. Whenever the user gives a link to read, check, summarize or ask about, call it " +
        "first, not web_search or the browser, and do not answer from memory. HTML returns as markdown; text, " +
        "markdown and JSON as text, in pages of about 32 KiB (continue with start=next_start). Not for " +
        "interactive pages or logins (use playwright_page), binaries/PDFs/images (use exec with curl -o into " +
        "the workspace) or finding pages (use web_search). Private and local network addresses are refused.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                url = new { type = "string", minLength = 1, maxLength = MaximumUrlLength, description = "Absolute http(s) URL without user:password; the #fragment is not sent." },
                start = new { type = "integer", minimum = 0, description = "Character offset; pass a previous result's next_start. Default 0." },
                refresh = new { type = "boolean", description = "Default false. True bypasses the 15-minute page cache and fetches again." }
            },
            required = new[] { "url" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal sealed record Arguments(Uri Url, int Start = 0, bool Refresh = false);

    private static readonly string[] Fields = ["url", "start", "refresh"];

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
                    throw Invalid($"does not accept {DescribeField(property.Name)}; accepted fields: {string.Join(", ", Fields)}");
                if (!seen.Add(property.Name))
                    throw Invalid($"arguments repeat '{property.Name}'; send each field once");
            }
            if (!root.TryGetProperty("url", out var urlValue)) throw Invalid("requires url");
            if (urlValue.ValueKind != JsonValueKind.String) throw Invalid("url must be a string");
            var text = urlValue.GetString()!;
            if (!TryParseUrl(text, out var url, out var reason)) throw Invalid(reason!);
            var start = 0;
            if (root.TryGetProperty("start", out var startValue)
                && (startValue.ValueKind != JsonValueKind.Number || !startValue.TryGetInt32(out start) || start < 0))
                throw Invalid("start must be a non-negative integer offset from a previous next_start");
            var refresh = false;
            if (root.TryGetProperty("refresh", out var refreshValue))
            {
                if (refreshValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Invalid("refresh must be a boolean");
                refresh = refreshValue.GetBoolean();
            }
            arguments = new(url!, start, refresh);
            return true;
        }
        catch (WebFetchException failure) { error = failure.Message; return false; }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or ArgumentException)
        { error = "web_fetch arguments must be valid JSON with valid Unicode. No request was sent."; return false; }
    }

    // Shared by the argument parser and every redirect hop. Scheme, credentials and
    // length are checked here; the destination address is checked at connect time.
    internal static bool TryParseUrl(string text, out Uri? url, out string? reason)
    {
        url = null;
        reason = null;
        if (!TextBounds.IsPersistable(text) || text.Length == 0 || text.Length > MaximumUrlLength)
            reason = $"url must contain 1–{MaximumUrlLength} characters of valid Unicode without NUL";
        else if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed)
                 || parsed.Scheme is not ("http" or "https"))
            reason = "url must be an absolute http or https URL; other schemes (file, ftp, data, ...) are refused";
        else if (parsed.UserInfo.Length > 0)
            reason = "url must not contain user:password credentials";
        else if (parsed.IdnHost.Length == 0)
            reason = "url must name a host";
        else if (parsed.AbsoluteUri.Length > MaximumUrlLength)
            reason = $"url exceeds {MaximumUrlLength} characters after normalization";
        else
            url = parsed;
        return url is not null;
    }

    private static string DescribeField(string name) =>
        name.Length is > 0 and <= 32 && char.IsAsciiLetterLower(name[0])
        && name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_')
            ? $"'{name}'"
            : "an unrecognized field";

    private static WebFetchException Invalid(string detail) =>
        new("invalid_arguments", $"web_fetch {detail}. No request was sent.");
}

// Messages are fixed or built from validated values (status codes, media types,
// limits); never from response bodies, transport exception text or headers.
internal sealed class WebFetchException(string code, string message, int? httpStatus = null) : Exception(message)
{
    internal string Code { get; } = code;
    internal int? HttpStatus { get; } = httpStatus;

    internal string ToolResult() => ModelInputJson.SerializeWithoutNulls(new
    { status = "failed", code = Code, http_status = HttpStatus, error = Message });
}
