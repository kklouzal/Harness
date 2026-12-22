using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

/// <summary>One content block of an MCP tool result, independent of the SDK.</summary>
/// <param name="Type">text, image, audio, resource_link or resource.</param>
internal sealed record McpContentItem(string Type, string? Text = null, byte[]? Data = null, string? MimeType = null,
    string? Uri = null, string? Name = null, string? Title = null, string? Description = null, long? Size = null);

internal sealed record McpCallResult(IReadOnlyList<McpContentItem> Content, JsonElement? StructuredContent, bool IsError);

internal sealed record McpProgress(double Progress, double? Total, string? Message);

/// <summary>One page of a paginated MCP listing; <see cref="NextCursor"/> is the server's opaque cursor.</summary>
internal sealed record McpPage<T>(IReadOnlyList<T> Items, string? NextCursor);

internal sealed record McpPromptArgument(string Name, string? Title, string? Description, bool Required);

/// <summary>A prompt as the server lists it (docs/mcp.md#prompts).</summary>
internal sealed record McpAdvertisedPrompt(string Name, string? Title, string? Description, IReadOnlyList<McpPromptArgument> Arguments);

/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
internal sealed record McpPromptMessage(string Role, McpContentItem Content);

internal sealed record McpPromptResult(string? Description, IReadOnlyList<McpPromptMessage> Messages);

internal sealed record McpResource(string Uri, string Name, string? Title, string? Description, string? MimeType, long? Size);

internal sealed record McpResourceTemplate(string UriTemplate, string Name, string? Title, string? Description, string? MimeType);

/// <summary>What a completion request completes: a prompt argument or a resource-template variable.</summary>
/// <param name="Type"><c>prompt</c> (Value is the prompt name) or <c>resource_template</c> (Value is the URI template).</param>
internal sealed record McpCompletionReference(string Type, string Value);

internal sealed record McpCompletion(IReadOnlyList<string> Values, int? Total, bool HasMore);

/// <param name="ListsChanged">Called when the server reports that its tool list changed. Null for a session that acts
/// on no list change (an owner's consuming session: only the discovery session re-lists), which then registers no handlers and
/// opens no 2026-07-28 <c>subscriptions/listen</c> stream, so it holds no second connection to the server.</param>
/// <param name="OAuth">The OAuth hooks of an <c>oauth</c> server's connection, else null.</param>
/// <param name="InitializationTimeout">The whole connect budget, including an interactive sign-in;
/// null uses the server's connect timeout.</param>
internal sealed record McpConnectRequest(McpServerConfig Server, McpStaticCredential? Credential,
    string? PinnedProtocolVersion, Func<ValueTask>? ListsChanged, McpOAuthOptions? OAuth = null,
    TimeSpan? InitializationTimeout = null);

/// <summary>
/// One connection's OAuth hooks (docs/mcp.md#oauth), mapped by the adapter to the SDK's
/// <c>ClientOAuthOptions</c>: the SDK runs discovery (RFC 9728, RFC 8414/OIDC with exact issuer
/// match), client registration, PKCE S256, the RFC 8707 resource, state and RFC 9207 issuer
/// validation, refresh and step-up; Harness supplies the redirect, the client identity, the token
/// cache, the browser step and scope additions.
/// </summary>
/// <param name="Client">The client an Administrator pre-registered for the server; null lets the SDK use CIMD or registration.</param>
/// <param name="ClientMetadataUrl">The CIMD document URL, used only when the authorization server supports it.</param>
/// <param name="Authorize">The browser step: receives the authorization URL and returns the redirect's
/// code, state and iss.</param>
/// <param name="SelectScopes">Adjusts the SDK's scope choice (step-up scopes remembered by Harness).</param>
internal sealed record McpOAuthOptions(Uri RedirectUri, McpOAuthClient? Client, Uri? ClientMetadataUrl, IMcpTokenCache Tokens,
    Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> Authorize,
    Func<IReadOnlyCollection<string>?, IEnumerable<string>?> SelectScopes);

/// <summary>The SDK's browser step: the authorization URL and the redirect it registered.</summary>
internal sealed record McpAuthorizationRequest(Uri AuthorizationUrl, Uri RedirectUri);

