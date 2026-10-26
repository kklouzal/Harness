using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// Owner-scoped MCP API (docs/api.md#mcp-servers). Credentials are write-only: a request may carry
/// headers or a token with credential action <c>replace</c>; no response returns them (only whether
/// one is configured and the header names). Bodies are bounded strict JSON objects; unknown fields
/// are rejected. Selection changes answer 409 while the conversation has queued or running work.
/// </summary>
internal static class McpEndpoints
{
    private const int MaximumBodyBytes = 64 * 1024;

    internal static void MapMcp(this WebApplication app)
    {
        app.MapGet("/api/mcp/servers", async (HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
                Results.Ok(new { servers = (await store.ListServersAsync(identity.User.Id, token)).Select(server => ServerJson(server, connections)) })));
        app.MapPost("/api/mcp/servers", async (HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var (_, input) = ParseServer(body.RootElement, update: false);
                var server = await store.CreateServerAsync(identity.User.Id, input, token);
                return Results.Created($"/api/mcp/servers/{server.Config.Id}", ServerJson(server, connections));
            }));
        app.MapGet("/api/mcp/servers/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
                await store.GetServerAsync(identity.User.Id, id, token) is { } server ? Results.Ok(ServerJson(server, connections)) : ServerNotFound()));
        app.MapPut("/api/mcp/servers/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var (revision, input) = ParseServer(body.RootElement, update: true);
                var server = await store.UpdateServerAsync(identity.User.Id, id, revision!.Value, input, token);
                if (server is null) return ServerNotFound();
                await connections.InvalidateAsync(identity.User.Id, id);
                return Results.Ok(ServerJson(server, connections));
            }));
        app.MapDelete("/api/mcp/servers/{id:guid}", async (Guid id, long? expectedRevision, HttpContext context,
            CurrentIdentity identity, McpStore store, McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                if (expectedRevision is <= 0) throw Invalid("expectedRevision", "expectedRevision must be positive when supplied.");
                var deleted = await store.DeleteServerAsync(identity.User.Id, id, expectedRevision, token);
                if (deleted is null) return ServerNotFound();
                if (deleted == false) throw new McpException("revision_conflict", "The MCP server changed. Reload it before deleting.");
                await connections.InvalidateAsync(identity.User.Id, id);
                return Results.NoContent();
            }));
        // Test and refresh answer with the server's resulting status, also when the connection fails.
        app.MapPost("/api/mcp/servers/{id:guid}/test", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await RevisionAsync(context, store, identity.User.Id, id, token);
                try { await connections.TestAsync(config, token); }
                catch (McpException failure) when (failure.Code is not ("server_not_found" or "revision_conflict")) { }
                return await ConnectionResultAsync(store, connections, identity.User.Id, id, token);
            }));
        app.MapPost("/api/mcp/servers/{id:guid}/refresh", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await RevisionAsync(context, store, identity.User.Id, id, token);
                try { await connections.RefreshAsync(config, token); }
                catch (McpException failure) when (failure.Code is not ("server_not_found" or "revision_conflict")) { }
                return await ConnectionResultAsync(store, connections, identity.User.Id, id, token);
            }));
        app.MapGet("/api/mcp/servers/{id:guid}/tools", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            CancellationToken token) => await HandleAsync(context, async () =>
                await store.ListToolsAsync(identity.User.Id, id, token) is { } tools
                    ? Results.Ok(new { tools = tools.Select(ToolJson) }) : ServerNotFound()));
        app.MapPut("/api/mcp/servers/{id:guid}/tools/{toolName}", async (Guid id, string toolName, HttpContext context,
            CurrentIdentity identity, McpStore store, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["defaultEnabled", "readOnly"]);
                var tool = await store.UpdateToolAsync(identity.User.Id, id, toolName,
                    NullableBool(body.RootElement, "defaultEnabled"), NullableBool(body.RootElement, "readOnly"), token);
                return tool is null ? ToolNotFound() : Results.Ok(ToolJson(tool));
            }));
        app.MapPost("/api/mcp/servers/{id:guid}/tools/{toolName}/approve", async (Guid id, string toolName, HttpContext context,
            CurrentIdentity identity, McpStore store, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["pendingSha256"]);
                var expected = NullableString(body.RootElement, "pendingSha256") is { Length: 64 } sha && sha.All(char.IsAsciiHexDigit)
                    ? sha : throw McpException.InvalidField("pendingSha256", "pendingSha256 must be the reviewed pending definition's SHA-256.");
                return await store.ApproveToolAsync(identity.User.Id, id, toolName, expected, token) is { } tool
                    ? Results.Ok(ToolJson(tool)) : ToolNotFound();
            }));
        app.MapGet("/api/conversations/{id:guid}/mcp", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpSelectionStore selections, McpConnectionManager connections, McpStore store, CancellationToken token) =>
            await HandleAsync(context, async () =>
                await selections.GetAsync(identity.User.Id, id, await StatusLookupAsync(store, connections, identity.User.Id, token), token)
                    is { } view ? Results.Ok(SelectionJson(view)) : ConversationNotFound()));
        app.MapPut("/api/conversations/{id:guid}/mcp", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpSelectionStore selections, McpConnectionManager connections, McpStore store, AssistantDeltaBroadcaster broadcaster,
            CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var changes = ParseSelection(body.RootElement);
                var view = await selections.UpdateAsync(identity.User.Id, id, changes,
                    await StatusLookupAsync(store, connections, identity.User.Id, token), token);
                if (view is null) return ConversationNotFound();
                broadcaster.NotifyDurableStateChanged(identity.User.Id, id);
                return Results.Ok(SelectionJson(view));
            }));
    }

    private static async Task<McpServerConfig> RevisionAsync(HttpContext context, McpStore store, Guid owner, Guid id,
        CancellationToken token)
    {
        using var body = await ReadBodyAsync(context, token);
        Fields(body.RootElement, ["expectedRevision"]);
        if (!body.RootElement.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number
            || !revision.TryGetInt64(out var expected) || expected <= 0)
            throw McpException.InvalidField("expectedRevision", "expectedRevision is required.");
        var config = await store.GetConfigAsync(owner, id, token) ?? throw NotFound();
        return config.Revision == expected ? config
            : throw new McpException("revision_conflict", "The MCP server changed. Reload it before testing or refreshing.");
    }

    private static async Task<IResult> ConnectionResultAsync(McpStore store, McpConnectionManager connections, Guid owner, Guid id,
        CancellationToken token)
    {
        var server = await store.GetServerAsync(owner, id, token) ?? throw NotFound();
        return Results.Ok(new
        {
            server = ServerJson(server, connections),
            tools = (await store.ListToolsAsync(owner, id, token) ?? []).Select(ToolJson)
        });
    }

    internal static async Task<Func<McpServerConfig, (string Status, string? Error)>> StatusLookupAsync(McpStore store,
        McpConnectionManager connections, Guid owner, CancellationToken token)
    {
        var persisted = (await store.ListServersAsync(owner, token)).ToDictionary(server => server.Config.Id);
        return config => persisted.TryGetValue(config.Id, out var row)
            ? connections.Status(config, row.LastStatus, row.LastError) : (McpStatus.Unknown, null);
    }

    internal static object ServerJson(McpServerRow server, McpConnectionManager connections)
    {
        var (status, error) = connections.Status(server.Config, server.LastStatus, server.LastError);
        return new
        {
            id = server.Config.Id,
            name = server.Config.Name,
            url = server.Config.Url.AbsoluteUri,
            transport = server.Config.Transport,
            authKind = server.Config.AuthKind,
            // Write-only: whether one is stored and, for static headers, their names (never values).
            credential = new
            {
                configured = server.Credential.Configured,
                headerNames = server.Credential.Configured && server.Config.AuthKind == McpAuthKinds.Headers
                    ? server.Credential.HeaderNames : []
            },
            allowPrivateNetwork = server.Config.AllowPrivateNetwork,
            trustAnnotations = server.Config.TrustAnnotations,
            defaultEnabled = server.Config.DefaultEnabled,
            connectTimeoutSeconds = server.Config.ConnectTimeoutSeconds,
            callTimeoutSeconds = server.Config.CallTimeoutSeconds,
            resultModelBytes = server.Config.ResultModelBytes,
            status = McpStatus.Wire(status),
            lastError = error,
            lastCheckedAt = server.LastCheckedAt,
            protocolEra = server.Config.ProtocolEra,
            serverInfo = ServerInfoJson(server.ServerInfo),
            instructions = server.Instructions,
            revision = server.Config.Revision,
            createdAt = server.CreatedAt,
            updatedAt = server.UpdatedAt
        };
    }

    // MCP Implementation: name and version required, title optional; bounded for display.
    private static object? ServerInfoJson(JsonElement? info)
    {
        if (info is not { ValueKind: JsonValueKind.Object } value) return null;
        string? Text(string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            && field.GetString() is { Length: > 0 } text ? TextBounds.Ellipsize(text, 256) : null;
        return Text("name") is { } serverName && Text("version") is { } version
            ? new { name = serverName, version, title = Text("title") } : null;
    }

    /// <summary>
    /// A tool's pinned definition as the server advertised it (what the owner reviews and what a
    /// pending change is compared with), with what Harness derived for advertising: the model-facing
    /// name, the schema diagnostic and the token estimate.
    /// </summary>
    internal static object ToolJson(McpStore.ToolRow tool)
    {
        var pinned = McpAdvertisedTool.FromDefinition(tool.Pinned);
        return new
        {
            name = tool.Name,
            harnessName = tool.HarnessName,
            title = McpApiText.Title(pinned.Title),
            description = McpApiText.Description(pinned.Description),
            inputSchema = SchemaObject(pinned.InputSchema),
            outputSchema = pinned.OutputSchema is { ValueKind: JsonValueKind.Object } output ? output : (JsonElement?)null,
            annotations = pinned.Annotations,
            definitionSha256 = tool.DefinitionSha256,
            pendingDefinition = tool.PendingDefinition is { } pending ? DefinitionJson(McpAdvertisedTool.FromDefinition(pending)) : null,
            pendingSha256 = tool.PendingSha256,
            defaultEnabled = tool.DefaultEnabled,
            readOnly = tool.ReadOnly,
            schemaError = tool.SchemaError,
            tokenEstimate = tool.TokenEstimate ?? 0,
            firstSeenAt = tool.FirstSeenAt,
            lastSeenAt = tool.LastSeenAt,
            removedAt = tool.RemovedAt
        };
    }

    private static object DefinitionJson(McpAdvertisedTool tool) => new
    {
        title = McpApiText.Title(tool.Title),
        description = McpApiText.Description(tool.Description),
        inputSchema = SchemaObject(tool.InputSchema),
        outputSchema = tool.OutputSchema is { ValueKind: JsonValueKind.Object } output ? output : (JsonElement?)null,
        annotations = tool.Annotations
    };

    // A server that advertised a non-object schema (never advertisable) is shown as an empty object.
    private static JsonElement SchemaObject(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object ? schema : JsonSerializer.SerializeToElement(new { });

    // totals count a tool when its server is on, it is checked and nothing makes it unavailable.
    internal static object SelectionJson(McpSelectionStore.View view) => new
    {
        readOnly = view.ReadOnly,
        servers = view.Servers.Select(server => new
        {
            serverId = server.ServerId,
            name = server.Name,
            status = McpStatus.Wire(server.Status),
            lastError = server.LastError,
            enabled = server.Enabled,
            tools = server.Tools.Select(tool => new
            {
                name = tool.Name,
                harnessName = tool.HarnessName,
                title = tool.Title,
                description = tool.Description,
                enabled = tool.Enabled,
                readOnly = tool.ReadOnly,
                tokenEstimate = tool.TokenEstimate,
                pending = tool.Pending,
                unavailableReason = tool.UnavailableReason
            })
        }),
        totals = new { enabledTools = view.EnabledToolCount, tokenEstimate = view.TokenEstimate }
    };

    private static (long? Revision, McpServerInput Input) ParseServer(JsonElement value, bool update)
    {
        try
        {
            var fields = Fields(value, ["expectedRevision", "name", "url", "transport", "authKind", "allowPrivateNetwork",
                "trustAnnotations", "defaultEnabled", "connectTimeoutSeconds", "callTimeoutSeconds", "resultModelBytes", "credential"]);
            long? revision = null;
            if (update)
            {
                if (!fields.Contains("expectedRevision") || value.GetProperty("expectedRevision").ValueKind != JsonValueKind.Number)
                    throw Invalid("expectedRevision", "expectedRevision is required.");
                revision = value.GetProperty("expectedRevision").GetInt64();
            }
            else if (fields.Contains("expectedRevision")) throw Invalid("expectedRevision", "expectedRevision applies only to updates.");
            if (update && !fields.Contains("credential"))
                throw Invalid("credential", "credential is required: {action: keep|replace|remove, token?, headers?}.");
            McpCredentialInput? credential = null;
            if (value.TryGetProperty("credential", out var credentialValue) && credentialValue.ValueKind != JsonValueKind.Null)
            {
                Fields(credentialValue, ["action", "headers", "token"], "credential");
                Dictionary<string, string>? headers = null;
                if (credentialValue.TryGetProperty("headers", out var headerValue) && headerValue.ValueKind != JsonValueKind.Null)
                {
                    if (headerValue.ValueKind != JsonValueKind.Object) throw Invalid("credential.headers", "credential.headers must be an object of strings.");
                    headers = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var header in headerValue.EnumerateObject())
                        headers[header.Name] = header.Value.ValueKind == JsonValueKind.String ? header.Value.GetString()!
                            : throw Invalid("credential.headers", "credential.headers must be an object of strings.");
                }
                credential = new(NullableString(credentialValue, "action", "credential.action") ?? "keep", headers,
                    NullableString(credentialValue, "token", "credential.token"));
            }
            return (revision, new(NullableString(value, "name"), NullableString(value, "url"), NullableString(value, "transport"),
                NullableString(value, "authKind"), NullableBool(value, "allowPrivateNetwork"), NullableBool(value, "trustAnnotations"),
                NullableBool(value, "defaultEnabled"), NullableInt(value, "connectTimeoutSeconds"), NullableInt(value, "callTimeoutSeconds"),
                NullableInt(value, "resultModelBytes"), credential));
        }
        catch (Exception failure) when (failure is InvalidOperationException or FormatException)
        {
            throw Invalid(null, "The request must be one bounded JSON object with the documented fields and types. No credential is returned.");
        }
    }

    private static IReadOnlyList<McpSelectionStore.ServerChange> ParseSelection(JsonElement value)
    {
        Fields(value, ["servers"]);
        if (!value.TryGetProperty("servers", out var servers) || servers.ValueKind != JsonValueKind.Array)
            throw Invalid("servers", "servers must be an array.");
        var changes = new List<McpSelectionStore.ServerChange>();
        var seen = new HashSet<Guid>();
        var serverIndex = 0;
        foreach (var server in servers.EnumerateArray())
        {
            var path = $"servers[{serverIndex++}]";
            Fields(server, ["serverId", "enabled", "tools"], path);
            if (!server.TryGetProperty("serverId", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idValue.GetString(), out var serverId) || !seen.Add(serverId))
                throw Invalid(path + ".serverId", "Each server needs a distinct serverId.");
            List<McpSelectionStore.ToolChange>? tools = null;
            if (server.TryGetProperty("tools", out var toolsValue) && toolsValue.ValueKind != JsonValueKind.Null)
            {
                if (toolsValue.ValueKind != JsonValueKind.Array) throw Invalid(path + ".tools", "tools must be an array.");
                tools = [];
                var names = new HashSet<string>(StringComparer.Ordinal);
                var toolIndex = 0;
                foreach (var tool in toolsValue.EnumerateArray())
                {
                    var toolPath = $"{path}.tools[{toolIndex++}]";
                    Fields(tool, ["name", "enabled"], toolPath);
                    if (!tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                        || !McpToolNaming.ValidToolName(name.GetString()) || !names.Add(name.GetString()!)
                        || !tool.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw Invalid(toolPath, "Each tool needs a distinct name and a boolean enabled.");
                    tools.Add(new(name.GetString()!, enabled.GetBoolean()));
                }
            }
            changes.Add(new(serverId, NullableBool(server, "enabled", path + ".enabled"), tools));
        }
        return changes;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (McpException failure)
        {
            // 400 names the field at fault (a dotted path, or null for the request as a whole).
            return failure.HttpStatus == StatusCodes.Status400BadRequest
                ? Results.Json(new { error = failure.Message, field = failure.Field }, statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(new { error = failure.Message }, statusCode: failure.HttpStatus);
        }
    }

    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) throw Invalid(null, "Send a JSON object with Content-Type application/json.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBodyBytes;
        await using var bounded = new BoundedReadStream(context.Request.Body, MaximumBodyBytes,
            () => Invalid(null, "The request body exceeds 64 KiB."), leaveOpen: true);
        try { return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 8 }, token); }
        catch (JsonException) { throw Invalid(null, "The request body must be one JSON object."); }
    }

    private static HashSet<string> Fields(JsonElement value, string[] allowed, string? path = null)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid(path, "Expected a JSON object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.Add(field.Name))
                throw Invalid(path is null ? field.Name : $"{path}.{field.Name}", $"Unknown or repeated field '{TextBounds.BoundDiagnostic(field.Name, 60)}'. Accepted fields: {string.Join(", ", allowed)}.");
        return fields;
    }

    private static string? NullableString(JsonElement value, string name, string? path = null) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind == JsonValueKind.String ? field.GetString() : throw Invalid(path ?? name, $"{path ?? name} must be a string or null.");

    private static bool? NullableBool(JsonElement value, string name, string? path = null) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind is JsonValueKind.True or JsonValueKind.False ? field.GetBoolean()
        : throw Invalid(path ?? name, $"{path ?? name} must be a boolean or null.");

    private static int? NullableInt(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number) ? number : throw Invalid(name, $"{name} must be an integer or null.");

    private static McpException Invalid(string? field, string message) => new("invalid_request", message, field: field);
    private static McpException NotFound() => new("server_not_found", "The MCP server was not found.");
    private static IResult ServerNotFound() => Results.NotFound(new { error = "The MCP server was not found." });
    private static IResult ToolNotFound() => Results.NotFound(new { error = "The MCP tool was not found." });
    private static IResult ConversationNotFound() => Results.NotFound(new { error = "The conversation was not found." });
}
