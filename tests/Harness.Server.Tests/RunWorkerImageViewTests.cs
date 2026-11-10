using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerImageViewCases
    {
        [PostgreSqlFact]
        public async Task DeferredImageViewSuppliesNextStepOnlyAndDoesNotPersistPixels()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "fixture.png"),
                    GeneratedImageSanitizerTests.CreatePng(false));
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    step++;
                    if (step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("view", MediaViewTool.Name, "{\"path\":\"fixture.png\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    if (step == 2)
                    {
                        Assert.Single(request.Messages, message => message.Image is not null);
                        Assert.Equal("user", JsonSerializer.SerializeToElement(OpenAiChatMessageTranslator.Translate(request.Messages)).EnumerateArray().Last().GetProperty("role").GetString());
                        return Task.FromResult(new HarnessTurnResult(null, null, "Visual observations.", null,
                            [new("files", FileTools.ListName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    Assert.Equal(3, step);
                    Assert.All(request.Messages, message => Assert.Null(message.Image));
                    Assert.Contains(request.Messages, message => message.Content == "Visual observations.");
                    return Task.FromResult(new HarnessTurnResult(null, null, "Finished inspecting.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed));
                }, supportsImageToolResults: true);
                var metrics = new RuntimeStatusPromptMetrics();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                Assert.Equal(3, step);
                Assert.Equal(1, metrics.ImageCountCalls);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                Assert.DoesNotContain("base64", Assert.IsType<string>(await command.ExecuteScalarAsync()));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ImageViewUnsupportedExecutorFailsBeforeReadingFile()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("unsupported-view", MediaViewTool.Name,
                        "{\"path\":\"does-not-exist.png\"}"), []), token);
                    Assert.False(result.Success);
                    Assert.Null(result.Image);
                    Assert.Contains("No media was read or sent", result.Content);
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
                var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "view-test.png"), GeneratedImageSanitizerTests.CreatePng(false));
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("view-test", MediaViewTool.Name,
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
                await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                var receipt = Assert.IsType<string>(await command.ExecuteScalarAsync());
                Assert.DoesNotContain("base64", receipt);
                using var document = JsonDocument.Parse(receipt);
                Assert.Equal("view-test.png", document.RootElement.GetProperty("workspace_path").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
