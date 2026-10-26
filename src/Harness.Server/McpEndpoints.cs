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
                if (expectedRevision is <= 0) throw Invalid("expectedRevision must be positive when supplied.");
                var deleted = await store.DeleteServerAsync(identity.User.Id, id, expectedRevision, token);
                if (deleted is null) return ServerNotFound();
                if (deleted == false) throw new McpException("revision_conflict", "The MCP server changed. Reload it before deleting.");
                await connections.InvalidateAsync(identity.User.Id, id);
                return Results.NoContent();
            }));
        app.MapPost("/api/mcp/servers/{id:guid}/test", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await store.GetConfigAsync(identity.User.Id, id, token) ?? throw NotFound();
                try
                {
                    var (session, tools) = await connections.TestAsync(config, token);
                    return Results.Ok(new
                    {
                        status = McpStatus.Connected,
                        error = (string?)null,
                        protocolEra = session.ProtocolVersion,
                        serverInfo = session.ServerInfo,
                        instructions = McpStore.BoundInstructions(session.Instructions),
                        tools = (await store.ListToolsAsync(identity.User.Id, id, token) ?? []).Where(tool => tool.RemovedAt is null).Select(ToolJson),
                        advertisedCount = tools.Count
                    });
                }
                catch (McpException failure) when (failure.Code is not ("server_not_found" or "revision_conflict"))
                {
                    var (status, error) = connections.Status(config, McpStatus.Error, failure.Message);
                    return Results.Ok(new { status, error, protocolEra = (string?)null, serverInfo = (object?)null,
                        instructions = (string?)null, tools = Array.Empty<object>(), advertisedCount = 0 });
                }
            }));
        app.MapPost("/api/mcp/servers/{id:guid}/refresh", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await store.GetConfigAsync(identity.User.Id, id, token) ?? throw NotFound();
                var outcome = await connections.RefreshAsync(config, token);
                return Results.Ok(new
                {
                    added = outcome.Added, changed = outcome.Changed, removed = outcome.Removed, diagnostics = outcome.Diagnostics,
                    tools = (await store.ListToolsAsync(identity.User.Id, id, token) ?? []).Select(ToolJson)
                });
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
                await store.ApproveToolAsync(identity.User.Id, id, toolName, token) is { } tool ? Results.Ok(ToolJson(tool)) : ToolNotFound()));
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
            allowPrivateNetwork = server.Config.AllowPrivateNetwork,
            trustAnnotations = server.Config.TrustAnnotations,
            defaultEnabled = server.Config.DefaultEnabled,
            connectTimeoutSeconds = server.Config.ConnectTimeoutSeconds,
            callTimeoutSeconds = server.Config.CallTimeoutSeconds,
            resultModelBytes = server.Config.ResultModelBytes,
            credential = new { configured = server.Credential.Configured, headerNames = server.Credential.HeaderNames, hasToken = server.Credential.HasToken },
            status,
            lastError = error,
            lastCheckedAt = server.LastCheckedAt,
            protocolEra = server.Config.ProtocolEra,
            serverInfo = server.ServerInfo,
            instructions = server.Instructions,
            toolCount = server.ToolCount,
            pendingCount = server.PendingCount,
            defaultEnabledToolCount = server.DefaultEnabledToolCount,
            revision = server.Config.Revision,
            createdAt = server.CreatedAt,
            updatedAt = server.UpdatedAt
        };
    }

    internal static object ToolJson(McpStore.ToolRow tool) => new
    {
        name = tool.Name,
        harnessName = tool.HarnessName,
        title = tool.Title,
        description = tool.Description,
        inputSchema = tool.InputSchema,
        outputSchema = tool.OutputSchema,
        annotations = tool.Annotations,
        definitionSha256 = tool.DefinitionSha256,
        defaultEnabled = tool.DefaultEnabled,
        readOnly = tool.ReadOnly,
        schemaError = tool.SchemaError,
        tokenEstimate = tool.TokenEstimate,
        pending = tool.PendingDefinition is { } pending ? PendingJson(pending, tool.PendingSha256!) : null,
        firstSeenAt = tool.FirstSeenAt,
        lastSeenAt = tool.LastSeenAt,
        removedAt = tool.RemovedAt
    };

    // The raw changed definition awaiting approval, and whether it could be advertised.
    private static object PendingJson(JsonElement pending, string sha)
    {
        var tool = McpAdvertisedTool.FromDefinition(pending);
        return new
        {
            sha256 = sha,
            title = tool.Title,
            description = tool.Description,
            inputSchema = tool.InputSchema,
            outputSchema = tool.OutputSchema,
            annotations = tool.Annotations,
            schemaError = McpSchemaNormalizer.Normalize(tool.InputSchema).Error
        };
    }

    internal static object SelectionJson(McpSelectionStore.View view) => new
    {
        conversationId = view.ConversationId,
        inheritedFrom = view.InheritedFrom,
        readOnly = view.ReadOnly,
        locked = view.Locked,
        servers = view.Servers.Select(server => new
        {
            serverId = server.ServerId,
            name = server.Name,
            status = server.Status,
            lastError = server.LastError,
            enabled = server.Enabled,
            enabledToolCount = server.EnabledToolCount,
            tokenEstimate = server.TokenEstimate,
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
                    throw Invalid("expectedRevision is required.");
                revision = value.GetProperty("expectedRevision").GetInt64();
            }
            else if (fields.Contains("expectedRevision")) throw Invalid("expectedRevision applies only to updates.");
            McpCredentialInput? credential = null;
            if (value.TryGetProperty("credential", out var credentialValue) && credentialValue.ValueKind != JsonValueKind.Null)
            {
                Fields(credentialValue, ["action", "headers", "token"]);
                Dictionary<string, string>? headers = null;
                if (credentialValue.TryGetProperty("headers", out var headerValue) && headerValue.ValueKind != JsonValueKind.Null)
                {
                    if (headerValue.ValueKind != JsonValueKind.Object) throw Invalid("credential.headers must be an object of strings.");
                    headers = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var header in headerValue.EnumerateObject())
                        headers[header.Name] = header.Value.ValueKind == JsonValueKind.String ? header.Value.GetString()!
                            : throw Invalid("credential.headers must be an object of strings.");
                }
                credential = new(NullableString(credentialValue, "action") ?? "keep", headers, NullableString(credentialValue, "token"));
            }
            return (revision, new(NullableString(value, "name"), NullableString(value, "url"), NullableString(value, "transport"),
                NullableString(value, "authKind"), NullableBool(value, "allowPrivateNetwork"), NullableBool(value, "trustAnnotations"),
                NullableBool(value, "defaultEnabled"), NullableInt(value, "connectTimeoutSeconds"), NullableInt(value, "callTimeoutSeconds"),
                NullableInt(value, "resultModelBytes"), credential));
        }
        catch (Exception failure) when (failure is InvalidOperationException or FormatException)
        {
            throw Invalid("The request must be one bounded JSON object with the documented fields and types. No credential is returned.");
        }
    }

    private static IReadOnlyList<McpSelectionStore.ServerChange> ParseSelection(JsonElement value)
    {
        Fields(value, ["servers"]);
        if (!value.TryGetProperty("servers", out var servers) || servers.ValueKind != JsonValueKind.Array)
            throw new McpException("invalid_selection", "servers must be an array.");
        var changes = new List<McpSelectionStore.ServerChange>();
        var seen = new HashSet<Guid>();
        foreach (var server in servers.EnumerateArray())
        {
            Fields(server, ["serverId", "enabled", "tools"]);
            if (!server.TryGetProperty("serverId", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idValue.GetString(), out var serverId) || !seen.Add(serverId))
                throw new McpException("invalid_selection", "Each server needs a distinct serverId.");
            List<McpSelectionStore.ToolChange>? tools = null;
            if (server.TryGetProperty("tools", out var toolsValue) && toolsValue.ValueKind != JsonValueKind.Null)
            {
                if (toolsValue.ValueKind != JsonValueKind.Array) throw new McpException("invalid_selection", "tools must be an array.");
                tools = [];
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tool in toolsValue.EnumerateArray())
                {
                    Fields(tool, ["name", "enabled"]);
                    if (!tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                        || !McpToolNaming.ValidToolName(name.GetString()) || !names.Add(name.GetString()!)
                        || !tool.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new McpException("invalid_selection", "Each tool needs a distinct name and a boolean enabled.");
                    tools.Add(new(name.GetString()!, enabled.GetBoolean()));
                }
            }
            changes.Add(new(serverId, NullableBool(server, "enabled"), tools));
        }
        return changes;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (McpException failure)
        {
            return Results.Json(new { error = failure.Message, code = failure.Code }, statusCode: failure.HttpStatus);
        }
    }

    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) throw Invalid("Send a JSON object with Content-Type application/json.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBodyBytes;
        await using var bounded = new BoundedReadStream(context.Request.Body, MaximumBodyBytes,
            () => Invalid("The request body exceeds 64 KiB."), leaveOpen: true);
        try { return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 8 }, token); }
        catch (JsonException) { throw Invalid("The request body must be one JSON object."); }
    }

    private static HashSet<string> Fields(JsonElement value, string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected a JSON object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.Add(field.Name))
                throw Invalid($"Unknown or repeated field '{TextBounds.BoundDiagnostic(field.Name, 60)}'. Accepted fields: {string.Join(", ", allowed)}.");
        return fields;
    }

    private static string? NullableString(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind == JsonValueKind.String ? field.GetString() : throw Invalid($"{name} must be a string or null.");

    private static bool? NullableBool(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind is JsonValueKind.True or JsonValueKind.False ? field.GetBoolean() : throw Invalid($"{name} must be a boolean or null.");

    private static int? NullableInt(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ? null
        : field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number) ? number : throw Invalid($"{name} must be an integer or null.");

    private static McpException Invalid(string message) => new("invalid_request", message);
    private static McpException NotFound() => new("server_not_found", "The MCP server was not found.");
    private static IResult ServerNotFound() => Results.NotFound(new { error = "The MCP server was not found.", code = "server_not_found" });
    private static IResult ToolNotFound() => Results.NotFound(new { error = "The MCP tool was not found.", code = "tool_not_found" });
    private static IResult ConversationNotFound() => Results.NotFound(new { error = "The conversation was not found.", code = "conversation_not_found" });
}
