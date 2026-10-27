using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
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

/// <param name="ListsChanged">Called when the server reports that its tool or prompt list changed.</param>
internal sealed record McpConnectRequest(McpServerConfig Server, McpStaticCredential? Credential,
    string? PinnedProtocolVersion, Func<ValueTask> ListsChanged);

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
    Task<McpCallResult> CallToolAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress, CancellationToken token);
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
    internal static bool IsUnauthorized(Exception exception) =>
        exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
        || exception.InnerException is { } inner && IsUnauthorized(inner);
}

/// <summary>
/// The only Harness code that touches the official C# SDK (<c>ModelContextProtocol.Core</c>, pinned
/// in Harness.Server.csproj). It connects over the guarded <see cref="McpHttp"/> client with the
/// SDK's dual-era negotiation (2026-07-28 <c>server/discover</c>, falling back to the
/// <c>initialize</c> handshake and, for <c>auto</c>, to legacy HTTP+SSE) and maps lists, calls and
/// results to Harness records. Harness advertises no client capabilities: sampling, roots and
/// logging are never offered, and elicitation (M2) plugs into <see cref="ClientOptions"/>; OAuth (M2)
/// plugs into <see cref="TransportOptions"/> as the SDK's <c>ClientOAuthOptions</c> with its
/// authorization callback and token cache. The SDK logs nothing: its diagnostics could include
/// request data.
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
        var http = McpHttp.Create(request.Server.AllowPrivateNetwork, timeout, policy);
        try
        {
            var transport = new HttpClientTransport(TransportOptions(request, timeout), http, NullLoggerFactory.Instance);
            var session = new SdkSession(http);
            session.Client = await McpClient.CreateAsync(transport, ClientOptions(request, timeout), NullLoggerFactory.Instance, token);
            session.StartListening(request.ListsChanged);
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
        };
    }

    private static McpClientOptions ClientOptions(McpConnectRequest request, TimeSpan timeout) => new()
    {
        ClientInfo = ClientInfo,
        Capabilities = new ClientCapabilities(),
        ProtocolVersion = request.PinnedProtocolVersion,
        InitializationTimeout = timeout,
        Handlers = new McpClientHandlers
        {
            NotificationHandlers =
            [
                new(NotificationMethods.ToolListChangedNotification, async (_, _) => await request.ListsChanged()),
                new(NotificationMethods.PromptListChangedNotification, async (_, _) => await request.ListsChanged())
            ]
        }
    };

    private sealed class SdkSession(HttpClient http) : IMcpSession
    {
        private readonly CancellationTokenSource listening = new();
        private Task? listener;
        internal McpClient Client { get; set; } = null!;

        public string? ProtocolVersion => Client.NegotiatedProtocolVersion;

        public JsonElement? ServerInfo => Client.ServerInfo is { } info
            ? JsonSerializer.SerializeToElement(new { name = info.Name, version = info.Version, title = info.Title }) : null;

        public string? Instructions => Client.ServerInstructions;

        public Task Completion => Client.Completion;

        public McpServerFeatures Features => new(Client.ServerCapabilities.Prompts is not null,
            Client.ServerCapabilities.Resources is not null, Client.ServerCapabilities.Completions is not null);

        // On 2026-07-28 list changes arrive only on a subscriptions/listen stream; legacy sessions
        // deliver them on their own stream to the notification handlers above.
        internal void StartListening(Func<ValueTask> listsChanged)
        {
            var tools = Client.ServerCapabilities.Tools?.ListChanged == true;
            var prompts = Client.ServerCapabilities.Prompts?.ListChanged == true;
            if (Client.NegotiatedProtocolVersion != "2026-07-28" || !tools && !prompts) return;
            var parameters = JsonSerializer.SerializeToNode(new SubscriptionsListenRequestParams
            {
                Notifications = new() { ToolsListChanged = tools ? true : null, PromptsListChanged = prompts ? true : null }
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

        public async Task<IReadOnlyList<McpAdvertisedTool>> ListToolsAsync(CancellationToken token)
        {
            var tools = await Client.ListToolsAsync(cancellationToken: token);
            return tools.Select(tool => tool.ProtocolTool).Select(tool => new McpAdvertisedTool(tool.Name, tool.Title,
                tool.Description, tool.InputSchema, tool.OutputSchema,
                tool.Annotations is null ? null : JsonSerializer.SerializeToElement(tool.Annotations, McpJsonUtilities.DefaultOptions)))
                .ToArray();
        }

        // Sent through the client's request path (MRTR retries and x-mcp-header mirroring stay the
        // SDK's) with a Harness request ID, so a cancelled call on a legacy session can be named in
        // notifications/cancelled: the SDK only closes the Streamable HTTP response stream there.
        public async Task<McpCallResult> CallToolAsync(string name, JsonElement arguments, IProgress<McpProgress>? progress,
            CancellationToken token)
        {
            var id = new RequestId("harness-" + Guid.NewGuid().ToString("N"));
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
            var result = await RequestAsync<CallToolResult>(id, RequestMethods.ToolsCall, parameters, token);
            return new(result.Content.Select(Map).ToArray(), result.StructuredContent, result.IsError == true);
        }

        // Every request goes through the client's request path with a Harness request ID, so a
        // cancelled request on a legacy session can be named in notifications/cancelled.
        private async Task<TResult> RequestAsync<TResult>(RequestId id, string method, JsonObject parameters, CancellationToken token)
            where TResult : class
        {
            using var cancellation = Client.NegotiatedProtocolVersion == "2026-07-28"
                ? default : token.Register(() => _ = SendCancelledAsync(id));
            var response = await Client.SendRequestAsync(new JsonRpcRequest { Id = id, Method = method, Params = parameters }, token);
            return response.Result?.Deserialize<TResult>(McpJsonUtilities.DefaultOptions)
                ?? throw new McpProtocolException($"The MCP server returned an empty {method} result.", McpErrorCode.InternalError);
        }

        private Task<TResult> RequestAsync<TResult>(string method, JsonObject parameters, CancellationToken token) where TResult : class =>
            RequestAsync<TResult>(new RequestId("harness-" + Guid.NewGuid().ToString("N")), method, parameters, token);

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

        public async Task<McpPage<McpResource>> ListResourcesAsync(string? cursor, CancellationToken token)
        {
            var result = await RequestAsync<ListResourcesResult>(RequestMethods.ResourcesList, Page(cursor), token);
            return new(result.Resources.Select(resource => new McpResource(resource.Uri, resource.Name, resource.Title,
                resource.Description, resource.MimeType, resource.Size)).ToArray(), result.NextCursor);
        }

        public async Task<McpPage<McpResourceTemplate>> ListResourceTemplatesAsync(string? cursor, CancellationToken token)
        {
            var result = await RequestAsync<ListResourceTemplatesResult>(RequestMethods.ResourcesTemplatesList, Page(cursor), token);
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
