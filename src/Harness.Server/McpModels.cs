using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Connection states reported for an MCP server (docs/mcp.md#execution).</summary>
internal static class McpStatus
{
    /// <summary>The API's status (docs/api.md): failures, retrying or paused, are <c>failed</c>; null until first contact.</summary>
    internal static string? Wire(string status) => status switch
    {
        Connected => "connected",
        Connecting => "connecting",
        Error or Failed => "failed",
        NeedsAuth => "sign_in_required",
        Disabled => "disabled",
        _ => null
    };

    internal const string Unknown = "unknown";
    internal const string Connecting = "connecting";
    internal const string Connected = "connected";
    // The last attempt failed; the next use retries after its backoff.
    internal const string Error = "error";
    // Five failures within ten minutes: no attempts until the session is reconnected.
    internal const string Failed = "failed";
    internal const string NeedsAuth = "needs_auth";
    // Off or removed by an Administrator, for every owner. Never persisted: it comes from the configuration.
    internal const string Disabled = "disabled";
}

internal static class McpAuthKinds
{
    internal const string None = "none";
    internal const string Headers = "headers";
    internal const string Bearer = "bearer";
    internal const string OAuth = "oauth";
    internal static readonly string[] All = [None, Headers, Bearer, OAuth];
}

/// <summary>Whose credential a server's connections carry (docs/mcp.md#per-account-credentials).</summary>
internal static class McpCredentialModes
{
    /// <summary>One credential, entered by an Administrator, for every account.</summary>
    internal const string Shared = "shared";
    /// <summary>Each account enters its own; nobody's is ever used for another account.</summary>
    internal const string PerAccount = "per_account";
    internal static readonly string[] All = [Shared, PerAccount];
}

internal static class McpTransports
{
    internal const string Auto = "auto";
    internal const string StreamableHttp = "streamable_http";
    internal const string Sse = "sse";
    internal static readonly string[] All = [Auto, StreamableHttp, Sse];
}

/// <summary>
/// A shared server's connection-relevant configuration; <see cref="Revision"/> and <see cref="CredentialGeneration"/>
/// identify it. It is instance configuration with no owner: whose session uses it is the caller's argument.
/// </summary>
internal sealed record McpServerConfig(Guid Id, string Name, Uri Url, string Transport, string AuthKind,
    bool AllowPrivateNetwork, bool TrustAnnotations, bool DefaultEnabled, int ConnectTimeoutSeconds, int CallTimeoutSeconds,
    int ResultModelBytes, string? ProtocolEra, long Revision, long CredentialGeneration = 1, bool Enabled = true,
    bool PerAccount = false);

/// <param name="Configured">A static credential is stored, or for <c>oauth</c> a pre-registered client.</param>
/// <param name="HasToken">A bearer token is stored, or for <c>oauth</c> OAuth tokens (signed in).</param>
internal sealed record McpCredentialSummary(bool Configured, IReadOnlyList<string> HeaderNames, bool HasToken,
    string? OAuthIssuer = null, string? OAuthScope = null, DateTime? OAuthExpiresAt = null);

internal sealed record McpServerRow(McpServerConfig Config, JsonElement? ServerInfo, string? Instructions, string LastStatus,
    string? LastError, DateTime? LastCheckedAt, DateTime CreatedAt, DateTime UpdatedAt, McpCredentialSummary Credential,
    int ToolCount, int PendingCount, int DefaultEnabledToolCount, bool OfferPrompts, McpServerFeatures? Capabilities,
    int PromptCount, McpResourceCounts? ResourceCounts, bool Retired = false, int AccountCredentialCount = 0);

/// <summary>
/// An account's own credential for a per-account server, as that account's views show it: presence, header names
/// and, for OAuth, the issuer, granted scope and expiry. Never a value.
/// </summary>
/// <param name="Listing">What the account's own session listed, by hash; null until it has listed.</param>
/// <param name="ListedAt">When that listing was recorded.</param>
internal sealed record McpAccountCredentialSummary(Guid ServerId, string Kind, IReadOnlyList<string> HeaderNames, bool HasToken,
    string? OAuthIssuer, string? OAuthScope, DateTime? OAuthExpiresAt, DateTime UpdatedAt, McpAccountListing? Listing = null,
    DateTime? ListedAt = null);

/// <summary>
/// What one account's own session of a per-account server listed, as hashes (docs/mcp.md#per-account-credentials): a tool's
/// pinned-definition hash, a prompt's hash and the hash of the server's instructions. The registry's listing is one
/// Administrator's; an account is offered only what its own listing has with exactly the registry's definition.
/// </summary>
internal sealed record McpAccountListing(IReadOnlyDictionary<string, string> Tools, IReadOnlyDictionary<string, string> Prompts, string? Instructions)
{
    internal static string Hash(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>A prompt as the registry stores it (bounded title, description and arguments).</summary>
    internal static string PromptHash(string? title, string? description, IReadOnlyList<McpPromptArgument> arguments) =>
        Hash(JsonSerializer.Serialize(new[] { title, description, McpPromptDefinitions.WriteArguments(arguments) }));

    /// <summary>The server's instructions as the registry stores them; null when it gives none.</summary>
    internal static string? InstructionsHash(string? instructions) => McpStore.BoundInstructions(instructions) is { } bounded ? Hash(bounded) : null;

    internal static McpAccountListing Of(string serverName, IReadOnlyList<McpAdvertisedTool> tools, IReadOnlyList<McpAdvertisedPrompt> prompts, string? instructions) => new(
        tools.Where(tool => tool.Persistable()).Take(McpStore.MaxToolsPerServer).GroupBy(tool => tool.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => McpCanonicalJson.Sha256(group.First().Definition()), StringComparer.Ordinal),
        prompts.Take(McpStore.MaxPromptsPerServer).GroupBy(prompt => prompt.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group =>
        {
            var prepared = McpPromptDefinitions.Prepare(serverName, group.First());
            return PromptHash(prepared.Title, prepared.Description, prepared.Arguments);
        }, StringComparer.Ordinal),
        InstructionsHash(instructions));

    internal string Serialize() => JsonSerializer.Serialize(new { tools = Tools, prompts = Prompts, instructions = Instructions });

    internal static McpAccountListing? Parse(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        static Dictionary<string, string> Map(JsonElement root, string name) =>
            root.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object
                ? map.EnumerateObject().Where(item => item.Value.ValueKind == JsonValueKind.String)
                    .ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        var root = document.RootElement;
        return new(Map(root, "tools"), Map(root, "prompts"),
            root.TryGetProperty("instructions", out var instructions) && instructions.ValueKind == JsonValueKind.String ? instructions.GetString() : null);
    }
}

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

/// <summary>
/// A write-only credential change: <c>keep</c>, <c>replace</c> (with headers and/or token, or for
/// <c>oauth</c> a pre-registered client id and optional secret) or <c>remove</c>.
/// </summary>
internal sealed record McpCredentialInput(string Action, IReadOnlyDictionary<string, string>? Headers, string? Token,
    string? ClientId = null, string? ClientSecret = null)
{
    public override string ToString() => $"McpCredentialInput {{ Action = {Action}, Headers = {Headers?.Count ?? 0}, Token = {(Token is null ? "none" : "[redacted]")}, Client = {(ClientId is null ? "none" : "[redacted]")} }}";
}

internal sealed record McpServerInput(string? Name, string? Url, string? Transport, string? AuthKind, bool? AllowPrivateNetwork,
    bool? TrustAnnotations, bool? DefaultEnabled, int? ConnectTimeoutSeconds, int? CallTimeoutSeconds, int? ResultModelBytes,
    McpCredentialInput? Credential, bool? OfferPrompts = null, bool? Enabled = null, string? CredentialMode = null)
{
    private static readonly McpServerInput Nothing = new(null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>An edit that only switches the server off or on, so what it has in flight may end as it would have.</summary>
    internal bool OnlySwitches => Enabled is not null && Credential is null or { Action: "keep" }
        && this with { Enabled = null, Credential = null } == Nothing;
}

/// <summary>Decrypted static credentials. Never logged, placed in URLs or arguments, or sent to a sandbox.</summary>
internal sealed record McpStaticCredential(IReadOnlyDictionary<string, string> Headers, string? Token)
{
    internal const int MaxTokenLength = 16384;
    internal const int MaxPlaintextBytes = 300_000;

    // Headers the MCP transport owns beyond every transport's own (CredentialHeaders).
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "mcp-session-id", "mcp-protocol-version", "mcp-method", "mcp-name", "last-event-id"
    };

    internal IEnumerable<string> Secrets() => Headers.Values.Concat(Token is null ? [] : [Token]).Where(value => value.Length >= 4);

    internal static string? ValidateHeaders(IReadOnlyDictionary<string, string> headers) => CredentialHeaders.Validate(headers, "MCP",
        name => Reserved.Contains(name) || name.StartsWith("mcp-param-", StringComparison.OrdinalIgnoreCase));

    internal static bool ValidToken(string? token) => McpText.IsVisibleAscii(token, MaxTokenLength);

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

/// <summary>An OAuth client an Administrator registered for one server (write-only).</summary>
internal sealed record McpOAuthClient(string ClientId, string? ClientSecret)
{
    internal const int MaxClientIdLength = 512;
    internal const int MaxClientSecretLength = 4096;

    internal static bool ValidClientId(string? value) => McpText.IsVisibleAscii(value, MaxClientIdLength);
    internal static bool ValidClientSecret(string? value) => McpText.IsVisibleAscii(value, MaxClientSecretLength);

    public override string ToString() => "McpOAuthClient [redacted]";
}

/// <summary>
/// OAuth tokens with the client registration they were issued to (the SDK's token container): a
/// refresh after a restart needs the same client, and the authorization server binds both.
/// </summary>
internal sealed record McpOAuthTokens(string AccessToken, string TokenType, string? RefreshToken, int? ExpiresIn, string? Scope,
    DateTimeOffset ObtainedAt, string? ClientId, string? ClientSecret, string? TokenEndpointAuthMethod, string? AuthorizationServer)
{
    internal DateTimeOffset? ExpiresAt => ExpiresIn is { } seconds ? ObtainedAt.AddSeconds(seconds) : null;

    internal IEnumerable<string> Secrets() =>
        new[] { AccessToken, RefreshToken, ClientSecret }.OfType<string>().Where(value => value.Length >= 4);

    public override string ToString() => "McpOAuthTokens [redacted]";
}

/// <summary>
/// A server's stored OAuth credential (kind <c>oauth</c>): the pre-registered client and/or
/// the tokens. Never logged, placed in URLs or arguments, or sent to a sandbox.
/// </summary>
internal sealed record McpOAuthCredential(McpOAuthClient? Client, McpOAuthTokens? Tokens)
{
    internal byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        client = Client is null ? null : new { id = Client.ClientId, secret = Client.ClientSecret },
        tokens = Tokens is null ? null : new
        {
            access_token = Tokens.AccessToken,
            token_type = Tokens.TokenType,
            refresh_token = Tokens.RefreshToken,
            expires_in = Tokens.ExpiresIn,
            scope = Tokens.Scope,
            obtained_at = Tokens.ObtainedAt,
            client_id = Tokens.ClientId,
            client_secret = Tokens.ClientSecret,
            token_endpoint_auth_method = Tokens.TokenEndpointAuthMethod,
            authorization_server = Tokens.AuthorizationServer
        }
    });

    internal static McpOAuthCredential Deserialize(byte[] plaintext)
    {
        using var document = JsonDocument.Parse(plaintext);
        var root = document.RootElement;
        static string? Text(JsonElement value, string name) =>
            value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        McpOAuthClient? client = root.GetProperty("client") is { ValueKind: JsonValueKind.Object } c
            ? new(Text(c, "id")!, Text(c, "secret")) : null;
        McpOAuthTokens? tokens = null;
        if (root.GetProperty("tokens") is { ValueKind: JsonValueKind.Object } t)
            tokens = new(Text(t, "access_token")!, Text(t, "token_type")!, Text(t, "refresh_token"),
                t.GetProperty("expires_in") is { ValueKind: JsonValueKind.Number } expires ? expires.GetInt32() : null,
                Text(t, "scope"), t.GetProperty("obtained_at").GetDateTimeOffset(), Text(t, "client_id"), Text(t, "client_secret"),
                Text(t, "token_endpoint_auth_method"), Text(t, "authorization_server"));
        return new(client, tokens);
    }

    internal IEnumerable<string> Secrets() =>
        (Tokens?.Secrets() ?? []).Concat(Client?.ClientSecret is { Length: >= 4 } secret ? [secret] : []);

    public override string ToString() => "McpOAuthCredential [redacted]";
}

/// <summary>
/// A non-interactive OAuth connection reached the browser step: an Administrator must sign in (again).
/// <see cref="Scope"/> is the scope the SDK asked for, which includes a step-up's added scopes.
/// </summary>
internal sealed class McpSignInRequiredException(string? scope, bool stepUp)
    : Exception(stepUp ? "The server needs additional permission; sign in again." : "Sign-in is required.")
{
    /// <summary>The scope the server named, when it is a bounded scope list (<see cref="McpHttp.ValidScope"/>).</summary>
    internal string? Scope { get; } = McpHttp.ValidScope(scope);
    internal bool StepUp { get; } = stepUp;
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

    /// <summary>
    /// Whether PostgreSQL can store the definition: jsonb holds no NUL character (an unpaired
    /// surrogate does not survive the SDK's JSON reading).
    /// </summary>
    internal bool Persistable() => TextBounds.IsPersistable(Name) && (Title is null || TextBounds.IsPersistable(Title))
        && (Description is null || TextBounds.IsPersistable(Description)) && McpCanonicalJson.Persistable(InputSchema)
        && (OutputSchema is not { } output || McpCanonicalJson.Persistable(output))
        && (Annotations is not { } annotations || McpCanonicalJson.Persistable(annotations));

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
        var title = tool.Title is null ? null : McpText.Paragraph(tool.Title, MaxTitleCharacters);
        // Labelled third-party text: the model sees where the description came from.
        var label = $"[MCP server '{serverName}'; third-party description] ";
        var body = McpText.Paragraph(tool.Description ?? title ?? tool.Name, MaxDescriptionCharacters - label.Length);
        var description = label + body;
        var normalized = McpSchemaNormalizer.Normalize(tool.InputSchema);
        int? estimate = normalized.Schema is { } schema ? EstimateTokens(harnessName, description, schema) : null;
        return new(harnessName, title is { Length: > 0 } ? title : null, description, normalized.Schema, normalized.Error, estimate);
    }

    /// <summary>The advertised definition's size in tokens, estimated as a quarter of its serialized bytes.</summary>
    internal static int EstimateTokens(string harnessName, string description, JsonElement schema) =>
        (int)Math.Ceiling(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { name = harnessName, description, parameters = schema })) / 4.0);
}

