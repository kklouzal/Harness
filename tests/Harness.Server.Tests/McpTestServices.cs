using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Harness.Server.Tests;

/// <summary>MCP services wired as the application wires them, for tests that construct them directly.</summary>
internal static class McpTestServices
{
    internal static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value))).Build();

    internal static McpConnectionManager Connections(McpStore store, IMcpClientFactory factory, McpOAuthSettings? settings = null) =>
        new(store, factory, TimeProvider.System, NullLogger<McpConnectionManager>.Instance,
            settings ?? new McpOAuthSettings(Configuration()), new McpOAuthRefreshGates());

    internal static McpElicitationService Elicitations(McpStore store, AssistantDeltaBroadcaster? broadcaster = null,
        TimeSpan? timeout = null, params IMcpElicitationObserver[] observers)
        => new(Configuration(), store, broadcaster ?? new AssistantDeltaBroadcaster(), observers, NullLogger<McpElicitationService>.Instance)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };

    internal static McpToolExecutor Executor(McpStore store, McpConnectionManager connections, McpElicitationService? elicitations = null) =>
        new(store, connections, elicitations ?? Elicitations(store));
}
