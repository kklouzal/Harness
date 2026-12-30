using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// The MCP API (docs/api.md#mcp-servers). Server definitions, credentials, sign-in, trust and approval are
/// instance configuration, for Administrators only (spec 9.1, 9.3); a User consumes through the conversation
/// routes, whose views carry no address, credential or administrative status text. Credentials are write-only:
/// a request may carry headers or a token with credential action <c>replace</c>; no response returns them (only
/// whether one is configured and the header names). Bodies are bounded strict JSON objects; unknown fields are
/// rejected. Selection changes answer 409 while the conversation has queued or running work.
/// On a per-account server (docs/mcp.md#per-account-credentials) every account, of any role, enters, replaces and removes
/// its own credential or sign-in through <c>/api/account/mcp-credentials</c>; those routes reach the caller's rows only.
/// </summary>
internal static class McpEndpoints
{
    private const int MaximumBodyBytes = 64 * 1024;

    internal static void MapMcp(this WebApplication app)
    {
        app.MapGet("/api/mcp/servers", async (HttpContext context, CurrentIdentity identity, McpStore store,
            McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var view = await views.ForRequestAsync(identity.User.Id, token);
                return Results.Ok(new { servers = (await store.ListServersAsync(token)).Select(view.Server) });
            })).RequireAdministrator();
        app.MapPost("/api/mcp/servers", async (HttpContext context, CurrentIdentity identity, McpStore store, AccountStore accounts,
            McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var (_, input) = ParseServer(body.RootElement, update: false);
                var server = await store.CreateServerAsync(identity.User.Id, input, token);
                await AuditAsync(accounts, identity, "mcp.server.create", server.Config.Id, token);
                return Results.Created($"/api/mcp/servers/{server.Config.Id}", (await views.ForRequestAsync(identity.User.Id, token)).Server(server));
            })).RequireAdministrator();
        app.MapGet("/api/mcp/servers/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
                await store.GetServerAsync(id, token) is { } server
                    ? Results.Ok((await views.ForRequestAsync(identity.User.Id, token)).Server(server)) : ServerNotFound())).RequireAdministrator();
        app.MapPut("/api/mcp/servers/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store, AccountStore accounts,
            McpConnectionManager connections, McpOAuthService oauth, McpServerViews views, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var (revision, input) = ParseServer(body.RootElement, update: true);
                var server = await store.UpdateServerAsync(id, revision!.Value, input, token);
                if (server is null) return ServerNotFound();
                // The fence comes first: a failed audit write must not leave old sessions open.
                oauth.Cancel(id);
                if (input.OnlySwitches) connections.Switched(id);
                else await connections.InvalidateAsync(id);
                await AuditAsync(accounts, identity, "mcp.server.update", id, token,
                    new { credentialChanged = (input.Credential?.Action ?? "keep") != "keep", credentialMode = input.CredentialMode });
                return Results.Ok((await views.ForRequestAsync(identity.User.Id, token)).Server(server));
            })).RequireAdministrator();
        app.MapDelete("/api/mcp/servers/{id:guid}", async (Guid id, long? expectedRevision, HttpContext context,
            CurrentIdentity identity, McpStore store, AccountStore accounts, McpConnectionManager connections, McpOAuthService oauth, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                if (expectedRevision is <= 0) throw Invalid("expectedRevision", "expectedRevision must be positive when supplied.");
                var retired = await store.RetireServerAsync(id, expectedRevision, token);
                if (retired is null) return ServerNotFound();
                if (retired == false) throw new McpException("revision_conflict", "The MCP server changed. Reload it before deleting.");
                oauth.Cancel(id);
                await connections.InvalidateAsync(id);
                await AuditAsync(accounts, identity, "mcp.server.remove", id, token);
                return Results.NoContent();
            })).RequireAdministrator();
        // Test and refresh answer with the server's resulting status, also when the connection fails (`error` then
        // says why: a listing can fail on a session that stays connected). Both run on the discovery session: the
        // only way a listing reaches the registry (spec 9.3).
        app.MapPost("/api/mcp/servers/{id:guid}/test", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await RevisionAsync(context, store, id, token);
                string? error = null;
                try { await connections.TestAsync(config, identity.User.Id, token); }
                catch (McpException failure) when (failure.Code is not ("server_not_found" or "revision_conflict")) { error = failure.Message; }
                return await ConnectionResultAsync(store, views, identity.User.Id, id, error, token);
            })).RequireAdministrator();
        app.MapPost("/api/mcp/servers/{id:guid}/refresh", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            McpConnectionManager connections, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await RevisionAsync(context, store, id, token);
                string? error = null;
                try { await connections.RefreshAsync(config, identity.User.Id, token); }
                catch (McpException failure) when (failure.Code is not ("server_not_found" or "revision_conflict")) { error = failure.Message; }
                return await ConnectionResultAsync(store, views, identity.User.Id, id, error, token);
            })).RequireAdministrator();
        MapOAuth(app);
        MapAccountCredentials(app);
        app.MapGet("/api/mcp/servers/{id:guid}/tools", async (Guid id, HttpContext context, McpStore store,
            CancellationToken token) => await HandleAsync(context, async () =>
                await store.ListToolsAsync(id, token) is { } tools
                    ? Results.Ok(new { tools = tools.Select(ToolJson) }) : ServerNotFound())).RequireAdministrator();
        app.MapPut("/api/mcp/servers/{id:guid}/tools/{toolName}", async (Guid id, string toolName, HttpContext context,
            CurrentIdentity identity, McpStore store, AccountStore accounts, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["defaultEnabled", "readOnly"]);
                var tool = await store.UpdateToolAsync(id, toolName,
                    NullableBool(body.RootElement, "defaultEnabled"), NullableBool(body.RootElement, "readOnly"), token);
                if (tool is null) return ToolNotFound();
                await AuditAsync(accounts, identity, "mcp.tool.update", id, token, new { tool = toolName });
                return Results.Ok(ToolJson(tool));
            })).RequireAdministrator();
        app.MapPost("/api/mcp/servers/{id:guid}/tools/{toolName}/approve", async (Guid id, string toolName, HttpContext context,
            CurrentIdentity identity, McpStore store, AccountStore accounts, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["pendingSha256"]);
                var expected = NullableString(body.RootElement, "pendingSha256") is { Length: 64 } sha && sha.All(char.IsAsciiHexDigit)
                    ? sha : throw McpException.InvalidField("pendingSha256", "pendingSha256 must be the reviewed pending definition's SHA-256.");
                if (await store.ApproveToolAsync(id, toolName, expected, token) is not { } tool) return ToolNotFound();
                await AuditAsync(accounts, identity, "mcp.tool.approve", id, token, new { tool = toolName, definitionSha256 = tool.DefinitionSha256 });
                return Results.Ok(ToolJson(tool));
            })).RequireAdministrator();
        app.MapGet("/api/mcp/servers/{id:guid}/prompts", async (Guid id, HttpContext context, McpStore store,
            CancellationToken token) => await HandleAsync(context, async () =>
                await store.ListPromptsAsync(id, token) is { } prompts
                    ? Results.Ok(new { prompts = prompts.Select(PromptJson) }) : ServerNotFound())).RequireAdministrator();
        app.MapGet("/api/conversations/{id:guid}/mcp/resources", async (Guid id, string? serverId, string? cursor, HttpContext context,
            CurrentIdentity identity, McpResourceService resources, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var server = Guid.TryParse(serverId, out var parsed) ? parsed : throw Invalid("serverId", "serverId must be an MCP server id.");
                var page = await resources.ListAsync(identity.User.Id, id, server, cursor, token);
                return Results.Ok(new
                {
                    serverId = page.ServerId,
                    resources = page.Resources.Select(item => new
                    {
                        uri = item.Uri,
                        name = item.Name,
                        title = item.Title,
                        description = item.Description,
                        mimeType = item.MimeType,
                        size = item.Size
                    }),
                    templates = page.Templates.Select(item => new
                    {
                        uriTemplate = item.UriTemplate,
                        name = item.Name,
                        title = item.Title,
                        description = item.Description,
                        mimeType = item.MimeType,
                        variables = item.Variables
                    }),
                    nextCursor = page.NextCursor
                });
            }));
        app.MapPost("/api/conversations/{id:guid}/mcp/resources/attach", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpResourceService resources, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var root = body.RootElement;
                Fields(root, ["serverId", "uri", "template", "arguments"]);
                var server = ServerId(root);
                var arguments = StringMap(root, "arguments", "arguments", "arguments must be an object of strings.");
                var attached = await resources.AttachAsync(identity.User.Id, id, server, NullableString(root, "uri"),
                    NullableString(root, "template"), arguments, token);
                return Results.Json(new { attachments = attached.Attachments }, statusCode: StatusCodes.Status201Created);
            }));
        app.MapPost("/api/conversations/{id:guid}/mcp/complete", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpResourceService resources, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var root = body.RootElement;
                Fields(root, ["serverId", "ref", "argument", "value", "context"]);
                var server = ServerId(root);
                if (!root.TryGetProperty("ref", out var reference) || reference.ValueKind != JsonValueKind.Object)
                    throw Invalid("ref", "ref must be {type: 'prompt', name} or {type: 'resource_template', uri}.");
                var type = NullableString(reference, "type", "ref.type");
                var key = type switch
                {
                    "prompt" => "name",
                    "resource_template" => "uri",
                    _ => throw Invalid("ref.type", "ref.type must be prompt or resource_template.")
                };
                Fields(reference, ["type", key], "ref");
                var target = NullableString(reference, key, "ref." + key) is { Length: > 0 and <= McpResourceService.MaxUriLength } referenced
                    ? new McpCompletionReference(type!, referenced)
                    : throw Invalid("ref." + key, $"ref.{key} names the {(key == "name" ? "prompt" : "resource template")} to complete.");
                var argument = NullableString(root, "argument") is { Length: > 0 and <= 256 } named
                    ? named : throw Invalid("argument", "argument is the name of the argument or template variable to complete.");
                var value = NullableString(root, "value") is { Length: <= 4_000 } typed
                    ? typed : throw Invalid("value", "value is the text typed so far (at most 4,000 characters).");
                var arguments = StringMap(root, "context", "context", "context must be an object of strings or null.", 4_000);
                if (arguments?.Count > McpPromptDefinitions.MaxArguments) throw Invalid("context", "context has too many arguments.");
                var completion = await resources.CompleteAsync(identity.User.Id, id, server, target, argument, value, arguments, token);
                return Results.Ok(new { values = completion.Values, total = completion.Total, hasMore = completion.HasMore });
            }));
        app.MapGet("/api/conversations/{id:guid}/mcp", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpSelectionStore selections, McpConnectionManager connections, CancellationToken token) =>
            await HandleAsync(context, async () =>
                await selections.GetAsync(identity.User.Id, id, (row, own) => connections.ConsumerStatus(row, identity.User.Id, own), token)
                    is { } view ? Results.Ok(SelectionJson(Relisting(view, connections, identity.User.Id))) : ConversationNotFound()));
        app.MapPut("/api/conversations/{id:guid}/mcp", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpSelectionStore selections, McpConnectionManager connections, AssistantDeltaBroadcaster broadcaster,
            CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var changes = ParseSelection(body.RootElement);
                var view = await selections.UpdateAsync(identity.User.Id, id, changes, (row, own) => connections.ConsumerStatus(row, identity.User.Id, own), token);
                if (view is null) return ConversationNotFound();
                broadcaster.NotifyDurableStateChanged(identity.User.Id, id);
                return Results.Ok(SelectionJson(view));
            }));
    }

    // OAuth sign-in (docs/mcp.md#oauth), an Administrator's change to a shared credential: start returns the
    // authorization URL for the browser; the authorization server redirects the browser to the callback, or
    // the Administrator pastes the address. Completing requires the session that started it.
    private static void MapOAuth(WebApplication app)
    {
        app.MapPost("/api/mcp/servers/{id:guid}/oauth/start", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, McpOAuthService oauth, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = Shared(await RevisionAsync(context, store, id, token));
                var started = await oauth.StartAsync(config, InitiatorOf(context, identity), token);
                var server = await store.GetServerAsync(id, token) ?? throw NotFound();
                return Results.Ok(new
                {
                    authorizationUrl = started.AuthorizationUrl?.AbsoluteUri,
                    flowId = started.FlowId,
                    expiresAt = started.ExpiresAt,
                    server = (await views.ForRequestAsync(identity.User.Id, token)).Server(server)
                });
            })).RequireAdministrator();
        app.MapPost("/api/mcp/servers/{id:guid}/oauth/complete", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, AccountStore accounts, McpOAuthService oauth, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                var fields = Fields(body.RootElement, ["callbackUrl", "code", "state", "iss"]);
                (string? Code, string? State, string? Issuer, string? Error, string? ErrorDescription) response;
                if (fields.Contains("callbackUrl"))
                {
                    if (fields.Count > 1) throw Invalid("callbackUrl", "Send either callbackUrl or code and state, not both.");
                    response = McpOAuthService.ParseCallbackUrl(NullableString(body.RootElement, "callbackUrl")
                        ?? throw Invalid("callbackUrl", "callbackUrl must be the pasted address."));
                }
                else
                {
                    if (NullableString(body.RootElement, "code") is not { Length: > 0 } code) throw Invalid("code", "code is required.");
                    if (NullableString(body.RootElement, "state") is not { Length: > 0 } state) throw Invalid("state", "state is required.");
                    response = (code, state, NullableString(body.RootElement, "iss"), null, null);
                }
                if (await store.GetConfigAsync(id, token) is not { } config) return ServerNotFound();
                Shared(config);
                await oauth.CompleteAsync(InitiatorOf(context, identity), id, response.State, response.Code, response.Issuer, response.Error,
                    response.ErrorDescription, token);
                await AuditAsync(accounts, identity, "mcp.oauth.sign_in", id, token);
                var server = await store.GetServerAsync(id, token) ?? throw NotFound();
                return Results.Ok(new { server = (await views.ForRequestAsync(identity.User.Id, token)).Server(server) });
            })).RequireAdministrator();
        app.MapPost("/api/mcp/servers/{id:guid}/oauth/sign-out", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, AccountStore accounts, McpConnectionManager connections, McpOAuthService oauth, McpServerViews views, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                var config = Shared(await RevisionAsync(context, store, id, token));
                if (config.AuthKind != McpAuthKinds.OAuth)
                    throw new McpException("not_oauth", $"MCP server '{config.Name}' does not use OAuth sign-in.");
                oauth.Cancel(id, owner: null);
                await store.SignOutAsync(id, token);
                await connections.InvalidateAsync(id);
                await AuditAsync(accounts, identity, "mcp.oauth.sign_out", id, token);
                var server = await store.GetServerAsync(id, token) ?? throw NotFound();
                return Results.Ok(new { server = (await views.ForRequestAsync(identity.User.Id, token)).Server(server) });
            })).RequireAdministrator();
        // Ends a sign-in still waiting for the browser and nothing else: the saved sign-in and its tokens stay in use
        // (Sign out is the route that removes them).
        app.MapPost("/api/mcp/servers/{id:guid}/oauth/cancel", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, McpOAuthService oauth, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                if (await store.GetConfigAsync(id, token) is not { } config) return ServerNotFound();
                Shared(config);
                if (!await oauth.CancelPendingAsync(id, null, token))
                    throw new McpException("no_pending_sign_in", $"No sign-in to MCP server '{config.Name}' is waiting.");
                var server = await store.GetServerAsync(id, token) ?? throw NotFound();
                return Results.Ok(new { server = (await views.ForRequestAsync(identity.User.Id, token)).Server(server) });
            })).RequireAdministrator();
        // The authorization server sends the signing-in person's browser here: a plain page, never a script. A top-level
        // navigation has no session-context header, so the session is proved by the cookie and the flow's own binding.
        // Any signed-in account may arrive, because on a per-account server every account signs in for itself; a flow
        // exists only for the session that started it, and a shared sign-in's tokens are stored only for an active
        // Administrator. A browser without a session is refused by authorization with a page instead of the API's JSON
        // (McpOAuthCallbackRefusal), and so is a User's that has no sign-in of its own for this state.
        app.MapGet(McpOAuthSettings.CallbackPath, async (HttpContext context, CurrentIdentity identity, McpStore store, AccountStore accounts,
            McpOAuthService oauth, CancellationToken token) =>
        {
            var query = context.Request.Query;
            string Single(string name) => query[name].Count == 1 ? query[name][0] ?? "" : "";
            try
            {
                var initiator = InitiatorOf(context, identity);
                if (identity.User.Role != AccountRoles.Administrator && !await oauth.OwnsFlowAsync(initiator, Single("state"), token))
                    return CallbackRefusedPage(context, signedIn: true);
                var serverId = await oauth.CompleteAsync(initiator, null, Single("state"), Single("code"),
                    Single("iss") is { Length: > 0 } iss ? iss : null, Single("error") is { Length: > 0 } error ? error : null,
                    Single("error_description"), token);
                var config = await store.GetConfigAsync(serverId, token);
                await AuditAsync(accounts, identity, config?.PerAccount == true ? "mcp.account_credential.sign_in" : "mcp.oauth.sign_in", serverId, token);
                var name = config?.Name ?? "the MCP server";
                return CallbackPage(context, StatusCodes.Status200OK, "Signed in", config?.PerAccount == true
                    ? $"Your account is signed in to {name}. You can close this tab."
                    : $"Harness is signed in to {name}. You can close this tab.");
            }
            catch (McpException failure)
            {
                return CallbackPage(context, failure.HttpStatus is 404 or 409 or 400 ? failure.HttpStatus : StatusCodes.Status502BadGateway,
                    "Sign-in failed", failure.Message);
            }
        }).WithMetadata(new NoSessionContextAttribute(), new McpOAuthCallbackPageAttribute());
        app.MapGet(McpOAuthSettings.ClientMetadataPath, async (HttpContext context, McpOAuthSettings settings, CancellationToken token) =>
        {
            if (settings.ClientMetadataUrl is not { } clientId) return Results.NotFound();
            var (redirect, unavailable) = await settings.RedirectAsync(token);
            if (redirect is null) return Results.Json(new { error = unavailable }, statusCode: StatusCodes.Status503ServiceUnavailable);
            context.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Json(new Dictionary<string, object>
            {
                ["client_id"] = clientId.AbsoluteUri,
                ["client_name"] = "Harness",
                ["redirect_uris"] = new[] { redirect.AbsoluteUri },
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
                ["token_endpoint_auth_method"] = "none",
                ["application_type"] = redirect.IsLoopback ? "native" : "web"
            });
        }).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapGet("/api/conversations/{id:guid}/mcp/elicitations/{elicitationId:guid}", async (Guid id, Guid elicitationId,
            HttpContext context, CurrentIdentity identity, McpElicitationService elicitations, CancellationToken token) =>
            await HandleAsync(context, async () => Results.Ok(new
            {
                id = elicitationId,
                status = await elicitations.ReadStatusAsync(identity.User.Id, id, elicitationId, token)
            })));
        app.MapPost("/api/conversations/{id:guid}/mcp/elicitations/{elicitationId:guid}", async (Guid id, Guid elicitationId,
            HttpContext context, CurrentIdentity identity, McpElicitationService elicitations, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["action", "content"]);
                var action = NullableString(body.RootElement, "action");
                JsonElement? content = body.RootElement.TryGetProperty("content", out var value) && value.ValueKind != JsonValueKind.Null
                    ? value.Clone() : null;
                var status = await elicitations.AnswerAsync(identity.User.Id, id, elicitationId, action, content, token);
                return Results.Ok(new { id = elicitationId, status });
            }));
    }

    // An account's own credential for a per-account server (docs/mcp.md#per-account-credentials): every role, the
    // caller's rows only (the owner is the session's, never a value from the request). The view is the consuming one:
    // a server's name and authentication kind, never its address. Each change closes only the caller's own session.
    private static void MapAccountCredentials(WebApplication app)
    {
        app.MapGet("/api/account/mcp-credentials", async (HttpContext context, CurrentIdentity identity, McpStore store,
            McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var view = await views.ForRequestAsync(identity.User.Id, token);
                return Results.Ok(new
                {
                    servers = (await store.ListServersAsync(token)).Where(server => server.Config.PerAccount).Select(view.AccountServer)
                });
            }));
        app.MapPut("/api/account/mcp-credentials/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            AccountStore accounts, McpConnectionManager connections, McpServerViews views, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["headers", "token", "expectedRevision"]);
                // The revision of the server the account saw (the account view's `revision`): a stale one stores nothing.
                if (!body.RootElement.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number
                    || !revision.TryGetInt64(out var expected) || expected <= 0)
                    throw McpException.InvalidField("expectedRevision", "expectedRevision is required.");
                await store.SaveAccountCredentialAsync(identity.User.Id, id, expected,
                    StringMap(body.RootElement, "headers", "headers", "headers must be an object of strings."),
                    NullableString(body.RootElement, "token"), token);
                // The fence comes first, as for a server change: the old credential's session must not stay open.
                await connections.CloseOwnerServerAsync(identity.User.Id, id);
                await AuditAsync(accounts, identity, "mcp.account_credential.save", id, token);
                // Connect once with it: the account's own session lists what this credential is offered (without that
                // listing none of the server's tools is), and the answer says at once whether the server accepted it.
                if (await store.GetConfigAsync(id, token) is { Enabled: true, PerAccount: true } config)
                    try { await connections.ReconnectAsync(config, identity.User.Id, token); }
                    catch (McpException) { /* The account's view below carries the session's status and reason. */ }
                return await AccountServerAsync(store, views, identity.User.Id, id, token);
            }));
        app.MapDelete("/api/account/mcp-credentials/{id:guid}", async (Guid id, HttpContext context, CurrentIdentity identity, McpStore store,
            AccountStore accounts, McpConnectionManager connections, McpOAuthService oauth, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                oauth.Cancel(id, identity.User.Id);
                var removed = await store.RemoveAccountCredentialAsync(identity.User.Id, id, token);
                await connections.CloseOwnerServerAsync(identity.User.Id, id);
                if (removed) await AuditAsync(accounts, identity, "mcp.account_credential.remove", id, token);
                return Results.NoContent();
            }));
        app.MapPost("/api/account/mcp-credentials/{id:guid}/oauth/start", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, McpOAuthService oauth, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await PerAccountAsync(store, id, token);
                if (!config.Enabled) throw new McpException("server_disabled", $"An Administrator switched MCP server '{config.Name}' off; it needs no sign-in now.");
                var started = await oauth.StartAsync(config, InitiatorOf(context, identity), token);
                var server = await store.GetServerAsync(id, token) ?? throw NotFound();
                return Results.Ok(new
                {
                    authorizationUrl = started.AuthorizationUrl?.AbsoluteUri,
                    flowId = started.FlowId,
                    expiresAt = started.ExpiresAt,
                    server = (await views.ForRequestAsync(identity.User.Id, token)).AccountServer(server)
                });
            }));
        // Ends the caller's own waiting sign-in and keeps the sign-in it already has (DELETE removes that).
        app.MapPost("/api/account/mcp-credentials/{id:guid}/oauth/cancel", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, McpOAuthService oauth, McpServerViews views, CancellationToken token) => await HandleAsync(context, async () =>
            {
                var config = await PerAccountAsync(store, id, token);
                if (!await oauth.CancelPendingAsync(id, identity.User.Id, token))
                    throw new McpException("no_pending_sign_in", $"No sign-in to MCP server '{config.Name}' is waiting.");
                return await AccountServerAsync(store, views, identity.User.Id, id, token);
            }));
        app.MapPost("/api/account/mcp-credentials/{id:guid}/oauth/complete", async (Guid id, HttpContext context, CurrentIdentity identity,
            McpStore store, AccountStore accounts, McpOAuthService oauth, McpServerViews views, CancellationToken token) =>
            await HandleAsync(context, async () =>
            {
                using var body = await ReadBodyAsync(context, token);
                Fields(body.RootElement, ["callbackUrl"]);
                var response = McpOAuthService.ParseCallbackUrl(NullableString(body.RootElement, "callbackUrl")
                    ?? throw Invalid("callbackUrl", "callbackUrl must be the pasted address."));
                await PerAccountAsync(store, id, token);
                await oauth.CompleteAsync(InitiatorOf(context, identity), id, response.State, response.Code, response.Issuer, response.Error,
                    response.ErrorDescription, token);
                await AuditAsync(accounts, identity, "mcp.account_credential.sign_in", id, token);
                return await AccountServerAsync(store, views, identity.User.Id, id, token);
            }));
    }

    // An owner whose own session has not listed a per-account server since its registry listing was last published gets
    // a new listing in the background; the view shown now is what that owner was offered so far.
    internal static McpSelectionStore.View Relisting(McpSelectionStore.View view, McpConnectionManager connections, Guid owner)
    {
        foreach (var server in view.Servers.Where(server => server.OwnListingStale)) connections.QueueOwnListing(server.ServerId, owner);
        return view;
    }

    private static async Task<McpServerConfig> PerAccountAsync(McpStore store, Guid id, CancellationToken token) =>
        await store.GetConfigAsync(id, token) is { PerAccount: true } config ? config
            : throw new McpException("server_not_found", "No MCP server with per-account credentials has this id.");

    private static async Task<IResult> AccountServerAsync(McpStore store, McpServerViews views, Guid owner, Guid id, CancellationToken token) =>
        await store.GetServerAsync(id, token) is { Config.PerAccount: true } server
            ? Results.Ok(new { server = (await views.ForRequestAsync(owner, token)).AccountServer(server) })
            : throw new McpException("server_not_found", "No MCP server with per-account credentials has this id.");

    // The shared sign-in routes belong to a shared credential; on a per-account server each account uses its own routes.
    private static McpServerConfig Shared(McpServerConfig config) => !config.PerAccount ? config
        : throw new McpException("per_account", $"MCP server '{config.Name}' uses per-account credentials: each account signs in for itself in Account → MCP servers.");

    /// <summary>
    /// A per-account server as the signed-in account sees it for its own credential: name, authentication kind, whether
    /// its own credential is stored (header names, or the sign-in's issuer, scope and expiry) and its own session's
    /// status. Never the server's address, another account's state or a credential value.
    /// </summary>
    internal static object AccountServerJson(McpServerRow server, Guid owner, McpAccountCredentialSummary? own, McpConnectionManager connections,
        McpOAuthService oauth, (Uri? Redirect, string? Unavailable) redirect)
    {
        var (status, error) = connections.ConsumerStatus(server, owner, own is not null);
        var pending = oauth.Pending(server.Config.Id, owner);
        return new
        {
            serverId = server.Config.Id,
            name = server.Config.Name,
            authKind = server.Config.AuthKind,
            enabled = server.Config.Enabled,
            // What a credential save names as expectedRevision: the server as this account saw it.
            revision = server.Config.Revision,
            credential = new
            {
                configured = own is not null,
                headerNames = own is not null && server.Config.AuthKind == McpAuthKinds.Headers ? own.HeaderNames : [],
                updatedAt = own?.UpdatedAt
            },
            oauth = server.Config.AuthKind != McpAuthKinds.OAuth ? null : new
            {
                signedIn = own is not null,
                issuer = own?.OAuthIssuer,
                scope = own?.OAuthScope,
                expiresAt = own?.OAuthExpiresAt,
                // Only whether sign-in can start: the callback address is the Administrator's configuration.
                unavailableReason = redirect.Redirect is null ? redirect.Unavailable : null,
                pendingFlow = pending is null ? null : new { flowId = pending.FlowId, expiresAt = pending.ExpiresAt },
                stepUpScope = connections.StepUpScope(server.Config, owner)
            },
            status = McpStatus.Wire(status),
            lastError = error
        };
    }

    /// <summary>
    /// The callback's page for a browser without a matching session. The refusal must not imply
    /// that a shared or a personal flow exists for this state. It explains what happened and
    /// the two ways on, the paste fallback in the session that started the sign-in or a new sign-in from this browser.
    /// Nothing ran: the flow is neither read nor used up, and the page repeats nothing from the address.
    /// </summary>
    internal static IResult CallbackRefusedPage(HttpContext context, bool signedIn) => CallbackPage(context,
        signedIn ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized,
        signedIn ? "Return to the session that started sign-in" : "Not signed in to Harness",
        (signedIn ? "This browser session has no matching MCP sign-in." : "Sign-in requires a Harness session.") + " Nothing was stored.",
        "If Harness is waiting in another window, copy this page’s full address and choose “Paste the address instead” in that window. "
            + "Keep the address private. The sign-in expires after ten minutes.",
        signedIn ? "If that window is gone, start the sign-in again in this browser."
            : "Otherwise sign in to Harness in this browser and start the sign-in again.",
        "For your own sign-in, open Account → MCP servers. An Administrator manages shared sign-ins under Settings → MCP servers.");

    // Every callback page: no scripts, never cached, and no referrer (the address carries the authorization response).
    private static IResult CallbackPage(HttpContext context, int status, string title, string message, params ReadOnlySpan<string> steps)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        // Self-contained like the session refusal page. The web proxy also blocks inline styles.
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; base-uri 'none'; form-action 'none'";
        var encoder = System.Text.Encodings.Web.HtmlEncoder.Default;
        var list = new StringBuilder();
        foreach (var step in steps) list.Append("<li>").Append(encoder.Encode(step)).Append("</li>");
        var html = $$$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark"><title>{{{encoder.Encode(title)}}} · Harness</title></head>
            <body><main><h1>{{{encoder.Encode(title)}}}</h1><p>{{{encoder.Encode(message)}}}</p>{{{(list.Length > 0 ? $"<ul>{list}</ul>" : "")}}}<p><a href="/">{{{(status == StatusCodes.Status401Unauthorized ? "Sign in to Harness" : "Back to Harness")}}}</a></p></main></body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);
    }

    private static async Task<McpServerConfig> RevisionAsync(HttpContext context, McpStore store, Guid id, CancellationToken token)
    {
        using var body = await ReadBodyAsync(context, token);
        Fields(body.RootElement, ["expectedRevision"]);
        if (!body.RootElement.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number
            || !revision.TryGetInt64(out var expected) || expected <= 0)
            throw McpException.InvalidField("expectedRevision", "expectedRevision is required.");
        var config = await store.GetConfigAsync(id, token) ?? throw NotFound();
        return config.Revision == expected ? config
            : throw new McpException("revision_conflict", "The MCP server changed. Reload it before testing or refreshing.");
    }

    private static async Task<IResult> ConnectionResultAsync(McpStore store, McpServerViews views, Guid viewer, Guid id,
        string? error, CancellationToken token)
    {
        var server = await store.GetServerAsync(id, token) ?? throw NotFound();
        return Results.Ok(new
        {
            server = (await views.ForRequestAsync(viewer, token)).Server(server),
            tools = (await store.ListToolsAsync(id, token) ?? []).Select(ToolJson),
            // Why the attempt failed, or null when it listed the server.
            error = error is null ? null : TextBounds.Ellipsize(error, 4_000)
        });
    }

    // The request's own session: the gate has already matched it to the live account.
    private static McpOAuthService.Initiator InitiatorOf(HttpContext context, CurrentIdentity identity) =>
        new(identity.User.Id, context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) && item is SessionAuthority authority
            ? authority.SessionId : throw new McpException("sign_in_stale", "This sign-in needs a browser session."));

    // Identifiers only: no configuration or credential value (spec 9.4).
    private static Task AuditAsync(AccountStore accounts, CurrentIdentity identity, string action, Guid serverId, CancellationToken token,
        object? detail = null) =>
        accounts.AuditAsync(identity.User.Id, action, null, "mcp_server", "applied", new { serverId, detail }, token);

    /// <summary>A server as the API returns it; <paramref name="redirect"/> is this request's resolved OAuth callback.</summary>
    /// <param name="ownCredential">On a per-account server: whether the viewing Administrator has entered their own credential (Test and Refresh use it).</param>
    internal static object ServerJson(McpServerRow server, Guid viewer, McpConnectionManager connections, McpOAuthService oauth,
        (Uri? Redirect, string? Unavailable) redirect, bool ownCredential = false)
    {
        var (status, error) = connections.Status(server, viewer);
        return new
        {
            id = server.Config.Id,
            name = server.Config.Name,
            url = server.Config.Url.AbsoluteUri,
            transport = server.Config.Transport,
            authKind = server.Config.AuthKind,
            credentialMode = server.Config.PerAccount ? McpCredentialModes.PerAccount : McpCredentialModes.Shared,
            // How many accounts have entered their own credential: a count, never who (null on a shared server).
            accountCredentials = server.Config.PerAccount ? new { count = server.AccountCredentialCount, own = ownCredential } : null,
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
            enabled = server.Config.Enabled,
            connectTimeoutSeconds = server.Config.ConnectTimeoutSeconds,
            callTimeoutSeconds = server.Config.CallTimeoutSeconds,
            resultModelBytes = server.Config.ResultModelBytes,
            status = McpStatus.Wire(status),
            lastError = error,
            lastCheckedAt = server.LastCheckedAt,
            protocolEra = server.Config.ProtocolEra,
            serverInfo = ServerInfoJson(server.ServerInfo),
            instructions = server.Instructions,
            offerPrompts = server.OfferPrompts,
            capabilities = CapabilitiesJson(server.Capabilities),
            promptCount = server.PromptCount,
            // Counts describe only an advertised resources capability (they are recorded just before it on a first connect).
            resources = server.ResourceCounts is { } counts && server.Capabilities?.Resources == true
                ? new { count = counts.Resources, templateCount = counts.Templates, complete = counts.Complete } : null,
            oauth = server.Config.AuthKind == McpAuthKinds.OAuth ? OAuthJson(server, viewer, connections, oauth, redirect) : null,
            revision = server.Config.Revision,
            createdAt = server.CreatedAt,
            updatedAt = server.UpdatedAt
        };
    }

    private static object? CapabilitiesJson(McpServerFeatures? features) => features is null ? null
        : new { prompts = features.Prompts, resources = features.Resources, completions = features.Completions };

    private static object OAuthJson(McpServerRow server, Guid viewer, McpConnectionManager connections, McpOAuthService oauth,
        (Uri? Redirect, string? Unavailable) redirect)
    {
        var pending = oauth.Pending(server.Config.Id);
        return new
        {
            signedIn = server.Credential.HasToken,
            issuer = server.Credential.HasToken ? server.Credential.OAuthIssuer : null,
            scope = server.Credential.HasToken ? server.Credential.OAuthScope : null,
            expiresAt = server.Credential.HasToken ? server.Credential.OAuthExpiresAt : null,
            redirectUri = redirect.Redirect?.AbsoluteUri,
            unavailableReason = redirect.Redirect is null ? redirect.Unavailable : null,
            pendingFlow = pending is null ? null : new { flowId = pending.FlowId, expiresAt = pending.ExpiresAt },
            stepUpScope = connections.StepUpScope(server.Config, viewer)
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
    /// A tool's pinned definition as the server advertised it (what an Administrator reviews and what a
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
            removedAt = tool.RemovedAt,
            kind = tool.Kind,
            awaitingApproval = !tool.Approved
        };
    }

    private static object PromptJson(McpStore.PromptRow prompt) => new
    {
        name = prompt.Name,
        title = prompt.Title,
        description = prompt.Description,
        arguments = prompt.Arguments.Select(argument => new
        {
            name = argument.Name,
            title = argument.Title,
            description = argument.Description,
            required = argument.Required
        }),
        commandName = prompt.CommandName,
        commandError = prompt.CommandError,
        firstSeenAt = prompt.FirstSeenAt,
        lastSeenAt = prompt.LastSeenAt,
        removedAt = prompt.RemovedAt
    };

    private static Guid ServerId(JsonElement body) =>
        body.TryGetProperty("serverId", out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? id : throw Invalid("serverId", "serverId must be an MCP server id.");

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
        // When a tool switched on now is offered; one switched off is refused at once.
        newToolsAt = view.ReachesRunningAgent ? "next_step" : "next_turn",
        servers = view.Servers.Select(server => new
        {
            serverId = server.ServerId,
            name = server.Name,
            status = McpStatus.Wire(server.Status),
            lastError = server.LastError,
            enabled = server.Enabled,
            // Status `disabled` because the server was removed, not because it is switched off.
            removed = server.Removed,
            credentialMode = server.PerAccount ? McpCredentialModes.PerAccount : McpCredentialModes.Shared,
            // On a per-account server: whether this account has entered its own credential (false: sign in under Account).
            ownCredential = server.PerAccount ? server.OwnCredential : (bool?)null,
            // What the account enters there: "sign_in" (oauth) or "credential" (a token or headers); null on a shared server.
            ownCredentialKind = server.OwnCredentialKind,
            capabilities = CapabilitiesJson(server.Capabilities),
            offerPrompts = server.OfferPrompts,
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
                unavailableReason = tool.UnavailableReason,
                kind = tool.Kind
            })
        }),
        totals = new { enabledTools = view.EnabledToolCount, tokenEstimate = view.TokenEstimate }
    };

    private static (long? Revision, McpServerInput Input) ParseServer(JsonElement value, bool update)
    {
        try
        {
            var fields = Fields(value, ["expectedRevision", "name", "url", "transport", "authKind", "allowPrivateNetwork",
                "trustAnnotations", "defaultEnabled", "enabled", "connectTimeoutSeconds", "callTimeoutSeconds", "resultModelBytes", "credential",
                "offerPrompts", "credentialMode"]);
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
                Fields(credentialValue, ["action", "headers", "token", "clientId", "clientSecret"], "credential");
                var headers = StringMap(credentialValue, "headers", "credential.headers", "credential.headers must be an object of strings.");
                credential = new(NullableString(credentialValue, "action", "credential.action") ?? "keep", headers,
                    NullableString(credentialValue, "token", "credential.token"),
                    NullableString(credentialValue, "clientId", "credential.clientId"),
                    NullableString(credentialValue, "clientSecret", "credential.clientSecret"));
            }
            return (revision, new(NullableString(value, "name"), NullableString(value, "url"), NullableString(value, "transport"),
                NullableString(value, "authKind"), NullableBool(value, "allowPrivateNetwork"), NullableBool(value, "trustAnnotations"),
                NullableBool(value, "defaultEnabled"), NullableInt(value, "connectTimeoutSeconds"), NullableInt(value, "callTimeoutSeconds"),
                NullableInt(value, "resultModelBytes"), credential, NullableBool(value, "offerPrompts"), NullableBool(value, "enabled"),
                NullableString(value, "credentialMode")));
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
            // 400 names the field at fault (a dotted path, or null for the request as a whole); `code` is the stable reason.
            return failure.HttpStatus == StatusCodes.Status400BadRequest
                ? Results.Json(new { error = failure.Message, code = failure.Code, field = failure.Field }, statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(new { error = failure.Message, code = failure.Code }, statusCode: failure.HttpStatus);
        }
    }

    private static async Task<JsonDocument> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()) throw Invalid(null, "Send a JSON object with Content-Type application/json.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaximumBodyBytes;
        await using var bounded = new BoundedReadStream(context.Request.Body, MaximumBodyBytes,
            () => Invalid(null, "The request body exceeds 64 KiB."), leaveOpen: true);
        JsonDocument body;
        try { body = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 8 }, token); }
        catch (JsonException) { throw Invalid(null, "The request body must be one JSON object."); }
        if (!JsonEscapes.HasUnpairedSurrogate(body.RootElement.GetRawText())) return body;
        body.Dispose();
        throw Invalid(null, "The request body must contain valid Unicode.");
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

    // An optional object of strings (each at most maximumLength); a repeated name keeps the last value.
    private static Dictionary<string, string>? StringMap(JsonElement value, string name, string path, string error,
        int maximumLength = int.MaxValue)
    {
        if (!value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        if (field.ValueKind != JsonValueKind.Object) throw Invalid(path, error);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in field.EnumerateObject())
            map[item.Name] = item.Value.ValueKind == JsonValueKind.String && item.Value.GetString()!.Length <= maximumLength
                ? item.Value.GetString()! : throw Invalid(path, error);
        return map;
    }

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