internal static class McpCanonicalJson
{
    /// <summary>Every property name and string value of the JSON value is persistable text.</summary>
    internal static bool Persistable(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().All(property => TextBounds.IsPersistable(property.Name) && Persistable(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().All(Persistable),
        JsonValueKind.String => TextBounds.IsPersistable(value.GetString()),
        _ => true
    };

    internal static JsonNode? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => CanonicalObject(value),
        JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(Canonical).ToArray()),
        _ => JsonNode.Parse(value.GetRawText())
    };

    // A repeated name keeps its last value, as JSON readers do; the sort is stable.
    private static JsonObject CanonicalObject(JsonElement value)
    {
        var canonical = new JsonObject();
        foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            canonical[property.Name] = Canonical(property.Value);
        return canonical;
    }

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
        "server_not_found" or "tool_not_found" or "conversation_not_found" or "elicitation_not_found" => 404,
        "invalid_request" or "invalid_server" or "invalid_credential" or "invalid_selection" => 400,
        "revision_conflict" or "name_conflict" or "no_pending_change" or "pending_changed" or "conversation_busy"
            or "inherited_selection" or "server_off" or "resources_unsupported" or "completions_unsupported"
            or "not_oauth" or "not_static" or "per_account" or "oauth_unavailable" or "sign_in_stale" or "sign_in_expired" or "sign_in_denied"
            or "elicitation_closed" or "server_disabled" or "no_pending_sign_in" => 409,
        "attachment_limit" => 413,
        "credential_storage_unavailable" => 503,
        "connect_failed" or "server_failed" or "needs_auth" or "protocol_error" or "list_failed" or "request_failed"
            or "server_error" or "sign_in_failed" => 502,
        _ => 422
    };

    // Foreign text may follow the message; never interpolate causes into logs.
    public override string ToString() => GetType().FullName + ": [" + Code + "] " + Message
        + (StackTrace is { Length: > 0 } stack ? Environment.NewLine + stack : string.Empty);
}

