using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record ClaudeCodeModel(string Id, string? ResolvedModel, string DisplayName,
    string Description, IReadOnlyList<string>? Efforts, bool Qualified);

internal sealed record ClaudeCodeCatalog(IReadOnlyList<ClaudeCodeModel> Models);

internal static partial class ClaudeCodeProtocol
{
    internal const string ServerName = "harness";
    internal const string ToolPrefix = "mcp__harness__";
    // Harness's own bound on an advertised tool description (MCP definitions are fitted to it,
    // McpAdvertisedDefinition.MaxDescriptionCharacters). The native CLI cuts SDK-server tool
    // descriptions at 4096 characters unless CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH raises it
    // (2.1.358), so the start environment passes this bound.
    internal const int MaxToolDescriptionLength = 10_000;
    internal const int MaxFrameBytes = HarnessProviderLimits.MaxMediaRequestBytes;
    internal static readonly string[] EffortLevels = ["low", "medium", "high", "xhigh", "max"];

    internal static ClaudeCodeCatalog Catalog(JsonElement value)
    {
        if (String(value, "claude_code_version", 100) != ClaudeCodeSettings.NativeVersion
            || !value.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array
            || models.GetArrayLength() is 0 or > 1000)
            throw Failure("invalid native model catalog");
        var result = new List<ClaudeCodeModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models.EnumerateArray())
        {
            var id = String(model, "value", ProviderConfig.MaxModelLength);
            var resolved = OptionalString(model, "resolvedModel", ProviderConfig.MaxModelLength);
            var name = String(model, "displayName", 500);
            var description = String(model, "description", 10_000);
            if (!ids.Add(id)) throw Failure("duplicate native model");
            // Pinned native getModelOptions marks its synthesized unknown-model
            // row with this producer-owned description. Its generic effort flags
            // are not model evidence (real unknown-ID probe in research receipt).
            var qualified = description != "Custom model";
            IReadOnlyList<string>? efforts = null;
            if (model.TryGetProperty("supportsEffort", out var supported))
            {
                if (supported.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Failure("invalid effort support");
                if (supported.GetBoolean())
                {
                    if (!model.TryGetProperty("supportedEffortLevels", out var levels)
                        || levels.ValueKind != JsonValueKind.Array || levels.GetArrayLength() is 0 or > 5)
                        throw Failure("missing native effort choices");
                    var parsed = levels.EnumerateArray().Select(item => ScalarString(item, 100)).ToArray();
                    if (parsed.Distinct(StringComparer.Ordinal).Count() != parsed.Length
                        || parsed.Any(item => !EffortLevels.Contains(item, StringComparer.Ordinal)))
                        throw Failure("invalid native effort choices");
                    if (qualified) efforts = parsed;
                }
            }
            result.Add(new(id, resolved, name, description, efforts, qualified));
        }
        return new(result.AsReadOnly());
    }

