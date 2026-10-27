using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Connection states reported for an MCP server (docs/mcp.md#connections).</summary>
internal static class McpStatus
{
    /// <summary>The API's status (docs/api.md): failures, retrying or paused, are <c>failed</c>; null until first contact.</summary>
    internal static string? Wire(string status) => status switch
    {
        Connected => "connected",
        Connecting => "connecting",
        Error or Failed => "failed",
        NeedsAuth => "sign_in_required",
        _ => null
    };

    internal const string Unknown = "unknown";
    internal const string Connecting = "connecting";
    internal const string Connected = "connected";
    // The last attempt failed; the next use retries after its backoff.
    internal const string Error = "error";
    // Five failures within ten minutes: no attempts until the owner reconnects.
    internal const string Failed = "failed";
    internal const string NeedsAuth = "needs_auth";
}

internal static class McpAuthKinds
{
    internal const string None = "none";
    internal const string Headers = "headers";
    internal const string Bearer = "bearer";
    internal const string OAuth = "oauth";
    internal static readonly string[] All = [None, Headers, Bearer, OAuth];
}

internal static class McpTransports
{
    internal const string Auto = "auto";
    internal const string StreamableHttp = "streamable_http";
    internal const string Sse = "sse";
    internal static readonly string[] All = [Auto, StreamableHttp, Sse];
}

/// <summary>A server's connection-relevant configuration; <see cref="Revision"/> identifies it.</summary>
internal sealed record McpServerConfig(Guid Id, Guid OwnerUserId, string Name, Uri Url, string Transport, string AuthKind,
    bool AllowPrivateNetwork, bool TrustAnnotations, bool DefaultEnabled, int ConnectTimeoutSeconds, int CallTimeoutSeconds,
    int ResultModelBytes, string? ProtocolEra, long Revision);

internal sealed record McpCredentialSummary(bool Configured, IReadOnlyList<string> HeaderNames, bool HasToken);

internal sealed record McpServerRow(McpServerConfig Config, JsonElement? ServerInfo, string? Instructions, string LastStatus,
    string? LastError, DateTime? LastCheckedAt, DateTime CreatedAt, DateTime UpdatedAt, McpCredentialSummary Credential,
    int ToolCount, int PendingCount, int DefaultEnabledToolCount, bool OfferPrompts, McpServerFeatures? Capabilities,
    int PromptCount, McpResourceCounts? ResourceCounts);

/// <summary>What a server advertised in its capabilities at the last connection (docs/mcp.md#prompts, #resources).</summary>
internal sealed record McpServerFeatures(bool Prompts, bool Resources, bool Completions)
{
    internal static readonly McpServerFeatures None = new(false, false, false);

    internal string ToJson() => JsonSerializer.Serialize(new { prompts = Prompts, resources = Resources, completions = Completions });

    internal static McpServerFeatures? FromJson(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        bool Flag(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        return new(Flag("prompts"), Flag("resources"), Flag("completions"));
    }
}

/// <summary>Resources and resource templates counted at the last listing; <see cref="Complete"/> is false when listing stopped at its bound.</summary>
internal sealed record McpResourceCounts(int Resources, int Templates, bool Complete);

/// <summary>A write-only credential change: <c>keep</c>, <c>replace</c> (with headers and/or token) or <c>remove</c>.</summary>
internal sealed record McpCredentialInput(string Action, IReadOnlyDictionary<string, string>? Headers, string? Token)
{
    public override string ToString() => $"McpCredentialInput {{ Action = {Action}, Headers = {Headers?.Count ?? 0}, Token = {(Token is null ? "none" : "[redacted]")} }}";
}

internal sealed record McpServerInput(string? Name, string? Url, string? Transport, string? AuthKind, bool? AllowPrivateNetwork,
    bool? TrustAnnotations, bool? DefaultEnabled, int? ConnectTimeoutSeconds, int? CallTimeoutSeconds, int? ResultModelBytes,
    McpCredentialInput? Credential, bool? OfferPrompts = null);

/// <summary>Decrypted static credentials. Never logged, placed in URLs or arguments, or sent to a sandbox.</summary>
internal sealed record McpStaticCredential(IReadOnlyDictionary<string, string> Headers, string? Token)
{
    internal const int MaxHeaders = 32;
    internal const int MaxHeaderNameLength = 128;
    internal const int MaxHeaderValueLength = 8192;
    internal const int MaxTokenLength = 16384;
    internal const int MaxPlaintextBytes = 300_000;

    // Headers the transport owns; credentials cannot replace them.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "content-type", "content-encoding", "accept", "accept-encoding", "connection",
        "transfer-encoding", "upgrade", "te", "trailer", "keep-alive", "proxy-authorization", "proxy-connection",
        "expect", "mcp-session-id", "mcp-protocol-version", "mcp-method", "mcp-name", "last-event-id"
    };

    internal IEnumerable<string> Secrets() => Headers.Values.Concat(Token is null ? [] : [Token]).Where(value => value.Length >= 4);

    /// <summary>Removes every credential value from diagnostic text taken from a foreign failure.</summary>
    internal string Redact(string text)
    {
        foreach (var secret in Secrets().OrderByDescending(value => value.Length))
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return text;
    }

    internal static string? ValidateHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count > MaxHeaders) return $"At most {MaxHeaders} static headers are allowed.";
        foreach (var (name, value) in headers)
        {
            if (name.Length is 0 or > MaxHeaderNameLength || !name.All(IsTokenCharacter))
                return "Header names must be HTTP tokens of 1-128 characters.";
            if (Reserved.Contains(name) || name.StartsWith("mcp-param-", StringComparison.OrdinalIgnoreCase))
                return $"The header '{TextBounds.BoundDiagnostic(name, 80)}' is set by the MCP transport and cannot be configured.";
            if (value.Length is 0 or > MaxHeaderValueLength || !value.All(c => c is >= ' ' and <= '~') || value != value.Trim())
                return $"The value of header '{TextBounds.BoundDiagnostic(name, 80)}' must be 1-{MaxHeaderValueLength} printable ASCII characters without surrounding spaces.";
        }
        return headers.Keys.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)
            ? "Header names must be unique (case-insensitively)." : null;
    }

    internal static bool ValidToken(string? token) =>
        token is { Length: >= 1 and <= MaxTokenLength } && token.All(c => c is >= '!' and <= '~');

    private static bool IsTokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    internal byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(new { headers = Headers, token = Token });

    internal static McpStaticCredential Deserialize(byte[] plaintext)
    {
        using var document = JsonDocument.Parse(plaintext);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in document.RootElement.GetProperty("headers").EnumerateObject())
            headers[header.Name] = header.Value.GetString()!;
        var token = document.RootElement.GetProperty("token");
        return new(headers, token.ValueKind == JsonValueKind.Null ? null : token.GetString());
    }

    public override string ToString() => $"McpStaticCredential {{ Headers = {Headers.Count}, Token = {(Token is null ? "none" : "[redacted]")} }}";
}

