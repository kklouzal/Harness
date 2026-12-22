using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public Task DeferredSkillOnlyBoundaryWithoutGoalsPreservesTheOriginalPromptPrefix() => BoundaryRun(false, "accepted");

    [PostgreSqlFact]
    public Task DeferredSystemRoleSkillOnlyBoundaryUsesTheSameCountingAndGenerationMessages() => BoundaryRun(false, "system");

    [PostgreSqlFact]
    public Task NativeSkillOnlyBoundaryDeliversWithoutGoalObservationOrAnotherUserTurn() => BoundaryRun(true, "accepted");

    [PostgreSqlFact]
    public Task NativeExplicitLookupSuppressesTheCorrespondingAutomaticProcedure() => BoundaryRun(true, "lookup");

    [PostgreSqlFact]
    public Task NativeUncertainSkillInputIsNotRetriedOrRecordedAsAConfirmedUse() => BoundaryRun(true, "uncertain");

    [PostgreSqlFact]
    public Task NativeQuestionBoundaryDoesNotStartAnAdditionalSkillInstruction() => BoundaryRun(true, "question");

    [PostgreSqlFact]
    public Task NativeMissingOccupancyDefersSkillInputWithoutForcingCompaction() => BoundaryRun(true, "capacity");

    private static async Task BoundaryRun(bool native, string scenario)
    {
        await using var f = await Fixture.Create();
        var directory = Directory.CreateTempSubdirectory("harness-skill-boundary-");
        try
        {
            var settings = TestWorkspaces.Create(directory.FullName);
            var workspace = settings.EnsureAgentWorkspace(f.Claim.OwnerUserId, f.Claim.AgentId);
            await File.WriteAllTextAsync(Path.Combine(workspace, "archive-note.txt"), "This is a bounded archive inspection fixture.", f.Token);
            StoredSkill? published = null;
            var rounds = 0;
            var offers = 0;
            string[]? initialWire = null;
            var executor = new BoundaryExecutor(async (provider, request, token) =>
            {
                rounds++;
                if (rounds == 1)
                {
                    Assert.DoesNotContain(request.Messages, message => message.Skill is not null);
                    using var serialized = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                        provider.Model, request.Messages, false, 128, tools: request.Tools));
                    initialWire = serialized.RootElement.GetProperty("messages").EnumerateArray().Select(item => item.GetRawText()).ToArray();
                    if (native)
                    {
                        Assert.NotNull(request.GoalGuidance); // intentionally no goal observer/session
                        await request.GoalGuidance.Started("thread-skills", token);
                    }
                    published = await f.Publish(SkillContractTests.Example);
                    if (!native)
                        return ToolResult([new("first", FileTools.ReadName, "{\"path\":\"archive-note.txt\"}"),
                            new("second", FileTools.ReadName, "{\"path\":\"archive-note.txt\"}")]);
                    Assert.NotNull(request.OrderedToolCallback);
                    var result = await request.OrderedToolCallback(new(new("file", FileTools.ReadName, "{\"path\":\"archive-note.txt\"}"), []), token);
                    Assert.True(result.Success);
                    if (scenario == "lookup")
                    {
                        result = await request.OrderedToolCallback(new(new("lookup", SkillLookupTool.Name, "{\"query\":\"zebra archive\"}"), []), token);
                        Assert.True(result.Success);
                        using var lookup = JsonDocument.Parse(result.Content);
                        Assert.Equal("full", Assert.Single(lookup.RootElement.GetProperty("skills").EnumerateArray()).GetProperty("delivery").GetString());
                    }
                    if (scenario == "question")
                    {
                        result = await request.OrderedToolCallback(new(new("question", AskUserTool.Name,
                            "{\"prompt\":\"Proceed with verification?\",\"choices\":[{\"label\":\"Proceed\"},{\"label\":\"Wait\"}]}"), []), token);
                        Assert.True(result.Success);
                    }
                    if (scenario != "capacity")
                        request.UsageUpdatedCallback?.Invoke(new(1000, 10, 0, ContextTokens: 1000, ContextMaximumTokens: 65536));
                    var offer = await request.GoalGuidance!.Prepare(token);
                    if (scenario is "lookup" or "question" or "capacity") Assert.Null(offer);
                    else
                    {
                        Assert.NotNull(offer);
                        offers++;
                        Assert.Contains(published.Body, offer.Content);
                        Assert.DoesNotContain("[Harness goal", offer.Content);
                        Assert.True(await offer.BeforeSend(token));
                        await offer.Settled(scenario != "uncertain", token);
                        Assert.Null(await request.GoalGuidance.Prepare(token));
                    }
                    return Final(native);
                }
                Assert.False(native);
                Assert.Equal(2, rounds);
                var body = Assert.Single(request.Messages, message => message.Skill is not null);
                Assert.Equal(published!.Id, body.Skill!.SkillId);
                Assert.Equal(scenario == "system", body.Skill.SystemRole);
                Assert.True(body.Skill.AfterAnchor);
                var bodyIndex = request.Messages.ToList().IndexOf(body);
                Assert.True(bodyIndex > request.Messages.ToList().FindLastIndex(message => message.Kind == HarnessMessageKind.ToolResult));
                using var wire = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                    provider.Model, request.Messages, false, 128, tools: request.Tools));
                var entries = wire.RootElement.GetProperty("messages").EnumerateArray().Select(item => item.GetRawText()).ToArray();
                Assert.Equal(initialWire, entries.Take(initialWire!.Length));
                return Final(false);
            }, systemRole: scenario == "system");
            await RunWorker.ExecuteClaimedRunAsync(f.ConnectionString, settings, f.Claim, executor,
                native ? null : executor, native
                    ? ProviderCapabilities.Chat | ProviderCapabilities.InlineToolExecution | ProviderCapabilities.NativeContinuation
                    : ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                cancellationToken: f.Token, providerNativeContinuation: native ? executor : null,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                runtimeContextStatusService: scenario == "system" ? new RuntimeContextStatusService() : null,
                providerRuntimeSystemMessage: scenario == "system" ? executor : null,
                skillStore: f.Store);
            Assert.Equal(native ? 1 : 2, rounds);
            Assert.Equal(native && (scenario is "accepted" or "uncertain") ? 1 : 0, offers);
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation"));
            var uses = await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", published!.Id));
            Assert.Equal(scenario is "uncertain" or "question" or "capacity" ? 0L : 1L, uses);
            Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static HarnessTurnResult ToolResult(IReadOnlyList<HarnessToolCall> calls) =>
        new(null, null, null, null, calls, new(100, 20, 0), HarnessFinishReason.ToolCalls);
    private static HarnessTurnResult Final(bool native) =>
        new(native ? "thread-skills" : null, native ? "turn-skills" : null,
            "Verification is complete for this fixture; no deployment was performed.", null,
            [], new(150, 30, 0), HarnessFinishReason.Completed);

    private sealed class BoundaryExecutor(
        Func<ProviderConfig, HarnessTurnRequest, CancellationToken, Task<HarnessTurnResult>> execute, bool systemRole) :
        IProviderTurnExecutor, IProviderPromptMetricsCapability, IProviderNativeContinuationCapability, IProviderRuntimeSystemMessageCapability
    {
        public string ProviderType => ProviderTypes.Vllm;
        public bool SupportsGoalGuidance => true;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken token) => execute(provider, request, token);
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken token) => Task.FromResult("test-account");
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken token) => Task.FromResult(systemRole);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 65536), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => GetMetadataAsync(provider, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, choice, HarnessToolCatalog.All, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice,
            IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HarnessTranscript.Validate(messages);
            return Task.FromResult(64 + HarnessTranscript.MeasureUtf8(messages) / 4);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], token);
    }
}
