using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillPromptAdmissionTests
{
    [Fact]
    public async Task OptionalGuidanceDoesNotContributeToEitherCompactionPressureMeasurement()
    {
        var user = HarnessMessage.User("Required request");
        var optional = Guidance(60, true);
        var calls = 0;
        var metrics = new Metrics(1000, 700);
        var prepared = await RunWorker.PreparePromptAsync(Provider(),
            [HarnessMessage.Instruction("Policy"), optional, user], HarnessToolChoice.Auto,
            metrics, new StaticRuntimeSettingsAccessor(16), null, null,
            CancellationToken.None, maintainContext: (messages, measurement) =>
            {
                calls++;
                Assert.DoesNotContain(messages, message => message.OptionalSkill);
                Assert.Contains(user, messages);
                if (measurement.UsageUnit == "tokens") Assert.Equal(700, measurement.PromptUsage);
                return Task.FromResult<RunWorker.PreparedPrompt?>(null);
            });
        Assert.True(calls >= 2);
        Assert.Equal(2, metrics.CountCalls); // Reuse the identical base prompt count for pressure.
        Assert.Contains(optional, prepared.Messages);
        Assert.Contains(user, prepared.Messages);
    }

    [Fact]
    public async Task CumulativeBudgetIncludesRetainedGuidanceAndDropsWholeOptionalProcedures()
    {
        var retained = Guidance(50, false);
        var preferred = Guidance(20, true);
        var lowerPriority = Guidance(30, true);
        var user = HarnessMessage.User("Required request");
        var result = HarnessMessage.ToolResult("actual", "Real command failed");
        var prepared = await RunWorker.PreparePromptAsync(Provider(),
            [HarnessMessage.Instruction("Policy"), retained, preferred, lowerPriority, user,
                HarnessMessage.Assistant(null, [new HarnessToolCall("actual", "exec", "{}")]), result],
            HarnessToolChoice.Auto, new Metrics(1000, 100), new StaticRuntimeSettingsAccessor(16), null, null,
            CancellationToken.None);
        Assert.Contains(retained, prepared.Messages);
        Assert.Contains(preferred, prepared.Messages);
        Assert.DoesNotContain(lowerPriority, prepared.Messages);
        Assert.Contains(user, prepared.Messages);
        Assert.Contains(result, prepared.Messages);
        Assert.Equal(20, Assert.Single(prepared.Messages, message => message.OptionalSkill).Content!.Length);
    }

    [Fact]
    public async Task OptionalGuidanceCannotConsumeCompletionHeadroomOrRemoveRequiredHistory()
    {
        var retained = Guidance(30, false);
        var optional = Guidance(10, true);
        var user = HarnessMessage.User("Required request");
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [retained, optional, user],
            HarnessToolChoice.Auto, new Metrics(1000, 945), new StaticRuntimeSettingsAccessor(16), null, null,
            CancellationToken.None);
        Assert.DoesNotContain(optional, prepared.Messages);
        Assert.Contains(retained, prepared.Messages);
        Assert.Contains(user, prepared.Messages);
        Assert.Equal(9, prepared.MaxCompletionTokens);
    }

    [Fact]
    public async Task RequiredGoalProjectionDropsOptionalGuidanceBeforeTransportOverflow()
    {
        var user = HarnessMessage.User(new string('u', HarnessProviderLimits.MaxAggregateContextContentBytes - 6000));
        var optional = Guidance(4000, true);
        var goals = new GoalLedgerProjection(new string('g', 4000), 1);
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [optional, user], HarnessToolChoice.Auto,
            new Metrics(1000, 100), new StaticRuntimeSettingsAccessor(16), null, null,
            CancellationToken.None, goalLedgerProjection: goals);
        Assert.DoesNotContain(prepared.Messages, message => message.OptionalSkill);
        var projected = Assert.Single(prepared.Messages);
        Assert.Contains(user.Content!, projected.Content!);
        Assert.Contains(goals.Content, projected.Content!);
        Assert.True(HarnessTranscript.MeasureUtf8(prepared.Messages) <= HarnessProviderLimits.MaxAggregateContextContentBytes);
    }

    [Fact]
    public void NativeTransportAdmissionAccountsForGuidanceCarrierSeparators()
    {
        var user = HarnessMessage.User(new string('u', HarnessProviderLimits.MaxAggregateContextContentBytes - 10));
        var optional = Guidance(10, true);
        List<HarnessMessage> messages = [optional, user];
        RunWorker.DropOptionalSkillsForTransport(messages);
        Assert.Same(user, Assert.Single(messages));
    }

    private static HarnessMessage Guidance(int tokens, bool optional) => HarnessMessage.SkillGuidance(new string('g', tokens),
        new(Guid.NewGuid(), 1, Guid.NewGuid()), optional);
    private static ProviderConfig Provider() => new(Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.Vllm,
        new Uri("https://provider.test/"), "model", TimeSpan.FromSeconds(30), true, 0);
    private sealed class Metrics(int maximum, int requiredTokens) : IProviderPromptMetricsCapability
    {
        public int CountCalls { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, maximum), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token)
        {
            CountCalls++;
            return Task.FromResult(requiredTokens + messages.Where(message => message.Kind == HarnessMessageKind.SkillGuidance).Sum(message => message.Content!.Length));
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, token);
    }
}