/// <summary>One tool definition as the server advertised it, before normalization.</summary>
internal sealed record McpAdvertisedTool(string Name, string? Title, string? Description, JsonElement InputSchema,
    JsonElement? OutputSchema, JsonElement? Annotations)
{
    /// <summary>The definition pinned by hash: key order does not matter, any other change does.</summary>
    internal JsonObject Definition()
    {
        var definition = new JsonObject
        {
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["inputSchema"] = McpCanonicalJson.Canonical(InputSchema),
            ["outputSchema"] = OutputSchema is { } output ? McpCanonicalJson.Canonical(output) : null,
            ["annotations"] = Annotations is { } annotations ? McpCanonicalJson.Canonical(annotations) : null
        };
        return definition;
    }

    internal static McpAdvertisedTool FromDefinition(JsonElement definition) => new(
        definition.GetProperty("name").GetString()!,
        definition.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null,
        definition.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String ? description.GetString() : null,
        definition.GetProperty("inputSchema"),
        definition.TryGetProperty("outputSchema", out var output) && output.ValueKind != JsonValueKind.Null ? output : null,
        definition.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Object ? annotations : null);

    internal bool? ReadOnlyHint => Annotations is { ValueKind: JsonValueKind.Object } annotations
        && annotations.TryGetProperty("readOnlyHint", out var hint) && hint.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? hint.GetBoolean() : null;
}