/// <summary>The authorization response's parameters; the SDK checks state and iss before redeeming the code.</summary>
internal sealed record McpAuthorizationResponse(string Code, string State, string? Issuer)
{
    public override string ToString() => "McpAuthorizationResponse { Code = [redacted] }";
}

/// <summary>A connection's view of its server's stored OAuth tokens. Implementations are safe for concurrent use.</summary>
internal interface IMcpTokenCache
{
    ValueTask<McpOAuthTokens?> GetAsync(CancellationToken token);
    ValueTask StoreAsync(McpOAuthTokens tokens, CancellationToken token);
}

/// <summary>A server's request for user input, independent of the SDK (docs/mcp.md#elicitation).</summary>
/// <param name="RequestedSchema">Form mode: the requested schema as sent; Harness validates it.</param>
internal sealed record McpElicitationRequest(string Mode, string Message, JsonElement? RequestedSchema, string? Url);

/// <param name="Action">accept, decline or cancel.</param>
internal sealed record McpElicitationResponse(string Action, IReadOnlyDictionary<string, JsonElement>? Content = null)
{
    internal static readonly McpElicitationResponse Decline = new("decline");
    internal static readonly McpElicitationResponse Cancel = new("cancel");
}

/// <summary>Answers the elicitations of one tool call.</summary>
internal interface IMcpElicitor
{
    Task<McpElicitationResponse> ElicitAsync(McpElicitationRequest request, CancellationToken token);
}

/// <summary>A live connection to one MCP server.</summary>
internal interface IMcpSession : IAsyncDisposable
{
    string? ProtocolVersion { get; }
    JsonElement? ServerInfo { get; }
    string? Instructions { get; }
    /// <summary>Completes when the connection ends (server close, network failure or disposal).</summary>
    Task Completion { get; }
    /// <summary>The prompts, resources and completions capabilities the server advertised.</summary>
    McpServerFeatures Features { get; }
    Task<IReadOnlyList<McpAdvertisedTool>> ListToolsAsync(CancellationToken token);
    Task<McpCallResult> CallToolAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress, IMcpElicitor? elicitor,
        CancellationToken token);
    Task<McpPage<McpAdvertisedPrompt>> ListPromptsAsync(string? cursor, CancellationToken token);
    Task<McpPromptResult> GetPromptAsync(string name, IReadOnlyDictionary<string, string> arguments, CancellationToken token);
    Task<McpPage<McpResource>> ListResourcesAsync(string? cursor, CancellationToken token);
    Task<McpPage<McpResourceTemplate>> ListResourceTemplatesAsync(string? cursor, CancellationToken token);
    /// <summary>The contents of one resource, each a <c>resource</c> item with its text or bytes.</summary>
    Task<IReadOnlyList<McpContentItem>> ReadResourceAsync(string uri, CancellationToken token);
    Task<McpCompletion> CompleteAsync(McpCompletionReference reference, string argument, string value,
        IReadOnlyDictionary<string, string>? context, CancellationToken token);
}

internal interface IMcpClientFactory
{
    Task<IMcpSession> ConnectAsync(McpConnectRequest request, CancellationToken token);
}

/// <summary>Classifies a failure from the SDK or its transport without exposing SDK types.</summary>
internal static class McpFailure
{
    internal static bool IsProtocolError(Exception exception) => exception is McpProtocolException;

    /// <summary>The sign-in the connection needed, when a non-interactive OAuth connection stopped at the browser step.</summary>
    internal static McpSignInRequiredException? SignInRequired(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
            if (cause is McpSignInRequiredException required) return required;
        return null;
    }
    internal static bool IsUnauthorized(Exception exception) =>
        exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
        || exception.InnerException is { } inner && IsUnauthorized(inner);
}

