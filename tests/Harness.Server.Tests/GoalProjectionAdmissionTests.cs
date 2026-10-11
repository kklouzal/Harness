using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalProjectionAdmissionTests
{
    [Fact]
    public async Task GoalTokenOverflowRetriesOnlyPreparationAndRetainsOriginalContext()
    {
        var user = HarnessMessage.User("Keep all original evidence.");
        var goals = new GoalLedgerProjection("OVERSIZED_GOAL", 1);
        var metrics = new Metrics(50);
        var warnings = new List<string>();
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [user], HarnessToolChoice.Auto,
            metrics, new StaticRuntimeSettingsAccessor(16), null, null, CancellationToken.None,
            goalLedgerProjection: goals, omitGoalProjection: reason => { warnings.Add(reason); return Task.CompletedTask; });
        Assert.Same(user, Assert.Single(prepared.Messages));
        Assert.Single(warnings);
        Assert.Equal(2, metrics.CountCalls);
        Assert.Equal(34, prepared.MaxCompletionTokens);
    }

    [Fact]
    public async Task BaseTokenOverflowStillFailsAfterGoalOmission()
    {
        var warnings = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWorker.PreparePromptAsync(Provider(),
            [HarnessMessage.User("Required evidence")], HarnessToolChoice.Auto,
            new Metrics(90), new StaticRuntimeSettingsAccessor(16), null, null, CancellationToken.None,
            goalLedgerProjection: new("OVERSIZED_GOAL", 1),
            omitGoalProjection: _ => { warnings++; return Task.CompletedTask; }));
        Assert.Equal(1, warnings);
    }

    [Fact]
    public async Task GoalOmissionPreservesBaseContextMaintenance()
    {
        var omitted = false;
        var maintained = false;
        var user = HarnessMessage.User("Required evidence");
        var prepared = await RunWorker.PreparePromptAsync(Provider(), [user], HarnessToolChoice.Auto,
            new Metrics(90), new StaticRuntimeSettingsAccessor(16), null, null, CancellationToken.None,
            goalLedgerProjection: new("OVERSIZED_GOAL", 1),
            maintainContext: (messages, measurement) =>
            {
                if (measurement.UsageUnit != "tokens") return Task.FromResult<RunWorker.PreparedPrompt?>(null);
                Assert.True(omitted);
                Assert.Same(user, Assert.Single(messages));
                maintained = true;
                return Task.FromResult<RunWorker.PreparedPrompt?>(new([HarnessMessage.User("Compacted evidence")], 10));
            },
            omitGoalProjection: _ => { omitted = true; return Task.CompletedTask; });
        Assert.True(maintained);
        Assert.Equal("Compacted evidence", Assert.Single(prepared.Messages).Content);
    }

    [Fact]
    public async Task NativeGoalTransportOverflowOmitsOnlyGoalEnvelope()
    {
        var user = HarnessMessage.User(new string('u', HarnessProviderLimits.MaxConversationContextContentBytes - 10));
        var warnings = 0;
        var prepared = await RunWorker.ProjectGoalLedgerForPromptAsync([user],
            new(new string('g', 100), 1), _ => { warnings++; return Task.CompletedTask; });
        Assert.Same(user, Assert.Single(prepared));
        Assert.Equal(1, warnings);
    }

    [Fact]
    public async Task NativeBaseTransportOverflowStillFails()
    {
        var warnings = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWorker.ProjectGoalLedgerForPromptAsync(
            [HarnessMessage.User(new string('u', HarnessProviderLimits.MaxConversationContextContentBytes + 1))],
            new("goal", 1), _ => { warnings++; return Task.CompletedTask; }));
        Assert.Equal(0, warnings);
    }

    private static ProviderConfig Provider() => new(Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.Vllm,
        new Uri("https://provider.test/"), "model", TimeSpan.FromSeconds(30), true, 0);

    private sealed class Metrics(int baseTokens) : IProviderPromptMetricsCapability
    {
        internal int CountCalls { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => GetOrchestrationMetadataAsync(provider, token);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 100), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token)
        {
            CountCalls++;
            return Task.FromResult(baseTokens + (messages.Any(message => message.Content?.Contains("OVERSIZED_GOAL", StringComparison.Ordinal) == true) ? 100 : 0));
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, token);
    }
}