    internal static ClaudeCodeModel? Selected(ClaudeCodeCatalog catalog, string model)
    {
        // Exact aliases take precedence over canonical IDs which multiple alias
        // rows (default/opus) can legitimately resolve to.
        var direct = catalog.Models.SingleOrDefault(row => row.Id == model);
        if (direct is not null) return direct;
        var matches = catalog.Models.Where(row => row.ResolvedModel == model).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Any(row => row.Qualified != matches[0].Qualified
            || !Enumerable.SequenceEqual(row.Efforts ?? [], matches[0].Efforts ?? [], StringComparer.Ordinal)))
            throw Failure("ambiguous native model capabilities");
        return matches[0];
    }

    /// <summary>
    /// The largest picture a model gets as it was sent. The native CLI (2.1.358) shrinks a tool's picture with an edge over 2,000
    /// pixels, and the API one over its model's own limits: 4,784 squares of 28 pixels from Claude 4.7 on, 1,568 squares and no
    /// edge over 1,568 pixels for every other model (platform.claude.com/docs/en/build-with-claude/vision, "Resolution and token
    /// cost"). A name without a version gets the smaller limits, which fit every model.
    /// </summary>
    internal static ImagePixelLimits ImagePixels(string model) =>
        ModelVersion().Match(model) is { Success: true } version
        && (int.Parse(version.Groups[1].ValueSpan, CultureInfo.InvariantCulture),
            version.Groups[2].Success ? int.Parse(version.Groups[2].ValueSpan, CultureInfo.InvariantCulture) : 0).CompareTo((4, 7)) >= 0
            ? new(2000, 28, 4784) : new(1568, 28, 1568);

    [GeneratedRegex(@"^claude-[a-z]+-(\d{1,2})(?:-(\d{1,2}))?(?!\d)")]
    private static partial Regex ModelVersion();

    internal static ProviderAuthenticationStatus Authentication(JsonElement value, int exitCode)
    {
        if (!value.TryGetProperty("loggedIn", out var logged) || logged.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || exitCode != (logged.GetBoolean() ? 0 : 1)) throw Failure("invalid native authentication status");
        var method = String(value, "authMethod", 100);
        if (!new[] { "none", "claude.ai", "oauth_token", "api_key", "api_key_helper", "third_party" }.Contains(method, StringComparer.Ordinal)
            || logged.GetBoolean() == (method == "none")) throw Failure("inconsistent native authentication status");
        return new(logged.GetBoolean(), method, OptionalString(value, "email", 1024), OptionalString(value, "subscriptionType", 1024));
    }

    internal static object Image(HarnessImageInput image)
    {
        var value = image.DataUrl;
        if (value.Length > HarnessProviderLimits.MaxMediaInputBytes || !value.StartsWith("data:", StringComparison.Ordinal))
            throw Failure("invalid native image");
        var marker = value.IndexOf(";base64,", StringComparison.Ordinal);
        if (marker < 5) throw Failure("invalid native image encoding");
        var type = value[5..marker];
        if (!new[] { "image/png", "image/jpeg", "image/webp", "image/gif" }.Contains(type, StringComparer.Ordinal))
            throw Failure("unsupported native image format");
        var data = value[(marker + 8)..];
        var padding = data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0;
        if (data.Length == 0 || data.Length % 4 != 0
            || data.AsSpan(0, data.Length - padding).Contains('=')
            || data.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '=')))
            throw Failure("invalid native image data");
        return new { type = "image", data, mimeType = type };
    }

    internal static readonly JsonDocumentOptions FrameOptions = new() { MaxDepth = 64 };

    /// <summary>
    /// Whether a complete native frame is a <c>user</c> frame (the <c>--verbose</c> tool-result echo, tens of MiB for an
    /// image), decided without building and cloning a document. True only when the whole frame is valid JSON under the
    /// same reader rules as the document parse (<see cref="FrameOptions"/>) and its type is the string <c>user</c>, which
    /// is what that parse would conclude. Anything else, a malformed frame included, is false: the caller then parses the
    /// frame as a document, which reports its own failure.
    /// </summary>
    internal static bool IsUserEcho(ReadOnlySpan<byte> frame)
    {
        try
        {
            var reader = new Utf8JsonReader(frame, new JsonReaderOptions { MaxDepth = FrameOptions.MaxDepth });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            var user = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var type = reader.ValueTextEquals("type"u8);
                reader.Read();
                if (!type) { reader.Skip(); continue; }
                // Claude Code writes the type first, so any other frame stops here. A repeated type has
                // to be "user" as well, so the answer cannot depend on which of them a document returns.
                if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("user"u8)) return false;
                user = true;
            }
            return user && reader.TokenType == JsonTokenType.EndObject && !reader.Read();
        }
        catch (JsonException) { return false; }
    }

    private const int MaxRefusalBytes = 64 * 1024;

    /// <summary>Whether a user frame carries Claude Code's own answer to a call it did not run.</summary>
    internal static bool IsRefusal(ReadOnlySpan<byte> frame) => frame.Length <= MaxRefusalBytes && frame.IndexOf("<tool_use_error>"u8) >= 0;

    internal static string String(JsonElement value, string name, int maximum) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item)
            ? ScalarString(item, maximum) : throw Failure("missing native field");

    internal static string? OptionalString(JsonElement value, string name, int maximum) =>
        !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null
            ? null : ScalarString(item, maximum);

    internal static string ScalarString(JsonElement value, int maximum)
    {
        if (!ConfigurationJson.TryReadString(value, out var text)
            || text.Length == 0 || text.Length > maximum || !TextBounds.IsPersistable(text))
            throw Failure("invalid native text");
        return text;
    }

    internal static long Counter(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number
            || !item.TryGetInt64(out var count) || count < 0)
            throw Failure("invalid native usage");
        return count;
    }

    internal static HarnessTurnUsage TurnUsage(JsonElement value)
    {
        var input = Counter(value, "input_tokens");
        var read = Counter(value, "cache_read_input_tokens");
        var write = Counter(value, "cache_creation_input_tokens");
        try
        {
            // Anthropic input_tokens excludes cache reads/writes; Harness's
            // prompt total includes every prompt token, with cache subtotals.
            return new(checked(input + read + write), Counter(value, "output_tokens"), read, write);
        }
        catch (OverflowException) { throw Failure("unrepresentable native token usage"); }
    }

    internal static string? McpRequestIdentity(JsonElement message, string method)
    {
        if (String(message, "jsonrpc", 10) != "2.0") throw Failure("an invalid MCP protocol envelope");
        var notification = method.StartsWith("notifications/", StringComparison.Ordinal);
        if (!message.TryGetProperty("id", out var id))
            return notification ? null : throw Failure("an MCP request without an identity");
        if (notification) throw Failure("an MCP notification with a request identity");
        return McpIdentity(id);
    }

    internal static string McpIdentity(JsonElement id)
    {
        if (ConfigurationJson.TryReadString(id, out var text)
            && text.Length <= HarnessProviderLimits.MaxToolCallIdLength && TextBounds.IsPersistable(text)) return "s:" + text;
        // The pinned MCP Protocol constructor starts _requestMessageId at0;
        // request() emits id=_requestMessageId++ (official bundled SDK source).
        // JSON.stringify emits ordinary integer syntax for those counters. The
        // native Number counter must stay within its unique safe-integer domain;
        // saturation/precision loss is unsupported, never silently normalized.
        // Failed sends can consume IDs, so no emitted-byte-count bound is assumed.
        if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number)
            || number < 0 || number > 9_007_199_254_740_991L)
            throw Failure("an invalid MCP request identity");
        return "n:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static void Append(StringBuilder builder, string content, ref int bytes, int maximum)
    {
        var incoming = Encoding.UTF8.GetByteCount(content);
        if (!TextBounds.IsPersistable(content) || incoming > maximum - bytes)
            throw Failure("native output exceeded its text bound");
        builder.Append(content);
        bytes += incoming;
    }

    internal static ProviderProtocolException Failure(string reason) => new($"Claude returned {reason}.");
}
