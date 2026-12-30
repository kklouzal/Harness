using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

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

    /// <summary>The target of a call in a conversation that has the tool on, for tests of what happens after that check.</summary>
    internal static async Task<McpStore.CallTarget?> SwitchedOnTargetAsync(this McpToolExecutor executor, Guid owner, McpToolBinding binding,
        CancellationToken token) =>
        await executor.TargetAsync(owner, Guid.Empty, binding, token) is { } target ? target with { ServerOn = true, ToolOn = true } : null;

    /// <summary>An in-process reference server's configuration for adapter tests (its ids are never read).</summary>
    internal static McpServerConfig ReferenceConfig(Uri url, bool allowPrivate = true, string transport = McpTransports.Auto,
        string auth = McpAuthKinds.None, int callTimeout = 120) =>
        new(Guid.NewGuid(), "ref", url, transport, auth, allowPrivate, false, false, 10, callTimeout, 32_768, null, 1);

    /// <summary>Test teardown only, as the schema owner: production never deletes a server, it retires one.</summary>
    internal static async Task RemoveServerAsync(string connectionString, string name)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            DELETE FROM mcp_conversation_servers WHERE server_id IN (SELECT id FROM mcp_servers WHERE name=@name);
            DELETE FROM mcp_elicitations WHERE server_id IN (SELECT id FROM mcp_servers WHERE name=@name);
            DELETE FROM mcp_servers WHERE name=@name;
            """, connection);
        command.Parameters.AddWithValue("name", name);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A connection through the production SDK adapter.</summary>
    internal static Task<IMcpSession> ConnectAsync(McpServerConfig config, McpStaticCredential? credential = null,
        McpHttp.AddressPolicy? policy = null, Func<ValueTask>? changed = null, McpOAuthOptions? oauth = null,
        TimeSpan? initializationTimeout = null) =>
        new McpSdkClientFactory(policy ?? McpHttp.AddressPolicy.Production).ConnectAsync(
            new(config, credential, null, changed ?? (() => ValueTask.CompletedTask), oauth, initializationTimeout),
            TestContext.Current.CancellationToken);

    /// <summary>The application with a test credential key (MCP credentials are always stored encrypted).</summary>
    internal static DatabaseApplicationFactory ApiFactory(string connectionString, CurrentUser owner, string? root = null,
        Action<IServiceCollection>? configureServices = null) =>
        new(connectionString, owner, root, services =>
        {
            services.RemoveAll<CredentialProtector>();
            services.AddSingleton(new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            configureServices?.Invoke(services);
        });

    /// <summary>The response body as JSON (default when empty), after asserting its status.</summary>
    internal static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }
}
