using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Harness.Server.Tests;

public enum McpEra { July2026, November2025, LegacySse }

/// <summary>
/// An in-process MCP server hosted with the SDK's own server package on a loopback Kestrel port:
/// a 2026-07-28 stateless server, a 2025-11-25 stateful (initialize-handshake) server, or a legacy
/// HTTP+SSE-only server. Tools, results and listing pages are test-controlled; prompts, resources and
/// completions are served (and advertised as capabilities) only when the test asks for them.
/// </summary>
internal sealed class McpReferenceServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly object sync = new();
    private List<Tool> tools = [];

    private McpReferenceServer(WebApplication app, Uri baseAddress, McpEra era)
    {
        this.app = app;
        BaseAddress = baseAddress;
        ServerEra = era;
    }

    internal Uri BaseAddress { get; }
    internal McpEra ServerEra { get; }
    // The configured endpoint: the Streamable HTTP endpoint, or the SSE endpoint for the legacy server.
    internal Uri Url => new(BaseAddress, ServerEra == McpEra.LegacySse ? "mcp/sse" : "mcp");
    internal int PageSize { get; set; } = 2;
    internal ConcurrentQueue<IHeaderDictionary> RequestHeaders { get; } = new();
    internal ConcurrentQueue<string> CalledTools { get; } = new();
    // JSON-RPC methods of the POST bodies received (requests and notifications).
    internal ConcurrentQueue<string> Methods { get; } = new();
    internal ConcurrentBag<McpServer> Sessions { get; } = [];
    // Default: echo the arguments as text.
    internal Func<CallToolRequestParams, RequestContext<CallToolRequestParams>, CancellationToken, ValueTask<CallToolResult>> Call { get; set; } =
        (request, _, _) => ValueTask.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(request.Arguments) }]
        });

    internal IReadOnlyList<Tool> Tools
    {
        get { lock (sync) return tools; }
        set { lock (sync) tools = [.. value]; }
    }

    private List<Prompt> prompts = [];
    private List<Resource> resources = [];
    private List<ResourceTemplate> templates = [];

    internal IReadOnlyList<Prompt> Prompts
    {
        get { lock (sync) return prompts; }
        set { lock (sync) prompts = [.. value]; }
    }

    internal IReadOnlyList<Resource> Resources
    {
        get { lock (sync) return resources; }
        set { lock (sync) resources = [.. value]; }
    }

    internal IReadOnlyList<ResourceTemplate> ResourceTemplates
    {
        get { lock (sync) return templates; }
        set { lock (sync) templates = [.. value]; }
    }

    // When set, a session's own resource listing; the handlers below publish the session they serve.
    internal Func<string?, IReadOnlyList<Resource>>? ResourcesForSession { get; set; }
    private readonly AsyncLocal<string?> servingSession = new();
    internal string? ServingSession => servingSession.Value;

    internal ConcurrentQueue<GetPromptRequestParams> PromptRequests { get; } = new();
    internal ConcurrentQueue<string> ReadUris { get; } = new();
    internal ConcurrentQueue<CompleteRequestParams> CompleteRequests { get; } = new();

    // Default: one user message echoing the arguments.
    internal Func<GetPromptRequestParams, CancellationToken, ValueTask<GetPromptResult>> GetPrompt { get; set; } =
        (request, _) => ValueTask.FromResult(new GetPromptResult
        {
            Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = JsonSerializer.Serialize(request.Arguments) } }]
        });

    // Default: the resource's URI as its text.
    internal Func<string, CancellationToken, ValueTask<ReadResourceResult>> ReadResource { get; set; } =
        (uri, _) => ValueTask.FromResult(new ReadResourceResult
        {
            Contents = [new TextResourceContents { Uri = uri, MimeType = "text/plain", Text = "contents of " + uri }]
        });

    // Default: three values starting with what was typed.
    internal Func<CompleteRequestParams, CancellationToken, ValueTask<CompleteResult>> Complete { get; set; } =
        (request, _) => ValueTask.FromResult(new CompleteResult
        {
            Completion = new() { Values = [.. Enumerable.Range(1, 3).Select(index => request.Argument.Value + index)], Total = 3, HasMore = false }
        });

    internal static Prompt Prompt(string name, params (string Name, bool Required)[] arguments) => new()
    {
        Name = name,
        Description = $"Prompt {name}.",
        Arguments = [.. arguments.Select(argument => new PromptArgument
        {
            Name = argument.Name, Description = $"The {argument.Name}.", Required = argument.Required
        })]
    };

    // One page of a test-controlled list; the cursor is the next start index.
    private ListPage<T> Page<T>(IReadOnlyList<T> all, string? cursor)
    {
        var start = int.TryParse(cursor, out var index) ? index : 0;
        var page = all.Skip(start).Take(PageSize).ToList();
        return new(page, start + page.Count < all.Count ? (start + page.Count).ToString() : null);
    }

    private sealed record ListPage<T>(List<T> Items, string? NextCursor);

    internal static Tool Tool(string name, string schema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
        string? description = null, bool? readOnly = null) => new()
        {
            Name = name,
            Description = description ?? $"Tool {name}.",
            InputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
            Annotations = readOnly is null ? null : new ToolAnnotations { ReadOnlyHint = readOnly }
        };

    /// <summary>
    /// Middleware that answers one JSON-RPC method with <paramref name="outcome"/> (a raw <c>"result":…</c> or
    /// <c>"error":…</c> member), for what the SDK's own server would not send.
    /// </summary>
    internal static Action<WebApplication> Answering(string method, string outcome) => app => app.Use(async (context, next) =>
    {
        if (HttpMethods.IsPost(context.Request.Method))
        {
            context.Request.EnableBuffering();
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            context.Request.Body.Position = 0;
            if (body.RootElement.TryGetProperty("method", out var asked) && asked.GetString() == method)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    "{\"jsonrpc\":\"2.0\",\"id\":" + body.RootElement.GetProperty("id").GetRawText() + "," + outcome + "}");
                return;
            }
        }
        await next(context);
    });

    /// <param name="tools">False: a server that declares no tools and does not know <c>tools/list</c>.</param>
    internal static async Task<McpReferenceServer> StartAsync(McpEra era, string? instructions = null,
        Action<WebApplication>? configure = null, IPAddress? address = null, bool prompts = false, bool resources = false,
        bool completions = false, bool listen = false, bool tools = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(address ?? IPAddress.Loopback, 0));
        McpReferenceServer? server = null;
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = $"reference-{era}", Version = "1.2.3" };
            options.ProtocolVersion = era switch
            {
                McpEra.July2026 => "2026-07-28",
                McpEra.November2025 => "2025-11-25",
                _ => null
            };
            options.ServerInstructions = instructions;
            options.Capabilities = new()
            {
                Tools = tools ? new() { ListChanged = true } : null,
                Prompts = prompts ? new() { ListChanged = true } : null,
                Resources = resources ? new() : null,
                Completions = completions ? new() : null
            };
            if (prompts)
            {
                options.Handlers.ListPromptsHandler = (context, _) =>
                {
                    server!.Sessions.Add(context.Server);
                    var page = server!.Page(server.Prompts, context.Params?.Cursor);
                    return ValueTask.FromResult(new ListPromptsResult { Prompts = page.Items, NextCursor = page.NextCursor });
                };
                options.Handlers.GetPromptHandler = async (context, token) =>
                {
                    server!.PromptRequests.Enqueue(context.Params!);
                    return await server.GetPrompt(context.Params!, token);
                };
            }
            if (resources)
            {
                options.Handlers.ListResourcesHandler = (context, _) =>
                {
                    var page = server!.Page(server.ResourcesForSession?.Invoke(context.Server.SessionId) ?? server.Resources, context.Params?.Cursor);
                    return ValueTask.FromResult(new ListResourcesResult { Resources = page.Items, NextCursor = page.NextCursor });
                };
                options.Handlers.ListResourceTemplatesHandler = (context, _) =>
                {
                    var page = server!.Page(server.ResourceTemplates, context.Params?.Cursor);
                    return ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = page.Items, NextCursor = page.NextCursor });
                };
                options.Handlers.ReadResourceHandler = async (context, token) =>
                {
                    server!.ReadUris.Enqueue(context.Params!.Uri);
                    server.servingSession.Value = context.Server.SessionId;
                    return await server.ReadResource(context.Params.Uri, token);
                };
            }
            if (completions)
                options.Handlers.CompleteHandler = async (context, token) =>
                {
                    server!.CompleteRequests.Enqueue(context.Params!);
                    server.servingSession.Value = context.Server.SessionId;
                    return await server.Complete(context.Params!, token);
                };
            // A stateless 2026-07-28 server pushes list changes only on a subscriptions/listen stream, and the SDK
            // announces listChanged in server/discover only when a handler owns that stream.
            if (listen)
                options.Handlers.SubscriptionsListenHandler = async (context, token) =>
                {
                    var listener = new Listener(context.Server, context.JsonRpcRequest.Id);
                    await listener.SendAsync(NotificationMethods.SubscriptionsAcknowledgedNotification,
                        JsonSerializer.SerializeToNode(new SubscriptionsAcknowledgedNotificationParams
                        {
                            Notifications = new() { ToolsListChanged = context.Params?.Notifications?.ToolsListChanged }
                        }, McpJsonUtilities.DefaultOptions)!.AsObject(), token);
                    server!.Listeners.Enqueue(listener);
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { }
                    return new EmptyResult();
                };
            if (!tools) return;
            options.Handlers.ListToolsHandler = (context, _) =>
            {
                server!.Sessions.Add(context.Server);
                var all = server.Tools;
                var start = int.TryParse(context.Params?.Cursor, out var cursor) ? cursor : 0;
                var page = all.Skip(start).Take(server.PageSize).ToList();
                return ValueTask.FromResult(new ListToolsResult
                {
                    Tools = page,
                    NextCursor = start + page.Count < all.Count ? (start + page.Count).ToString() : null
                });
            };
            options.Handlers.CallToolHandler = async (context, token) =>
            {
                server!.CalledTools.Enqueue(context.Params!.Name);
                server.Sessions.Add(context.Server);
                return await server.Call(context.Params, context, token);
            };
        }).WithHttpTransport(options =>
        {
            options.SessionMode = era == McpEra.July2026 ? HttpServerSessionMode.Stateless : HttpServerSessionMode.Stateful;
#pragma warning disable MCP9004 // The legacy SSE transport is exactly what this fixture serves.
            if (era == McpEra.LegacySse) options.EnableLegacySse = true;
#pragma warning restore MCP9004
        });
        var built = builder.Build();
        built.Use(async (context, next) =>
        {
            server!.RequestHeaders.Enqueue(new HeaderDictionary(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value)));
            if (HttpMethods.IsPost(context.Request.Method))
            {
                context.Request.EnableBuffering();
                try
                {
                    using var body = await JsonDocument.ParseAsync(context.Request.Body);
                    if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("method", out var method))
                        server.Methods.Enqueue(method.GetString()!);
                }
                catch (JsonException) { }
                context.Request.Body.Position = 0;
            }
            await next(context);
        });
        configure?.Invoke(built);
        built.MapMcp("/mcp");
        await built.StartAsync();
        var bound = built.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        // A wildcard listener is reached through loopback.
        bound = bound.Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal).Replace("://[::]:", "://127.0.0.1:", StringComparison.Ordinal);
        server = new McpReferenceServer(built, new Uri(bound.TrimEnd('/') + "/"), era);
        return server;
    }

    // A held subscriptions/listen request: its notifications travel on the request's own response stream,
    // tagged with the request's id.
    internal sealed record Listener(McpServer Server, RequestId Id)
    {
        internal Task SendAsync(string method, JsonObject parameters, CancellationToken token)
        {
            parameters["_meta"] = new JsonObject { [MetaKeys.SubscriptionId] = JsonSerializer.SerializeToNode(Id, McpJsonUtilities.DefaultOptions) };
            return Server.SendMessageAsync(new JsonRpcNotification { Method = method, Params = parameters }, token);
        }
    }

    internal ConcurrentQueue<Listener> Listeners { get; } = new();

    /// <summary>Notifies every held 2026-07-28 listen stream that the tool list changed.</summary>
    internal async Task NotifyListenersAsync()
    {
        foreach (var listener in Listeners)
            await listener.SendAsync(NotificationMethods.ToolListChangedNotification, [], CancellationToken.None);
    }

    /// <summary>Notifies connected legacy sessions that the tool list changed.</summary>
    internal async Task NotifyToolsChangedAsync()
    {
        foreach (var session in Sessions.Distinct())
        {
            try { await session.SendNotificationAsync(NotificationMethods.ToolListChangedNotification); }
            catch (Exception) { }
        }
    }

    /// <summary>Notifies one session that the tool list changed.</summary>
    internal Task NotifyToolsChangedAsync(string sessionId) =>
        Sessions.First(session => session.SessionId == sessionId).SendNotificationAsync(NotificationMethods.ToolListChangedNotification);

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
