using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task DeferredVideoViewSuppliesNextStepOnlyAndDoesNotPersistVideoBytes()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var workspace = Workspace(fixture);
            await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.AgentId), "fixture.mp4"),
                MediaViewVideoTests.ClipBytes("mp4"));
            var step = 0;
            var executor = new DelegateTurnExecutor((_, request, _) =>
            {
                step++;
                if (step == 1)
                    return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                        [new("view", MediaViewTool.Name, "{\"path\":\"fixture.mp4\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                if (step == 2)
                {
                    Assert.Single(request.Messages, message => message.Video is not null);
                    Assert.Equal("user", JsonSerializer.SerializeToElement(OpenAiChatMessageTranslator.Translate(request.Messages)).EnumerateArray().Last().GetProperty("role").GetString());
                    return Task.FromResult(new HarnessTurnResult(null, null, "Visual observations.", null,
                        [new("files", FileTools.ListName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                }
                Assert.Equal(3, step);
                Assert.All(request.Messages, message => Assert.Null(message.Video));
                Assert.Contains(request.Messages, message => message.Content == "Visual observations.");
                return Task.FromResult(new HarnessTurnResult(null, null, "Finished inspecting.", null, [],
                    new(null, null, null), HarnessFinishReason.Completed));
            }, supportsVideoToolResults: true);
            var metrics = new RuntimeStatusPromptMetrics();
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
            Assert.Equal(3, step);
            Assert.Equal(1, metrics.VideoCountCalls);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
            command.Parameters.AddWithValue("run", fixture.RunId);
            Assert.DoesNotContain("base64", Assert.IsType<string>(await command.ExecuteScalarAsync()));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task VideoViewUnsupportedExecutorFailsBeforeReadingFile()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var result = await request.OrderedToolCallback!(new(new("unsupported-view", MediaViewTool.Name,
                    "{\"path\":\"does-not-exist.mp4\"}"), []), token);
                Assert.False(result.Success);
                Assert.Null(result.Video);
                Assert.Contains("No media was read or sent", result.Content);
                return new HarnessTurnResult("video-thread", "video-turn", "Video viewing unavailable.", null, [],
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
    public async Task VideoViewDeliversNativeBytesButPersistsOnlyReceipt()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var workspace = Workspace(fixture);
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.AgentId);
            await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "view-test.mp4"), MediaViewVideoTests.ClipBytes("mp4"));
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var result = await request.OrderedToolCallback!(new(new("view-test", MediaViewTool.Name,
                    "{\"path\":\"view-test.mp4\"}"), []), token);
                Assert.True(result.Success);
                Assert.StartsWith("data:video/mp4;base64,", result.Video!.DataUrl);
                Assert.DoesNotContain("base64", result.Content);
                return new HarnessTurnResult("video-thread", "video-turn", "Visual observations recorded.", null, [],
                    new(null, null, null), HarnessFinishReason.Completed);
            }, supportsVideoToolResults: true);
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
            Assert.Equal("view-test.mp4", document.RootElement.GetProperty("workspace_path").GetString());
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }
}
