using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ImageViewUnsupportedExecutorFailsBeforeReadingFile()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var result = await request.OrderedToolCallback!(new(new("unsupported-view", ImageViewTool.Name,
                    "{\"path\":\"does-not-exist.png\"}"), []), token);
                Assert.False(result.Success);
                Assert.Null(result.Image);
                Assert.Contains("No image was read or sent", result.Content);
                return new HarnessTurnResult("image-thread", "image-turn", "Image viewing unavailable.", null, [],
                    new(null, null, null), HarnessFinishReason.Completed);
            });
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task ImageViewDeliversPixelsButPersistsOnlyReceipt()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var workspace = Workspace(fixture);
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.AgentId);
            await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "view-test.png"), GeneratedImageSanitizerTests.CreatePng(false));
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var result = await request.OrderedToolCallback!(new(new("view-test", ImageViewTool.Name,
                    "{\"path\":\"view-test.png\"}"), []), token);
                Assert.True(result.Success);
                Assert.StartsWith("data:image/png;base64,", result.Image!.DataUrl);
                Assert.DoesNotContain("base64", result.Content);
                return new HarnessTurnResult("image-thread", "image-turn", "Visual observations recorded.", null, [],
                    new(null, null, null), HarnessFinishReason.Completed);
            }, supportsImageToolResults: true);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='image_view'", connection);
            command.Parameters.AddWithValue("run", fixture.RunId);
            var receipt = Assert.IsType<string>(await command.ExecuteScalarAsync());
            Assert.DoesNotContain("base64", receipt);
            using var document = JsonDocument.Parse(receipt);
            Assert.Equal("view-test.png", document.RootElement.GetProperty("workspace_path").GetString());
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }
}
