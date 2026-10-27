using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Harness.Server.Tests;

public enum McpEra { July2026, November2025, LegacySse }

/// <summary>
/// An in-process MCP server hosted with the SDK's own server package on a loopback Kestrel port:
/// a 2026-07-28 stateless server, a 2025-11-25 stateful (initialize-handshake) server, or a legacy
/// HTTP+SSE-only server. Tools, results and listing pages are test-controlled.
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

    internal static Tool Tool(string name, string schema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
        string? description = null, bool? readOnly = null) => new()
        {
            Name = name,
            Description = description ?? $"Tool {name}.",
            InputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
            Annotations = readOnly is null ? null : new ToolAnnotations { ReadOnlyHint = readOnly }
        };

    internal static async Task<McpReferenceServer> StartAsync(McpEra era, string? instructions = null,
        Action<WebApplication>? configure = null, IPAddress? address = null)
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
            options.Capabilities = new() { Tools = new() { ListChanged = true } };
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

    /// <summary>Notifies connected legacy sessions that the tool list changed.</summary>
    internal async Task NotifyToolsChangedAsync()
    {
        foreach (var session in Sessions.Distinct())
        {
            try { await session.SendNotificationAsync(NotificationMethods.ToolListChangedNotification); }
            catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