/// <summary>
/// The only Harness code that touches the official C# SDK (<c>ModelContextProtocol.Core</c>, pinned
/// in Harness.Server.csproj). It connects over the guarded <see cref="McpHttp"/> client with the
/// SDK's dual-era negotiation (2026-07-28 <c>server/discover</c>, falling back to the
/// <c>initialize</c> handshake and, for <c>auto</c>, to legacy HTTP+SSE) and maps lists, calls and
/// results to Harness records. The only client capability is elicitation (form and URL), answered by
/// the calling tool's <see cref="IMcpElicitor"/>; sampling, roots and logging are never offered.
/// OAuth servers get the SDK's <c>ClientOAuthOptions</c> built from <see cref="McpOAuthOptions"/>.
/// The SDK logs nothing: its diagnostics could include request data.
/// </summary>
internal sealed class McpSdkClientFactory(McpHttp.AddressPolicy policy) : IMcpClientFactory
{
    private static readonly Implementation ClientInfo = new()
    {
        Name = "harness",
        Version = typeof(McpSdkClientFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0] ?? "1.0.0"
    };

    public async Task<IMcpSession> ConnectAsync(McpConnectRequest request, CancellationToken token)
    {
        var timeout = TimeSpan.FromSeconds(request.Server.ConnectTimeoutSeconds);
        var http = McpHttp.Create(request.Server.AllowPrivateNetwork, timeout, policy, request.Server.Url,
            request.Credential?.Headers.Keys.ToArray() ?? []);
        try
        {
            var transport = new HttpClientTransport(TransportOptions(request, timeout), http, NullLoggerFactory.Instance);
            var session = new SdkSession(http);
            session.Client = await McpClient.CreateAsync(transport, ClientOptions(request, request.InitializationTimeout ?? timeout, session),
                NullLoggerFactory.Instance, token);
            if (request.ListsChanged is not null) session.StartListening();
            return session;
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    // Static headers and the bearer token travel only as request headers on this connection.
    private static HttpClientTransportOptions TransportOptions(McpConnectRequest request, TimeSpan timeout)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Credential is { } credential)
        {
            foreach (var (name, value) in credential.Headers) headers[name] = value;
            if (request.Server.AuthKind == McpAuthKinds.Bearer && credential.Token is { } bearer) headers["Authorization"] = "Bearer " + bearer;
        }
        return new HttpClientTransportOptions
        {
            Endpoint = request.Server.Url,
            Name = request.Server.Name,
            TransportMode = request.Server.Transport switch
            {
                McpTransports.StreamableHttp => HttpTransportMode.StreamableHttp,
                McpTransports.Sse => HttpTransportMode.Sse,
                _ => HttpTransportMode.AutoDetect
            },
            ConnectionTimeout = timeout,
            AdditionalHeaders = headers,
            OAuth = request.OAuth is { } oauth ? OAuthOptions(oauth) : null
        };
    }

