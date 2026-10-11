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
        var user = HarnessMessage.User(new string('u', HarnessProviderLimits.MaxConversationContextContentBytes - 6000));
        var optional = Guidance(4000, true);
        var goals = new GoalLedgerProjection(new string('g', 4000), 1);
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [optional, user], HarnessToolChoice.Auto,
            new Metrics(1000, 100), new StaticRuntimeSettingsAccessor(16), null, null,
            CancellationToken.None, goalLedgerProjection: goals);
        Assert.DoesNotContain(prepared.Messages, message => message.OptionalSkill);
        // Core must retain typed provenance for summary exclusion; combining
        // user-role text happens only in the provider projection.
        Assert.Same(user, Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.User));
        var goal = Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.GoalGuidance);
        Assert.Equal(goals.Content, goal.Content);
        var projected = Assert.Single(GoalGuidance.ForProvider(prepared.Messages));
        Assert.Equal(goals.Content + "\n\n" + user.Content, projected.Content);
        Assert.True(HarnessTranscript.MeasureUtf8(prepared.Messages) <= HarnessProviderLimits.MaxConversationContextContentBytes);
    }

    // Deferred providers use the conversation text bound; native continuation
    // keeps its 1 MiB history-injection bound.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeTransportAdmissionAccountsForGuidanceCarrierSeparators(bool nativeContinuation)
    {
        var limit = HarnessProviderLimits.ConversationContextContentBytes(nativeContinuation);
        var user = HarnessMessage.User(new string('u', limit - 10));
        var optional = Guidance(10, true);
        List<HarnessMessage> messages = [optional, user];
        RunWorker.DropOptionalSkillsForTransport(messages, limit);
        Assert.Same(user, Assert.Single(messages));
    }

    [Theory]
    [InlineData(true, false, 600, 3)]
    [InlineData(false, false, 800, 2)]
    [InlineData(true, true, 620, 3)]
    [InlineData(false, true, 820, 3)]
    public async Task MixedGuidancePressureUsesTheCountOfExactlyTheSuppliedMaintenanceInput(
        bool pendingGoal, bool retainedSkill, int expectedBase, int expectedCounts)
    {
        var user = HarnessMessage.User("Actual task evidence");
        var skill = Guidance(50, true);
        var goal = HarnessMessage.GoalGuidance(new string('l', 200), false, Guid.NewGuid(), pendingGoal);
        List<HarnessMessage> input = [HarnessMessage.Instruction("Policy")];
        if (retainedSkill) input.Add(Guidance(20, false));
        input.AddRange([skill, goal, user]);
        var metrics = new MixedMetrics();
        var tokenBoundaries = 0;
        var prepared = await RunWorker.PreparePromptAsync(Provider(), input, HarnessToolChoice.Auto,
            metrics, new StaticRuntimeSettingsAccessor(16), null, null, TestContext.Current.CancellationToken,
            maintainContext: (actual, measurement) =>
            {
                Assert.DoesNotContain(actual, message => message.OptionalSkill || message.PendingGoalGuidance);
                Assert.Contains(user, actual);
                if (measurement.UsageUnit == "tokens")
                {
                    tokenBoundaries++;
                    Assert.Equal(expectedBase, measurement.PromptUsage);
                    Assert.Equal(MixedMetrics.Cost(actual), measurement.PromptUsage);
                }
                return Task.FromResult<RunWorker.PreparedPrompt?>(null);
            });
        Assert.Equal(1, tokenBoundaries);
        Assert.Equal(expectedCounts, metrics.Calls);
        Assert.Contains(skill, prepared.Messages);
        Assert.Contains(goal, prepared.Messages);
        Assert.Same(user, Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.User));
        Assert.Equal(1000 - MixedMetrics.Cost(prepared.Messages) - 16, prepared.MaxCompletionTokens);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OptionalProcedureCannotDisplaceAPendingGoalWhenTheirCombinedInputDoesNotFit(
        bool systemRole, bool retainedSkill)
    {
        var user = HarnessMessage.User("Do the authorized work only.");
        var result = HarnessMessage.ToolResult("actual", "Observed verification result.");
        var goal = HarnessMessage.GoalGuidance(new string('g', retainedSkill ? 310 : 340), systemRole,
            Guid.NewGuid(), pending: true);
        var optional = Guidance(60, true);
        var retained = retainedSkill ? Guidance(30, false) : null;
        List<HarnessMessage> messages = [HarnessMessage.Instruction("Policy")];
        if (retained is not null) messages.Add(retained);
        messages.AddRange([user, HarnessMessage.Assistant(null, [new("actual", FileTools.ReadName, "{}")]),
            result, goal, optional]);
        var expectedBase = retainedSkill ? 630 : 600;
        var metrics = new MixedMetrics();
        var counts = 0;
        var prepared = await RunWorker.PreparePromptAsync(Provider(), messages, HarnessToolChoice.Auto,
            metrics, new StaticRuntimeSettingsAccessor(16), null, null, TestContext.Current.CancellationToken,
            maintainContext: (actual, measurement) =>
            {
                Assert.DoesNotContain(actual, message => message.OptionalSkill || message.PendingGoalGuidance);
                Assert.Contains(user, actual);
                Assert.Contains(result, actual);
                if (measurement.UsageUnit == "tokens")
                {
                    counts++;
                    Assert.Equal(expectedBase, measurement.PromptUsage);
                    Assert.Equal(MixedMetrics.Cost(actual), measurement.PromptUsage);
                }
                return Task.FromResult<RunWorker.PreparedPrompt?>(null);
            });
        Assert.Equal(1, counts);
        Assert.Contains(goal, prepared.Messages);
        Assert.DoesNotContain(optional, prepared.Messages);
        if (retained is not null) Assert.Contains(retained, prepared.Messages);
        Assert.Contains(user, prepared.Messages);
        Assert.Contains(result, prepared.Messages);
        Assert.Equal(44, prepared.MaxCompletionTokens);
        Assert.Equal(4, metrics.Calls); // full, skill-free, admitted goal, actual pressure base
    }

    [Fact]
    public async Task PendingGoalCanStillBeDeferredWhenItCannotFitEvenWithoutOptionalProcedures()
    {
        var user = HarnessMessage.User("Keep the required task.");
        var goal = HarnessMessage.GoalGuidance(new string('g', 410), false, Guid.NewGuid(), pending: true);
        var optional = Guidance(30, true);
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [user, goal, optional], HarnessToolChoice.Auto,
            new MixedMetrics(), new StaticRuntimeSettingsAccessor(16), null, null, TestContext.Current.CancellationToken);
        Assert.Same(user, Assert.Single(prepared.Messages));
        Assert.Equal(384, prepared.MaxCompletionTokens);
    }

    private sealed class MixedMetrics : IProviderPromptMetricsCapability
    {
        internal int Calls;
        internal static int Cost(IReadOnlyList<HarnessMessage> messages) => 600 + messages
            .Where(message => message.Kind is HarnessMessageKind.SkillGuidance or HarnessMessageKind.GoalGuidance)
            .Sum(message => message.Content!.Length);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 1000),
                new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HarnessTranscript.Validate(messages);
            Calls++;
            return Task.FromResult(Cost(messages));
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, token);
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
