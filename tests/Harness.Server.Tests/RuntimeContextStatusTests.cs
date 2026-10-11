using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeContextStatusTests
{
    [Fact]
    public void CreateReportsPromptSnapshotWithoutACompactionCountdown()
    {
        var service = new RuntimeContextStatusService(
            new StaticTimeProvider(new DateTimeOffset(
                2026, 8, 30, 20, 45, 59, TimeSpan.Zero)));

        var below = service.Create(Provider(), "high", 141_516, 262_144);
        var reached = service.Create(Provider(), null, 183_501, 262_144);

        Assert.Contains(
            "Runtime: provider=\"Provider\" (type=\"llama.cpp\"); " +
            "model=\"model\"; thinking=\"high\".",
            below, StringComparison.Ordinal);
        Assert.Contains("Snapshot time: 2026-08-30T20:45Z.", below,
            StringComparison.Ordinal);
        Assert.Contains("141,516 / 262,144 tokens (54.0%)", below, StringComparison.Ordinal);
        Assert.Contains("Prompt snapshot (excluding this notice)", below, StringComparison.Ordinal);
        Assert.Contains("thinking=provider-default", reached, StringComparison.Ordinal);
        Assert.Contains("183,501 / 262,144 tokens (70.0%)", reached, StringComparison.Ordinal);
        foreach (var notice in new[] { below, reached })
        {
            Assert.DoesNotContain(" remain", notice, StringComparison.Ordinal);
            Assert.DoesNotContain("threshold reached", notice, StringComparison.Ordinal);
            Assert.Contains("not refreshed during tool exchanges", notice, StringComparison.Ordinal);
            Assert.Contains("excludes later output", notice, StringComparison.Ordinal);
            Assert.Contains("at completed tool-group or turn boundaries, not at a token countdown", notice, StringComparison.Ordinal);
            Assert.Contains("current task, pending work and recent suffix stay protected", notice, StringComparison.Ordinal);
        }
        Assert.Contains("context_status", reached, StringComparison.Ordinal);
        Assert.Contains("context_compact", reached, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemProjectionReplacesAnyPriorStatusImmediatelyBeforeTheActiveUser()
    {
        IReadOnlyList<HarnessMessage> original =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("old answer"),
            HarnessMessage.User("current question")
        ];

        Assert.True(RuntimeContextStatusService.TryProject(
            original, "old status", useSystemRole: true, out var first));
        Assert.True(RuntimeContextStatusService.TryProject(
            first, "new status", useSystemRole: true, out var second));

        Assert.DoesNotContain(original, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        var runtime = Assert.Single(second, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.Equal("new status", runtime.Content);
        var runtimeIndex = second.IndexOf(runtime);
        Assert.Equal(HarnessMessageKind.User, second[runtimeIndex + 1].Kind);
        Assert.Equal("current question", second[runtimeIndex + 1].Content);
    }

    [Fact]
    public void UserFallbackPrependsStatusToTheActiveTurnWithoutAddingASecondUserRole()
    {
        IReadOnlyList<HarnessMessage> original =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("old answer"),
            HarnessMessage.User("current question")
        ];

        Assert.True(RuntimeContextStatusService.TryProject(
            original, "new status", useSystemRole: false, out var projected));

        Assert.Equal(original.Count, projected.Count);
        Assert.DoesNotContain(projected, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.Equal("old question", projected[1].Content);
        Assert.Equal("new status\n\ncurrent question", projected[^1].Content);
        Assert.Equal("current question", original[^1].Content);
        Assert.Equal(
            ["system", "user", "assistant", "user"],
            OpenAiChatMessageTranslator.Translate(projected)
                .Select(message => ((Dictionary<string, object?>)message)["role"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProjectionDeclinesWhenTheOptionalStatusWouldExceedTheContentLimit(
        bool useSystemRole)
    {
        var user = "current question";
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction(new string(
                'a', HarnessProviderLimits.MaxConversationContextContentBytes - user.Length)),
            HarnessMessage.User(user)
        ];

        Assert.False(RuntimeContextStatusService.TryProject(
            messages, "status", useSystemRole, out _));
        Assert.DoesNotContain(messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
    }

    [Fact]
    public void TranscriptRejectsMisplacedOrRepeatedRuntimeInstructionsAndCodexRejectsOne()
    {
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.RuntimeInstruction("status"),
            HarnessMessage.Assistant("not a user")
        ]));
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.RuntimeInstruction("first"),
            HarnessMessage.User("first user"),
            HarnessMessage.RuntimeInstruction("second"),
            HarnessMessage.User("second user")
        ]));
        Assert.Throws<InvalidOperationException>(() => CodexMessageTranslator.Translate(
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.RuntimeInstruction("status"),
            HarnessMessage.User("question")
        ], resumedThread: false));
    }

    [Fact]
    public async Task DetectionCachesDefinitiveResultsByProviderModelAndConfiguration()
    {
        var service = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(true));
        var provider = Provider();

        Assert.True(await service.IsSupportedAsync(provider, capability, CancellationToken.None));
        Assert.True(await service.IsSupportedAsync(provider, capability, CancellationToken.None));
        Assert.True(await service.IsSupportedAsync(
            provider with { Model = "changed-model" }, capability, CancellationToken.None));
        Assert.True(await service.IsSupportedAsync(
            provider with { ConfigurationJson = "{\"changed\":true}" },
            capability,
            CancellationToken.None));

        Assert.Equal(3, capability.CallCount);
    }

    [Fact]
    public async Task DetectionCacheEvictsOldProviderConfigurationsAtItsBound()
    {
        var service = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(true));
        var provider = Provider();

        for (var index = 0;
             index <= RuntimeContextStatusService.MaxSupportProbeCacheEntries;
             index++)
        {
            Assert.True(await service.IsSupportedAsync(
                provider with { ConfigurationJson = $"{{\"revision\":{index}}}" },
                capability,
                CancellationToken.None));
        }

        Assert.True(await service.IsSupportedAsync(
            provider with { ConfigurationJson = "{\"revision\":0}" },
            capability,
            CancellationToken.None));
        Assert.Equal(RuntimeContextStatusService.MaxSupportProbeCacheEntries + 2,
            capability.CallCount);
    }

    [Fact]
    public async Task ConcurrentDetectionIsSingleFlight()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capability = new RecordingCapability(async _ =>
        {
            await release.Task;
            return true;
        });
        var service = new RuntimeContextStatusService();

        var calls = Enumerable.Range(0, 12).Select(_ => service.IsSupportedAsync(
            Provider(), capability, CancellationToken.None)).ToArray();
        await SpinWaitAsync(() => capability.CallCount == 1);
        release.SetResult();

        Assert.All(await Task.WhenAll(calls), Assert.True);
        Assert.Equal(1, capability.CallCount);
    }

    [Fact]
    public async Task DetectionCachesUnsupportedButRetriesTransientFailures()
    {
        var unsupportedService = new RuntimeContextStatusService();
        var unsupported = new RecordingCapability(_ => Task.FromResult(false));
        Assert.False(await unsupportedService.IsSupportedAsync(
            Provider(), unsupported, CancellationToken.None));
        Assert.False(await unsupportedService.IsSupportedAsync(
            Provider(), unsupported, CancellationToken.None));
        Assert.Equal(1, unsupported.CallCount);

        var transientService = new RuntimeContextStatusService();
        var transient = new RecordingCapability(call => call == 1
            ? Task.FromException<bool>(new ProviderContextUnavailableException("transient"))
            : Task.FromResult(true));
        Assert.False(await transientService.IsSupportedAsync(
            Provider(), transient, CancellationToken.None));
        Assert.True(await transientService.IsSupportedAsync(
            Provider(), transient, CancellationToken.None));
        Assert.Equal(2, transient.CallCount);
    }

    [Fact]
    public async Task CancelledWaiterDoesNotCancelTheSharedProbe()
    {
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var capability = new RecordingCapability(_ => release.Task);
        var service = new RuntimeContextStatusService();
        using var cancellation = new CancellationTokenSource();

        var cancelledWaiter = service.IsSupportedAsync(
            Provider(), capability, cancellation.Token);
        await SpinWaitAsync(() => capability.CallCount == 1);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);

        var survivingWaiter = service.IsSupportedAsync(
            Provider(), capability, CancellationToken.None);
        release.SetResult(true);

        Assert.True(await survivingWaiter);
        Assert.True(await service.IsSupportedAsync(
            Provider(), capability, CancellationToken.None));
        Assert.Equal(1, capability.CallCount);
    }

    [Fact]
    public async Task RunAdmissionCountsTheSnapshotOnceAndTheInjectedPromptExactly()
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(true));
        var metrics = new RecordingMetrics();
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current question")
        };

        var first = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None);
        var second = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None);

        Assert.Equal(830, first.MaxCompletionTokens);
        Assert.Equal(830, second.MaxCompletionTokens);
        Assert.Equal(4, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
        var runtime = Assert.Single(first.Messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.Contains("100 / 1,000 tokens (10.0%)", runtime.Content, StringComparison.Ordinal);
        Assert.Contains("Exec cgroup: unknown / unknown / unknown", runtime.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAdmissionUsesCachedUserFallbackWhenLateSystemRoleIsUnsupported()
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(false));
        var metrics = new RecordingMetrics();
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current question")
        };

        var first = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None);
        var second = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None);

        Assert.Equal(830, first.MaxCompletionTokens);
        Assert.Equal(830, second.MaxCompletionTokens);
        Assert.Equal(4, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
        Assert.DoesNotContain(first.Messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.StartsWith(
            "[Harness context status]", first.Messages[^1].Content,
            StringComparison.Ordinal);
        Assert.EndsWith("\n\ncurrent question", first.Messages[^1].Content,
            StringComparison.Ordinal);
        Assert.Equal("current question", messages[^1].Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAdmissionKeepsTypedGoalGuidanceSeparateFromRuntimeStatus(
        bool supportsSystemRole)
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(supportsSystemRole));
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current question")
        };

        var metrics = new RecordingMetrics();
        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None,
            goalLedgerProjection: new GoalLedgerProjection(
                "[Harness goal ledger revision 3]\nCurrent focus: finish",
                3));

        Assert.Equal("current question", messages[^1].Content);
        Assert.Equal(2, metrics.CountCalls);
        Assert.Equal(supportsSystemRole ? 1 : 0, prepared.Messages.Count(item =>
            item.Kind == HarnessMessageKind.RuntimeInstruction));
        var goal = Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.GoalGuidance);
        Assert.Contains("[Harness goal ledger revision 3]", goal.Content, StringComparison.Ordinal);
        Assert.Equal(supportsSystemRole, goal.GoalSystemRole);
        var statusEnvelope = supportsSystemRole
            ? prepared.Messages.Single(item => item.Kind == HarnessMessageKind.RuntimeInstruction)
                .Content
            : prepared.Messages[^1].Content;
        Assert.Contains("[Harness context status]", statusEnvelope, StringComparison.Ordinal);
        if (supportsSystemRole)
            Assert.DoesNotContain("[Harness goal ledger revision 3]", statusEnvelope,
                StringComparison.Ordinal);
        Assert.Equal(1, prepared.Messages.Count(item =>
            item.Content?.Contains("[Harness goal ledger revision 3]", StringComparison.Ordinal)
                == true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAdmissionOmitsTheOptionalSnapshotWhenItWouldConsumeAllCompletionRoom(
        bool supportsSystemRole)
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(supportsSystemRole));
        var metrics = new RecordingMetrics(contextMaximum: 160);
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current question")
        };

        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None);

        Assert.Equal(10, prepared.MaxCompletionTokens);
        Assert.DoesNotContain(prepared.Messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction
            || message.Content?.Contains(
                "[Harness context status]", StringComparison.Ordinal) == true);
        Assert.Equal(2, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
    }

    private static ProviderConfig Provider() => new(
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        "Provider",
        ProviderTypes.LlamaCpp,
        new Uri("http://provider.invalid/"),
        "model",
        TimeSpan.FromSeconds(30),
        true,
        0);

    private sealed class RecordingCapability(Func<int, Task<bool>> implementation)
        : IProviderRuntimeSystemMessageCapability
    {
        private int callCount;
        public int CallCount => Volatile.Read(ref callCount);

        public Task<bool> ProbeRuntimeSystemMessageAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => implementation(
                Interlocked.Increment(ref callCount));
    }

    private static async Task SpinWaitAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class RecordingMetrics(int contextMaximum = 1_000)
        : IProviderPromptMetricsCapability
    {
        public int CountCalls { get; private set; }

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => GetOrchestrationMetadataAsync(
                provider, cancellationToken);

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, contextMaximum),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken)
        {
            CountCalls++;
            return Task.FromResult(messages.Any(message =>
                message.Content?.Contains(
                    "[Harness context status]", StringComparison.Ordinal) == true) ? 120 : 100);
        }

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