/// <summary>What Harness advertises for one pinned definition, derived deterministically from it.</summary>
internal sealed record McpAdvertisedDefinition(string HarnessName, string? Title, string Description, JsonElement? InputSchema,
    string? SchemaError, int? TokenEstimate)
{
    internal const int MaxDescriptionCharacters = 10_000;
    internal const int MaxTitleCharacters = 200;

    internal static McpAdvertisedDefinition Derive(string serverName, McpAdvertisedTool tool)
    {
        var harnessName = McpToolNaming.HarnessName(serverName, tool.Name);
        var title = tool.Title is null ? null : Clean(tool.Title, MaxTitleCharacters);
        // Labelled third-party text: the model sees where the description came from.
        var label = $"[MCP server '{serverName}'; third-party description] ";
        var body = Clean(tool.Description ?? title ?? tool.Name, MaxDescriptionCharacters - label.Length);
        var description = label + body;
        var normalized = McpSchemaNormalizer.Normalize(tool.InputSchema);
        int? estimate = normalized.Schema is { } schema
            ? (int)Math.Ceiling(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { name = harnessName, description, parameters = schema })) / 4.0)
            : null;
        return new(harnessName, title is { Length: > 0 } ? title : null, description, normalized.Schema, normalized.Error, estimate);
    }

    // One line for titles, bounded and free of NUL/control characters other than newlines and tabs.
    private static string Clean(string text, int maximum)
    {
        var builder = new StringBuilder(Math.Min(text.Length, maximum));
        foreach (var c in text)
            builder.Append(c is '\n' or '\t' || !char.IsControl(c) ? c : ' ');
        return TextBounds.Ellipsize(TextBounds.Repair(builder.ToString().Trim()), maximum);
    }
}

internal static class McpCanonicalJson
{
    internal static JsonNode? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => new JsonObject(value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => KeyValuePair.Create(property.Name, Canonical(property.Value)))),
        JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(Canonical).ToArray()),
        _ => JsonNode.Parse(value.GetRawText())
    };

    internal static string Sha256(JsonNode definition) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition.ToJsonString())));
}

/// <summary>An actionable MCP failure for the API and /mcp; <see cref="Code"/> is stable.</summary>
internal sealed class McpException(string code, string message, Exception? cause = null, string? field = null)
    : Exception(message, cause)
{
    internal string Code { get; } = code;

    /// <summary>The request field at fault (a dotted path such as <c>credential.token</c>) for a 400 answer.</summary>
    internal string? Field { get; } = field;

    internal static McpException InvalidField(string field, string message, string code = "invalid_request") =>
        new(code, message, field: field);

    internal int HttpStatus => Code switch
    {
        "server_not_found" or "tool_not_found" or "conversation_not_found" => 404,
        "invalid_request" or "invalid_server" or "invalid_credential" or "invalid_selection" => 400,
        "revision_conflict" or "name_conflict" or "no_pending_change" or "pending_changed" or "conversation_busy"
            or "inherited_selection" or "server_off" or "resources_unsupported" or "completions_unsupported" => 409,
        "attachment_limit" => 413,
        "credential_storage_unavailable" => 503,
        "connect_failed" or "server_failed" or "needs_auth" or "protocol_error" or "list_failed" or "request_failed"
            or "server_error" => 502,
        _ => 422
    };

    // Foreign text may follow the message; never interpolate causes into logs.
    public override string ToString() => GetType().FullName + ": [" + Code + "] " + Message
        + (StackTrace is { Length: > 0 } stack ? Environment.NewLine + stack : string.Empty);
}

/// <summary>Bounds of third-party definition text in API views (the pinned copy keeps the full text).</summary>
internal static class McpApiText
{
    internal static string? Title(string? title) => string.IsNullOrEmpty(title) ? null : TextBounds.Ellipsize(TextBounds.Repair(title), 1000);
    internal static string? Description(string? description) =>
        description is null ? null : TextBounds.Ellipsize(TextBounds.Repair(description), McpAdvertisedDefinition.MaxDescriptionCharacters);
}
