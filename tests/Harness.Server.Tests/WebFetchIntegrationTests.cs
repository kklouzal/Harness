using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task ExerciseWebFetch(bool inline, bool blocked)
    {
        var fixture = await CreateFixture();
        await using var server = new WebFetchServiceTests.HttpFixture();
        server.Route("/page", WebFetchServiceTests.HttpFixture.Ok("text/html", "<main><h1>Fetched</h1><p>Body text.</p></main>"));
        using var fetch = WebFetchServiceTests.FixtureOnly(server);
        try
        {
            var arguments = JsonSerializer.Serialize(new
            {
                url = blocked ? "http://169.254.169.254/latest/meta-data/" : $"http://docs.test:{server.Port}/page"
            });
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var turns = 0;
            var initialUsers = 0;
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                turns++;
                Assert.Single(request.Tools!, tool => tool.Name == WebFetchTool.Name);
                if (turns == 1)
                {
                    initialUsers = request.Messages.Count(message => message.Kind == HarnessMessageKind.User);
                    if (!inline) return new(null, null, null, null,
                        [new("fetch-call", WebFetchTool.Name, arguments)], new(null, null, null), HarnessFinishReason.ToolCalls);
                    var result = await request.OrderedToolCallback!(new(new("fetch-call", WebFetchTool.Name, arguments), []), token);
                    Assert.Equal(!blocked, result.Success);
                    AssertFetchPayload(result.Content, blocked);
                }
                else
                {
                    Assert.False(inline);
                    Assert.Equal(initialUsers, request.Messages.Count(message => message.Kind == HarnessMessageKind.User));
                    var tool = Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId == "fetch-call");
                    AssertFetchPayload(tool.Content!, blocked);
                }
                return new(null, null, blocked ? "The address was refused." : "Read the page.", null,
                    [], new(null, null, null), HarnessFinishReason.Completed);
            }, providerType: claim.ProviderType);
            await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor, new WebMetrics(),
                inline ? ProviderCapabilities.Chat | ProviderCapabilities.InlineToolExecution : ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), webFetch: fetch);
            Assert.Equal(inline ? 1 : 2, turns);
            Assert.Equal(blocked ? 0 : 1, server.Connections);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT status,provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='web_fetch'", connection);
            command.Parameters.AddWithValue("run", fixture.RunId);
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(blocked ? "execution_failed" : "succeeded", reader.GetString(0));
            AssertFetchPayload(reader.GetString(1), blocked);
            Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
            await reader.DisposeAsync();
            await using var terminal = new NpgsqlCommand("SELECT status FROM runs WHERE id=@run", connection);
            terminal.Parameters.AddWithValue("run", fixture.RunId);
            Assert.Equal("succeeded", await terminal.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    private static void AssertFetchPayload(string content, bool blocked)
    {
        using var json = JsonDocument.Parse(content);
        if (blocked)
        {
            Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
            Assert.Equal("blocked_destination", json.RootElement.GetProperty("code").GetString());
        }
        else Assert.Equal("# Fetched\n\nBody text.", json.RootElement.GetProperty("content").GetString());
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class WebFetchIntegrationCases
    {
        [PostgreSqlFact]
        public Task DeferredWebFetchReturnsPairedPageContent() => ExerciseWebFetch(inline: false, blocked: false);

        [PostgreSqlFact]
        public Task DeferredWebFetchRefusalIsAToolResultNotANewUserMessage() => ExerciseWebFetch(inline: false, blocked: true);

        [PostgreSqlFact]
        public Task InlineWebFetchReturnsSuccessfulCallbackContent() => ExerciseWebFetch(inline: true, blocked: false);

        [PostgreSqlFact]
        public Task InlineWebFetchRefusalPreservesTheFailedCallbackFlag() => ExerciseWebFetch(inline: true, blocked: true);
    }
}
