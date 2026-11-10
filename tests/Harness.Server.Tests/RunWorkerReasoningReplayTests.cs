using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class ReasoningReplayExecutor(IProviderTurnExecutor inner) : IProviderTurnExecutor
    {
        public string ProviderType => inner.ProviderType;
        public bool SupportsImageToolResults => inner.SupportsImageToolResults;
        public bool SupportsVideoToolResults => inner.SupportsVideoToolResults;
        public async Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken token) =>
            (await inner.GetModelSupportAsync(provider, token)) with { ReplayPolicy = ProviderReasoningReplayPolicy.Preserve };
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken token) =>
            inner.ExecuteTurnAsync(provider, request, token);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerReasoningReplayCases
    {
        [PostgreSqlTheory]
        [InlineData(null)]
        [InlineData("Checking the request.")]
        public async Task DeferredReasoningIsReplayedAfterToolsAndAfterDurableReload(string? toolAssistantContent)
        {
            var fixture = await CreateFixture();
            try
            {
                var turnCount = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    turnCount++;
                    if (turnCount > 1)
                    {
                        var toolAssistant = Assert.Single(request.Messages, message => message.ToolCalls.Any(call => call.CallId == "reasoning-replay"));
                        Assert.Equal("Tool analysis 🧠", toolAssistant.ReasoningContent);
                        Assert.Equal(toolAssistantContent, toolAssistant.Content);
                        Assert.Single(request.Messages, message => message.ToolCallId == "reasoning-replay");
                        if (turnCount == 3)
                        {
                            var terminal = Assert.Single(request.Messages, message => message.Content == "First answer.");
                            Assert.Equal("Terminal analysis 分析", terminal.ReasoningContent);
                            Assert.All(request.Messages.Where(message => message.Kind != HarnessMessageKind.Assistant),
                                message => Assert.Null(message.ReasoningContent));
                        }
                    }
                    return Task.FromResult(turnCount == 1
                        ? new HarnessTurnResult(null, null, toolAssistantContent, "Tool analysis 🧠",
                            [new("reasoning-replay", ExecTool.Name, "{}")],
                            new(null, null, null), HarnessFinishReason.ToolCalls)
                        : new HarnessTurnResult(null, null, turnCount == 2 ? "First answer." : "Follow-up answer.",
                            turnCount == 2 ? "Terminal analysis 分析" : null, [],
                            new(null, null, null), HarnessFinishReason.Completed));
                }, ProviderTypes.LlamaCpp);
                var workspace = Workspace(fixture);
                var firstClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, firstClaim,
                    providerTurnExecutor: new ReasoningReplayExecutor(executor), providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution);

                var nextRun = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs (id,owner_user_id,conversation_id,status)
                        VALUES (@run,@owner,@conversation,'queued');
                        INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Follow up.');
                        """, connection);
                    command.Parameters.AddWithValue("run", nextRun);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                var secondClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(nextRun, secondClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, secondClaim,
                    providerTurnExecutor: new ReasoningReplayExecutor(executor), providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution);
                Assert.Equal(3, turnCount);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task SwitchingToNativeProviderOmitsPriorHttpAnalysisBeforeItsSmallerAdmissionBound()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspace = Workspace(fixture);
                var analysis = new string('r', HarnessProviderLimits.MaxReasoningContentBytes);
                var httpExecutor = new DelegateTurnExecutor((_, _, _) => Task.FromResult(
                    new HarnessTurnResult(null, null, "HTTP answer.", analysis, [],
                        new(null, null, null), HarnessFinishReason.Completed)), ProviderTypes.LlamaCpp);
                var firstClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, firstClaim,
                    providerTurnExecutor: new ReasoningReplayExecutor(httpExecutor), providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution);

                var nextRun = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO providers (id,owner_user_id,name,type,model,request_timeout_seconds,enabled,display_order)
                        VALUES (@provider,@owner,'Native replay test','codex','native-model',30,TRUE,50);
                        UPDATE conversations SET provider_id=@provider,selected_model='native-model',reasoning_effort=NULL
                        WHERE id=@conversation AND owner_user_id=@owner;
                        INSERT INTO runs (id,owner_user_id,conversation_id,status)
                        VALUES (@run,@owner,@conversation,'queued');
                        INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Native follow up.');
                        """, connection);
                    command.Parameters.AddWithValue("provider", Guid.NewGuid());
                    command.Parameters.AddWithValue("run", nextRun);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                var inspected = false;
                var nativeExecutor = new DelegateTurnExecutor((_, request, _) =>
                {
                    inspected = true;
                    Assert.Contains(request.Messages, message => message.Content == "HTTP answer.");
                    Assert.All(request.Messages, message => Assert.Null(message.ReasoningContent));
                    Assert.True(HarnessTranscript.MeasureUtf8(request.Messages) < HarnessProviderLimits.MaxNativeContextContentBytes);
                    return Task.FromResult(new HarnessTurnResult("replay-native-thread", "replay-native-turn",
                        "Native answer.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                });
                var nativeClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(nextRun, nativeClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, nativeClaim,
                    providerTurnExecutor: nativeExecutor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                Assert.True(inspected);
                await using var verify = new NpgsqlConnection(fixture.ConnectionString);
                await verify.OpenAsync();
                await using var query = new NpgsqlCommand("SELECT content FROM reasoning_messages WHERE run_id=@run", verify);
                query.Parameters.AddWithValue("run", fixture.RunId);
                Assert.Equal(analysis, await query.ExecuteScalarAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
