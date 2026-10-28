namespace Harness.Server.Tests;

// Protocol tests drive one connection directly. Production startup, initialization
// and failed-start quarantine belong to CodexAppServerConnectionHost.
internal static class CodexTestConnections
{
    internal static async Task<CodexAppServerConnection> ConnectAsync(
        this CodexAppServerClient client,
        CodexAppServerLaunchOptions options,
        CodexAppServerProtocol.ClientInfo clientInfo,
        TimeSpan? initializeTimeout = null,
        CancellationToken cancellationToken = default,
        CodexAppServerProtocol.InitializeCapabilities? capabilities = null)
    {
        var connection = client.CreateConnection(options);
        try
        {
            await CodexAppServerClient.InitializeConnectionAsync(
                connection, clientInfo, initializeTimeout, cancellationToken, capabilities);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