/// <summary>Shared bounds of foreign (server or SDK) text that Harness stores, shows or quotes.</summary>
internal static class McpText
{
    /// <summary>A name or identifier: 1 to <paramref name="maximum"/> characters of valid text without control characters.</summary>
    internal static bool IsName(string? value, int maximum) =>
        value is { Length: >= 1 } && value.Length <= maximum && TextBounds.IsPersistable(value) && !value.Any(char.IsControl);

    /// <summary>A credential-like value: 1 to <paramref name="maximum"/> visible ASCII characters (no spaces).</summary>
    internal static bool IsVisibleAscii(string? value, int maximum) =>
        value is { Length: >= 1 } && value.Length <= maximum && value.All(c => c is >= '!' and <= '~');

    /// <summary>Diagnostic text quoted from a foreign failure: one line, trimmed and bounded.</summary>
    internal static string Line(string text, int maximum) =>
        TextBounds.Ellipsize(new string(TextBounds.Repair(text).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim(), maximum);

    /// <summary>A title or description: bounded, free of NUL and of control characters other than newlines and tabs.</summary>
    internal static string Paragraph(string text, int maximum)
    {
        var builder = new StringBuilder(Math.Min(text.Length, maximum));
        foreach (var c in text) builder.Append(c is '\n' or '\t' || !char.IsControl(c) ? c : ' ');
        return TextBounds.Ellipsize(TextBounds.Repair(builder.ToString().Trim()), maximum);
    }
}

/// <summary>Bounds of third-party definition text in API views (the pinned copy keeps the full text).</summary>
internal static class McpApiText
{
    internal static string? Title(string? title) => string.IsNullOrEmpty(title) ? null : TextBounds.Ellipsize(TextBounds.Repair(title), 1000);
    internal static string? Description(string? description) =>
        description is null ? null : TextBounds.Ellipsize(TextBounds.Repair(description), McpAdvertisedDefinition.MaxDescriptionCharacters);
}