/// <summary>
/// Builds API server views for one request: the OAuth callback is resolved once per request (it may
/// read the managed HTTPS hostname). Sign-in is also unavailable while the credential key cannot be
/// used, since its tokens could not be stored: the view then carries no callback and that reason.
/// </summary>
internal sealed class McpServerViews(McpConnectionManager connections, McpOAuthService oauth, McpOAuthSettings settings, McpStore store)
{
    /// <param name="own">The viewer's own credentials for per-account servers, by server.</param>
    internal sealed class Request(Guid viewer, McpConnectionManager connections, McpOAuthService oauth, (Uri? Redirect, string? Unavailable) redirect,
        IReadOnlyDictionary<Guid, McpAccountCredentialSummary> own)
    {
        internal object Server(McpServerRow row) =>
            McpEndpoints.ServerJson(row, viewer, connections, oauth, redirect, own.ContainsKey(row.Config.Id));

        internal object AccountServer(McpServerRow row) =>
            McpEndpoints.AccountServerJson(row, viewer, own.GetValueOrDefault(row.Config.Id), connections, oauth, redirect);
    }

    internal async Task<Request> ForRequestAsync(Guid viewer, CancellationToken token) => new(viewer, connections, oauth,
        store.CredentialStorageUnavailable() is { } storage ? (null, storage) : await settings.RedirectAsync(token),
        await store.ListAccountCredentialsAsync(viewer, token));
}

/// <summary>Marks the OAuth callback: the one route whose authorization refusal is a page for a person, not the API's JSON.</summary>
internal sealed class McpOAuthCallbackPageAttribute : Attribute;

/// <summary>
/// How an authorization refusal is written. Every route keeps the framework's behaviour (the session scheme's JSON
/// refusals); the OAuth callback, which an authorization server sends a person's browser to, gets
/// <see cref="McpEndpoints.CallbackRefusedPage"/> with the same status. The decision itself is the policy's: nothing
/// is allowed here that it refused.
/// </summary>
internal sealed class McpOAuthCallbackRefusal : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler framework = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult) =>
        authorizeResult.Succeeded || context.GetEndpoint()?.Metadata.GetMetadata<McpOAuthCallbackPageAttribute>() is null
            ? framework.HandleAsync(next, context, policy, authorizeResult)
            : McpEndpoints.CallbackRefusedPage(context, signedIn: authorizeResult.Forbidden).ExecuteAsync(context);
}