    // The SDK's default selector takes the first authorization server the resource lists and
    // requires that server's metadata issuer to equal it exactly.
    private static ClientOAuthOptions OAuthOptions(McpOAuthOptions oauth) => new()
    {
        RedirectUri = oauth.RedirectUri,
        ClientId = oauth.Client?.ClientId,
        ClientSecret = oauth.Client?.ClientSecret,
        ClientMetadataDocumentUri = oauth.ClientMetadataUrl,
        DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "Harness" },
        TokenCache = new TokenCacheBridge(oauth.Tokens),
        ScopeSelector = scopes => oauth.SelectScopes(scopes),
        AuthorizationCallbackHandler = async (context, token) =>
        {
            var response = await oauth.Authorize(new(context.AuthorizationUri, context.RedirectUri), token);
            return new AuthorizationResult { Code = response.Code, State = response.State, Iss = response.Issuer };
        }
    };

    // Elicitation (form and URL) is the only client capability: sampling, roots and logging are
    // never offered.
    private static McpClientOptions ClientOptions(McpConnectRequest request, TimeSpan timeout, SdkSession session) => new()
    {
        ClientInfo = ClientInfo,
        Capabilities = new ClientCapabilities
        {
            Elicitation = new ElicitationCapability { Form = new FormElicitationCapability(), Url = new UrlElicitationCapability() }
        },
        ProtocolVersion = request.PinnedProtocolVersion,
        InitializationTimeout = timeout,
        Handlers = new McpClientHandlers
        {
            NotificationHandlers = request.ListsChanged is { } changed
                // Prompts wait for an Administrator's next listing (docs/mcp.md#pinning-and-review), so their changes are not asked for.
                ? [new(NotificationMethods.ToolListChangedNotification, async (_, _) => await changed())]
                : [],
            ElicitationHandler = session.ElicitAsync
        }
    };

    private sealed class TokenCacheBridge(IMcpTokenCache tokens) : ITokenCache
    {
        public async ValueTask StoreTokensAsync(TokenContainer value, CancellationToken token) =>
            await tokens.StoreAsync(new McpOAuthTokens(value.AccessToken, value.TokenType, value.RefreshToken, value.ExpiresIn,
                value.Scope, value.ObtainedAt, value.ClientId, value.ClientSecret, value.TokenEndpointAuthMethod,
                value.AuthorizationServer), token);

        public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken token) =>
            await tokens.GetAsync(token) is { } value
                ? new TokenContainer
                {
                    AccessToken = value.AccessToken,
                    TokenType = value.TokenType,
                    RefreshToken = value.RefreshToken,
                    ExpiresIn = value.ExpiresIn,
                    Scope = value.Scope,
                    ObtainedAt = value.ObtainedAt,
                    ClientId = value.ClientId,
                    ClientSecret = value.ClientSecret,
                    TokenEndpointAuthMethod = value.TokenEndpointAuthMethod,
                    AuthorizationServer = value.AuthorizationServer
                }
                : null;
    }

    private sealed class SdkSession(HttpClient http) : IMcpSession
    {
        // The elicitor of the tool call whose request flow is running: 2026-07-28 input requests are
        // resolved inside that call's request (MRTR), so the call is known exactly.
        private static readonly AsyncLocal<IMcpElicitor?> CurrentElicitor = new();
        private readonly CancellationTokenSource listening = new();
        // Every request in flight on this connection (calls, listings, reads, prompts, completions),
        // with the calling tool's elicitor or null.
        private readonly ConcurrentDictionary<Guid, IMcpElicitor?> inFlight = new();
        private Task? listener;
        internal McpClient Client { get; set; } = null!;

        // Legacy sessions send elicitation/create as a server request that names no client request,
        // so it is attributed to the connection's only request in flight when that is a tool call with
        // an elicitor; with none, several (another conversation's read or prompt on the same owner's
        // connection included) or one without an elicitor it is declined (an unrelated or ambiguous
        // request never reaches a user).
        internal async ValueTask<ElicitResult> ElicitAsync(ElicitRequestParams? request, CancellationToken token)
        {
            if (request is null) return new ElicitResult { Action = "decline" };
            var elicitor = CurrentElicitor.Value;
            if (elicitor is null)
            {
                var requests = inFlight.Values.Take(2).ToArray();
                if (requests is not [{ } only]) return new ElicitResult { Action = "decline" };
                elicitor = only;
            }
            var schema = request.RequestedSchema is { } requested
                ? JsonSerializer.SerializeToElement(requested, McpJsonUtilities.DefaultOptions) : (JsonElement?)null;
            var response = await elicitor.ElicitAsync(new(request.Mode, request.Message, schema, request.Url), token);
            return new ElicitResult
            {
                Action = response.Action,
                Content = response.Content is null ? null : new Dictionary<string, JsonElement>(response.Content)
            };
        }

        public string? ProtocolVersion => Client.NegotiatedProtocolVersion;

        // Third-party text kept for display (the API shows at most 256 characters of each), so it is stored
        // bounded and persistable.
        public JsonElement? ServerInfo => Client.ServerInfo is { } info
            ? JsonSerializer.SerializeToElement(new { name = Info(info.Name), version = Info(info.Version), title = info.Title is null ? null : Info(info.Title) })
            : null;

        private static string Info(string? text) => TextBounds.Ellipsize(TextBounds.Repair(text ?? ""), 256);

        public string? Instructions => Client.ServerInstructions;

        public Task Completion => Client.Completion;

        public McpServerFeatures Features => new(Client.ServerCapabilities.Prompts is not null,
            Client.ServerCapabilities.Resources is not null, Client.ServerCapabilities.Completions is not null);

        // On 2026-07-28 list changes arrive only on a subscriptions/listen stream; legacy sessions
        // deliver them on their own stream to the notification handler above.
        internal void StartListening()
        {
            if (Client.NegotiatedProtocolVersion != "2026-07-28" || Client.ServerCapabilities.Tools?.ListChanged != true) return;
            var parameters = JsonSerializer.SerializeToNode(new SubscriptionsListenRequestParams
            {
                Notifications = new() { ToolsListChanged = true }
            }, McpJsonUtilities.DefaultOptions);
            listener = Task.Run(async () =>
            {
                try
                {
                    await Client.SendRequestAsync(new JsonRpcRequest { Method = RequestMethods.SubscriptionsListen, Params = parameters },
                        listening.Token);
                }
                catch (Exception) when (listening.IsCancellationRequested) { }
                catch (Exception)
                {
                    // Best effort: without the stream, every connect and refresh still re-lists.
                }
            });
        }

        // The tools the SDK knows for x-mcp-header mirroring on calls, as of the last listing (one listing at a time).
        private readonly SemaphoreSlim listing = new(1, 1);
        private HashSet<string> known = new(StringComparer.Ordinal);

        // The SDK's listing follows cursors without a bound, so the pages are read here: at most one tool
        // more than Harness records (the store reports the cut), over at most as many pages (an honest
        // listing has a tool per page; a server that pages without end is cut, and the connect timeout
        // bounds the time). Each listed tool is registered with the SDK as its own listing would
        // (AddKnownTools runs the same x-mcp-header validation, and a tool it rejects is left out), and
        // tools no longer listed are forgotten.
        public async Task<IReadOnlyList<McpAdvertisedTool>> ListToolsAsync(CancellationToken token)
        {
            const int maximum = McpStore.MaxToolsPerServer + 1;
            await listing.WaitAsync(token);
            var request = Guid.NewGuid();
            inFlight[request] = null;
            try { return Advertised(await ListAsync(maximum, token)); }
            finally
            {
                inFlight.TryRemove(request, out _);
                listing.Release();
            }
        }

        private async Task<List<Tool>> ListAsync(int maximum, CancellationToken token)
        {
            var tools = new List<Tool>();
            string? cursor = null;
            for (var page = 0; page < maximum && tools.Count < maximum; page++)
            {
                ListToolsResult result;
                try { result = await Client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, token); }
                // A server that only offers prompts or resources declares no tools and may not know the method.
                catch (McpProtocolException) when (cursor is null && Client.ServerCapabilities.Tools is null) { break; }
                foreach (var tool in result.Tools.Take(maximum - tools.Count))
                {
                    try { Client.AddKnownTools([tool]); }
                    catch (ArgumentException) { continue; }
                    tools.Add(tool);
                }
                if (result.NextCursor is null || result.NextCursor == cursor) break;
                cursor = result.NextCursor;
            }
            var listed = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            Client.RemoveKnownTools(known.Where(name => !listed.Contains(name)).ToArray());
            known = listed;
            return tools;
        }

        private static McpAdvertisedTool[] Advertised(List<Tool> tools) =>
            tools.Select(tool => new McpAdvertisedTool(tool.Name, tool.Title,
                tool.Description, tool.InputSchema, tool.OutputSchema,
                tool.Annotations is null ? null : JsonSerializer.SerializeToElement(tool.Annotations, McpJsonUtilities.DefaultOptions)))
                .ToArray();

        // Sent through the client's request path (MRTR retries and x-mcp-header mirroring stay the
        // SDK's) with a Harness request ID, so a cancelled call on a legacy session can be named in
        // notifications/cancelled: the SDK only closes the Streamable HTTP response stream there.
        public async Task<McpCallResult> CallToolAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress,
            IMcpElicitor? elicitor, CancellationToken token)
        {
            CurrentElicitor.Value = elicitor;
            try { return await CallAsync(name, arguments, progress, elicitor, token); }
            finally { CurrentElicitor.Value = null; }
        }

        private async Task<McpCallResult> CallAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress,
            IMcpElicitor? elicitor, CancellationToken token)
        {
            var progressToken = Guid.NewGuid().ToString("N");
            var parameters = new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(arguments.GetRawText()) };
            if (progress is not null) parameters["_meta"] = new JsonObject { ["progressToken"] = progressToken };
            await using var listener = progress is null ? null : Client.RegisterNotificationHandler(
                NotificationMethods.ProgressNotification, (notification, _) =>
                {
                    if (notification.Params?.Deserialize<ProgressNotificationParams>(McpJsonUtilities.DefaultOptions) is { } update
                        && update.ProgressToken.ToString() == progressToken)
                        progress.Report(new(update.Progress.Progress, update.Progress.Total, update.Progress.Message));
                    return default;
                });
            var result = await RequestAsync<CallToolResult>(RequestMethods.ToolsCall, parameters, token, elicitor);
            return new(result.Content.Select(Map).ToArray(), result.StructuredContent, result.IsError == true);
        }

        // Every request goes through the client's request path with a Harness request ID, so a
        // cancelled request on a legacy session can be named in notifications/cancelled.
        // A tool call passes its elicitor, which a legacy elicitation/create may be attributed to.
        private async Task<TResult> RequestAsync<TResult>(string method, JsonObject parameters, CancellationToken token,
            IMcpElicitor? elicitor = null) where TResult : class
        {
            var request = Guid.NewGuid();
            var id = new RequestId("harness-" + request.ToString("N"));
            using var cancellation = Client.NegotiatedProtocolVersion == "2026-07-28"
                ? default : token.Register(() => _ = SendCancelledAsync(id));
            var challenge = McpHttp.ChallengeObservation.Begin();
            inFlight[request] = elicitor;
            JsonRpcResponse response;
            try { response = await Client.SendRequestAsync(new JsonRpcRequest { Id = id, Method = method, Params = parameters }, token); }
            catch (ModelContextProtocol.McpException failure) when (McpFailure.SignInRequired(failure) is null
                && challenge.InsufficientScope is { } scope)
            {
                // The SDK steps up once per connection; a later insufficient_scope refusal (the same
                // scope again) is still a refusal: the server did not run the request.
                throw new McpSignInRequiredException(scope.Length > 0 ? scope : null, stepUp: true);
            }
            finally { inFlight.TryRemove(request, out _); }
            return response.Result?.Deserialize<TResult>(McpJsonUtilities.DefaultOptions)
                ?? throw new McpProtocolException($"The MCP server returned an empty {method} result.", McpErrorCode.InternalError);
        }

        private static JsonObject Page(string? cursor) => cursor is null ? [] : new JsonObject { ["cursor"] = cursor };

        public async Task<McpPage<McpAdvertisedPrompt>> ListPromptsAsync(string? cursor, CancellationToken token)
        {
            var result = await RequestAsync<ListPromptsResult>(RequestMethods.PromptsList, Page(cursor), token);
            return new(result.Prompts.Select(prompt => new McpAdvertisedPrompt(prompt.Name, prompt.Title, prompt.Description,
                (prompt.Arguments ?? []).Select(argument => new McpPromptArgument(argument.Name, argument.Title, argument.Description,
                    argument.Required == true)).ToArray())).ToArray(), result.NextCursor);
        }

        public async Task<McpPromptResult> GetPromptAsync(string name, IReadOnlyDictionary<string, string> arguments, CancellationToken token)
        {
            var values = new JsonObject();
            foreach (var (key, value) in arguments) values[key] = value;
            var result = await RequestAsync<GetPromptResult>(RequestMethods.PromptsGet,
                new JsonObject { ["name"] = name, ["arguments"] = values }, token);
            return new(result.Description, result.Messages.Select(message =>
                new McpPromptMessage(message.Role == Role.Assistant ? "assistant" : "user", Map(message.Content))).ToArray());
        }

        // The resources capability covers both listings, but a server may implement only one of them: the method it
        // does not know lists nothing.
        public async Task<McpPage<McpResource>> ListResourcesAsync(string? cursor, CancellationToken token)
        {
            ListResourcesResult result;
            try { result = await RequestAsync<ListResourcesResult>(RequestMethods.ResourcesList, Page(cursor), token); }
            catch (McpProtocolException failure) when (failure.ErrorCode == McpErrorCode.MethodNotFound) { return new([], null); }
            return new(result.Resources.Select(resource => new McpResource(resource.Uri, resource.Name, resource.Title,
                resource.Description, resource.MimeType, resource.Size)).ToArray(), result.NextCursor);
        }

        public async Task<McpPage<McpResourceTemplate>> ListResourceTemplatesAsync(string? cursor, CancellationToken token)
        {
            ListResourceTemplatesResult result;
            try { result = await RequestAsync<ListResourceTemplatesResult>(RequestMethods.ResourcesTemplatesList, Page(cursor), token); }
            catch (McpProtocolException failure) when (failure.ErrorCode == McpErrorCode.MethodNotFound) { return new([], null); }
            return new(result.ResourceTemplates.Select(template => new McpResourceTemplate(template.UriTemplate, template.Name,
                template.Title, template.Description, template.MimeType)).ToArray(), result.NextCursor);
        }

        public async Task<IReadOnlyList<McpContentItem>> ReadResourceAsync(string uri, CancellationToken token)
        {
            var result = await RequestAsync<ReadResourceResult>(RequestMethods.ResourcesRead, new JsonObject { ["uri"] = uri }, token);
            return result.Contents.Select(Contents).ToArray();
        }

        public async Task<McpCompletion> CompleteAsync(McpCompletionReference reference, string argument, string value,
            IReadOnlyDictionary<string, string>? context, CancellationToken token)
        {
            var parameters = new JsonObject
            {
                ["ref"] = reference.Type == "prompt"
                    ? new JsonObject { ["type"] = "ref/prompt", ["name"] = reference.Value }
                    : new JsonObject { ["type"] = "ref/resource", ["uri"] = reference.Value },
                ["argument"] = new JsonObject { ["name"] = argument, ["value"] = value }
            };
            if (context is { Count: > 0 })
            {
                var arguments = new JsonObject();
                foreach (var (key, item) in context) arguments[key] = item;
                parameters["context"] = new JsonObject { ["arguments"] = arguments };
            }
            var result = await RequestAsync<CompleteResult>(RequestMethods.CompletionComplete, parameters, token);
            return new(result.Completion.Values.ToArray(), result.Completion.Total, result.Completion.HasMore == true);
        }

        private async Task SendCancelledAsync(RequestId id)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Client.SendMessageAsync(new JsonRpcNotification
                {
                    Method = NotificationMethods.CancelledNotification,
                    Params = JsonSerializer.SerializeToNode(new CancelledNotificationParams { RequestId = id, Reason = "Cancelled by Harness." },
                        McpJsonUtilities.DefaultOptions)
                }, timeout.Token);
            }
            catch (Exception)
            {
                // Best effort: the server may already have finished or the connection may be gone.
            }
        }

        private static McpContentItem Map(ContentBlock block) => block switch
        {
            TextContentBlock text => new("text", Text: text.Text),
            ImageContentBlock image => new("image", Data: image.DecodedData.ToArray(), MimeType: image.MimeType),
            AudioContentBlock audio => new("audio", Data: audio.DecodedData.ToArray(), MimeType: audio.MimeType),
            ResourceLinkBlock link => new("resource_link", Uri: link.Uri, Name: link.Name, Title: link.Title,
                Description: link.Description, MimeType: link.MimeType, Size: link.Size),
            EmbeddedResourceBlock embedded => Contents(embedded.Resource),
            _ => new(block.Type, Text: $"[unsupported MCP content type '{TextBounds.BoundDiagnostic(block.Type, 40)}']")
        };

        private static McpContentItem Contents(ResourceContents contents) => contents switch
        {
            TextResourceContents text => new("resource", Text: text.Text, Uri: text.Uri, MimeType: text.MimeType),
            BlobResourceContents blob => new("resource", Data: blob.DecodedData.ToArray(), Uri: blob.Uri, MimeType: blob.MimeType),
            _ => new("resource", Text: "[unsupported MCP resource contents]", Uri: contents.Uri, MimeType: contents.MimeType)
        };

        public async ValueTask DisposeAsync()
        {
            await listening.CancelAsync();
            try
            {
                if (Client is not null) await Client.DisposeAsync();
                if (listener is not null) await listener;
            }
            finally
            {
                listening.Dispose();
                http.Dispose();
            }
        }
    }
}
