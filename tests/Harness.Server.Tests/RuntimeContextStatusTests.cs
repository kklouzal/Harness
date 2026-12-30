using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeContextStatusTests
{
    [Fact]
    public void CreateReportsTheLocalSnapshotAndContextUtilizationOnly()
    {
        // 20:45 UTC on Sunday 2026-08-30 is 13:45 in Phoenix (MST all year) and 14:45 in Denver (MDT in summer).
        var at = new DateTimeOffset(2026, 8, 30, 20, 45, 59, TimeSpan.Zero);
        var service = new RuntimeContextStatusService(new StaticTimeProvider(at), timeZoneId: "America/Phoenix");

        var below = service.Create(141_516, 262_144);
        var reached = service.Create(183_501, 262_144);

        Assert.Contains("Snapshot: date=2026-08-30 (Sunday) time=13:45 MST\n", below, StringComparison.Ordinal);
        Assert.Contains("Context utilization: 141,516 / 262,144 tokens (54.0%)\n", below, StringComparison.Ordinal);
        Assert.Contains("Context utilization: 183,501 / 262,144 tokens (70.0%)\n", reached, StringComparison.Ordinal);
        Assert.Contains("time=14:45 MDT", new RuntimeContextStatusService(new StaticTimeProvider(at), timeZoneId: "America/Denver")
            .Create(1, 2), StringComparison.Ordinal);
        Assert.Contains("date=2026-01-05 (Monday) time=13:00 MST", new RuntimeContextStatusService(
            new StaticTimeProvider(new DateTimeOffset(2026, 1, 5, 20, 0, 0, TimeSpan.Zero)), timeZoneId: "America/Denver")
            .Create(1, 2), StringComparison.Ordinal);
        Assert.Contains("time=02:15 IST", new RuntimeContextStatusService(
            new StaticTimeProvider(new DateTimeOffset(2026, 1, 4, 20, 45, 0, TimeSpan.Zero)), timeZoneId: "Asia/Kolkata")
            .Create(1, 2), StringComparison.Ordinal);
        // Owner request: the runtime line, the replay and maintenance explanation, "Continue normal work" and the context
        // tool pointers (those tools are advertised with the others) are gone; the snapshot never counts down.
        foreach (var notice in new[] { below, reached })
        {
            foreach (var removed in new[] { "Runtime:", "provider=", "model=", "thinking=", "Snapshot time", "Prompt snapshot",
                         "not refreshed", "automatic maintenance", "Continue normal work", "context_status", "context_compact",
                         " remain", "threshold reached" })
                Assert.DoesNotContain(removed, notice, StringComparison.Ordinal);
            Assert.StartsWith("[Harness context status]\nSnapshot: ", notice, StringComparison.Ordinal);
            Assert.EndsWith("[/Harness context status]", notice, StringComparison.Ordinal);
        }
    }

    // The prompt starts with the day the context began, for a template that writes one. Once another day has come the status says so.
    [Fact]
    public void ANewDayIsNamedOnlyWhereThePromptStartsWithAnother()
    {
        // 05:30 UTC on Monday is still Sunday in Phoenix.
        var service = new RuntimeContextStatusService(
            new StaticTimeProvider(new DateTimeOffset(2026, 8, 31, 5, 30, 0, TimeSpan.Zero)), timeZoneId: "America/Phoenix");
        Assert.DoesNotContain("Today is", service.Create(1, 2), StringComparison.Ordinal);
        Assert.DoesNotContain("Today is", service.Create(1, 2, promptDay: new DateOnly(2026, 8, 30)), StringComparison.Ordinal);
        Assert.Contains("time=22:30 MST\nToday is 2026-08-30; the date at the start of the prompt is the day this context began.\n",
            service.Create(1, 2, promptDay: new DateOnly(2026, 8, 27)), StringComparison.Ordinal);
    }

    [Fact]
    public void UserFallbackPrependsStatusToTheActiveTurnWithoutAddingASecondUserRole()
    {
        var input = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> original =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("old answer"),
            HarnessMessage.User("current question").WithSource(input)
        ];

        Assert.True(RuntimeStatusFrames.TryProject(
            original, "new status", false, input, out var projected));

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
        var input = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction(new string(
                'a', HarnessProviderLimits.MaxConversationContextContentBytes - user.Length)),
            HarnessMessage.User(user).WithSource(input)
        ];

        Assert.False(RuntimeStatusFrames.TryProject(
            messages, "status", useSystemRole, input, out _));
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
        // Persisted frames repeat once per run input beside one transient envelope.
        HarnessTranscript.Validate(
        [
            HarnessMessage.PersistedRuntimeStatus("first"),
            HarnessMessage.User("first user"),
            HarnessMessage.PersistedRuntimeStatus("second"),
            HarnessMessage.User("second user"),
            HarnessMessage.RuntimeInstruction("transient"),
            HarnessMessage.User("live user")
        ]);
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.PersistedRuntimeStatus("first"),
            HarnessMessage.PersistedRuntimeStatus("second"),
            HarnessMessage.User("user")
        ]));
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.User("user"),
            HarnessMessage.PersistedRuntimeStatus("trailing")
        ]));
    }

    [Fact]
    public void PersistedFramesRenderAtTheirRunInputsInBothCarriers()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("first input").WithSource(first),
            HarnessMessage.Assistant("first answer"),
            HarnessMessage.User("second input").WithSource(second),
            HarnessMessage.User("live wake")
        ];

        var projected = RuntimeStatusFrames.Project(messages,
            [new(first, true, "first status"), new(second, false, "second status"), new(Guid.NewGuid(), true, "absent")]);

        Assert.Equal(
            ["policy", "first status", "first input", "first answer", "second status\n\nsecond input", "live wake"],
            projected.Select(message => message.Content));
        Assert.True(projected[1].RuntimeStatusFrame);
        Assert.Equal(second, projected[4].SourceMessageId);
        Assert.Equal(
            ["system", "system", "user", "assistant", "user", "user"],
            OpenAiChatMessageTranslator.Translate(projected)
                .Select(message => ((Dictionary<string, object?>)message)["role"]));
        Assert.Equal("second input", messages[3].Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StatusProjectionKeepsPersistedFramesAndTargetsTheRunInput(bool useSystemRole)
    {
        var earlier = Guid.NewGuid();
        var current = Guid.NewGuid();
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.PersistedRuntimeStatus("earlier status"),
            HarnessMessage.User("earlier input").WithSource(earlier),
            HarnessMessage.Assistant("earlier answer"),
            HarnessMessage.User("current input").WithSource(current),
            HarnessMessage.Assistant("working"),
            HarnessMessage.User("live correction")
        ];

        Assert.True(RuntimeStatusFrames.TryProject(messages, "current status", useSystemRole, current, out var projected));

        Assert.Equal("earlier status", projected[1].Content);
        Assert.True(projected[1].RuntimeStatusFrame);
        Assert.Equal("live correction", projected[^1].Content);
        if (useSystemRole)
        {
            var status = projected[4];
            Assert.Equal("current status", status.Content);
            Assert.True(status.RuntimeStatusFrame);
            Assert.Equal("current input", projected[5].Content);
        }
        else
        {
            Assert.Equal(messages.Count, projected.Count);
            Assert.Equal("current status\n\ncurrent input", projected[4].Content);
        }
        Assert.Throws<InvalidOperationException>(() => RuntimeStatusFrames.TryProject(
            messages, "status", useSystemRole, Guid.NewGuid(), out _));
    }

    [Fact]
    public async Task RunAdmissionRecordsTheStatusBeforeSendingAndThenReusesTheFrame()
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(true));
        var metrics = new RecordingMetrics();
        var input = Guid.NewGuid();
        var recorded = new List<(bool SystemRole, string Content, int CountsBeforeRecord)>();
        var sink = new RuntimeStatusSink(TestWorkspaces.Owner, input, false, (systemRole, content, _) =>
        {
            recorded.Add((systemRole, content, metrics.CountCalls));
            return Task.FromResult(true);
        });
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("run input").WithSource(input),
            HarnessMessage.User("live wake")
        };

        var first = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: sink);

        var frame = Assert.Single(first.Messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.True(frame.RuntimeStatusFrame);
        Assert.Equal("run input", first.Messages[first.Messages.IndexOf(frame) + 1].Content);
        var record = Assert.Single(recorded);
        Assert.True(record.SystemRole);
        Assert.Equal(frame.Content, record.Content);
        Assert.Equal(2, record.CountsBeforeRecord); // Snapshot and exact projected admission.
        Assert.True(sink.Recorded);
        Assert.Equal(830, first.MaxCompletionTokens);

        var reused = await RunWorker.PreparePromptAsync(
            Provider(), first.Messages.ToList(), HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: sink);

        Assert.Equal(first.Messages.Select(message => message.Content), reused.Messages.Select(message => message.Content));
        Assert.Single(recorded);
        Assert.Equal(3, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
        Assert.Equal(830, reused.MaxCompletionTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAdmissionSendsNoStatusWhenItsFrameCannotBeRecorded(bool supportsSystemRole)
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(supportsSystemRole));
        var metrics = new RecordingMetrics();
        var input = Guid.NewGuid();
        var sink = new RuntimeStatusSink(TestWorkspaces.Owner, input, false, (_, _, _) => Task.FromResult(false));
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("run input").WithSource(input)
        };

        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: sink);

        Assert.False(sink.Recorded);
        Assert.Equal(["policy", "run input"], prepared.Messages.Select(message => message.Content));
        Assert.Equal(850, prepared.MaxCompletionTokens);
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
            HarnessMessage.User("current question").WithSource(Guid.NewGuid())
        };

        var first = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: Sink(messages));
        var second = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: Sink(messages));

        Assert.Equal(830, first.MaxCompletionTokens);
        Assert.Equal(830, second.MaxCompletionTokens);
        Assert.Equal(4, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
        var runtime = Assert.Single(first.Messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.Contains("100 / 1,000 tokens (10.0%)", runtime.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Exec cgroup", runtime.Content, StringComparison.Ordinal);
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
            HarnessMessage.User("current question").WithSource(Guid.NewGuid())
        };

        var first = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: Sink(messages));
        var second = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: Sink(messages));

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
    public async Task RunAdmissionKeepsTypedSkillGuidanceSeparateFromRuntimeStatus(
        bool supportsSystemRole)
    {
        var status = new RuntimeContextStatusService();
        var capability = new RecordingCapability(_ => Task.FromResult(supportsSystemRole));
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.SkillGuidance("[Harness procedural guidance: a]\nSteps", new(Guid.NewGuid(), 1, Guid.NewGuid())),
            HarnessMessage.User("current question").WithSource(Guid.NewGuid())
        };

        var metrics = new RecordingMetrics();
        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None,
            statusSink: Sink(messages));

        Assert.Equal("current question", messages[^1].Content);
        Assert.Equal(2, metrics.CountCalls);
        Assert.Equal(supportsSystemRole ? 1 : 0, prepared.Messages.Count(item =>
            item.Kind == HarnessMessageKind.RuntimeInstruction));
        Assert.Same(messages[1], Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.SkillGuidance));
        var statusEnvelope = supportsSystemRole
            ? prepared.Messages.Single(item => item.Kind == HarnessMessageKind.RuntimeInstruction)
                .Content
            : prepared.Messages[^1].Content;
        Assert.Contains("[Harness context status]", statusEnvelope, StringComparison.Ordinal);
        if (supportsSystemRole)
            Assert.DoesNotContain("[Harness procedural guidance: a]", statusEnvelope,
                StringComparison.Ordinal);
        Assert.Equal(1, prepared.Messages.Count(item =>
            item.Content?.Contains("[Harness procedural guidance: a]", StringComparison.Ordinal)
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
            HarnessMessage.User("current question").WithSource(Guid.NewGuid())
        };
        var sink = Sink(messages);

        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, metrics,
            new StaticRuntimeSettingsAccessor(50), status, capability,
            CancellationToken.None, statusSink: sink);

        // An omitted status is not recorded, so a later rebuild cannot render it.
        Assert.False(sink.Recorded);
        Assert.Equal(10, prepared.MaxCompletionTokens);
        Assert.DoesNotContain(prepared.Messages, message =>
            message.Kind == HarnessMessageKind.RuntimeInstruction
            || message.Content?.Contains(
                "[Harness context status]", StringComparison.Ordinal) == true);
        Assert.Equal(2, metrics.CountCalls);
        Assert.Equal(1, capability.CallCount);
    }

    [Fact]
    public async Task RunAdmissionRejectsRuntimeStatusWithoutItsRunsFrameRecorder()
    {
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("current question").WithSource(Guid.NewGuid())
        };

        // An unrecorded status could not be replayed by later rebuilds.
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, new RecordingMetrics(),
            new StaticRuntimeSettingsAccessor(50), new RuntimeContextStatusService(),
            new RecordingCapability(_ => Task.FromResult(true)), CancellationToken.None));
    }

    // A run admission whose input has no frame yet; recording succeeds.
    private static RuntimeStatusSink Sink(IReadOnlyList<HarnessMessage> messages) =>
        new(TestWorkspaces.Owner, messages.Single(message => message.Kind == HarnessMessageKind.User).SourceMessageId!.Value,
            false, (_, _, _) => Task.FromResult(true));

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

    [Fact]
    public void TheToolUseNudgeNamesOnlyTheToolAreasTheConversationHas()
    {
        Assert.Equal("", RuntimeContextStatusService.ToolUseNudge(null));
        Assert.Equal("", RuntimeContextStatusService.ToolUseNudge([]));
        var plain = RuntimeContextStatusService.ToolUseNudge(HarnessToolCatalog.ForConversation(false, false));
        Assert.Equal("Tools come first: if a tool can do or answer the next message (web lookups, memory, schedules, files), " +
            "call it now, before any reply text, and answer from its result. " +
            "Never claim an action, lookup or result you did not get from a tool this turn. " +
            "When the user is to pick from options, call ask_user instead of listing them in text.\n", plain);
        var voice = RuntimeContextStatusService.ToolUseNudge(HarnessToolCatalog.ForConversation(false, true, cloakVoice: true));
        Assert.Contains("(web lookups, memory, schedules, files, streams, music)", voice);
        var text = RuntimeContextStatusService.ToolUseNudge(HarnessToolCatalog.ForConversation(false, true));
        Assert.Contains("(web lookups, memory, schedules, files, streams)", text);
        Assert.DoesNotContain("music", text);
        Assert.Contains("next message, call it now", RuntimeContextStatusService.ToolUseNudge([AskUserTool.ToolDefinition]));
        // The choice rule follows ask_user: a member's catalogue has no ask_user and no rule.
        Assert.EndsWith(RuntimeContextStatusService.ChoiceRule + "\n",
            RuntimeContextStatusService.ToolUseNudge([AskUserTool.ToolDefinition]));
        Assert.DoesNotContain("ask_user", RuntimeContextStatusService.ToolUseNudge(HarnessToolCatalog.ForConversation(true, false)));
        // Inside the frame, right before its closing line; a status without tools carries none.
        var status = new RuntimeContextStatusService();
        var framed = status.Create(1_000, 262_144, tools: HarnessToolCatalog.All);
        Assert.EndsWith(RuntimeContextStatusService.ChoiceRule + "\n[/Harness context status]", framed);
        Assert.DoesNotContain("Tools come first", status.Create(1_000, 262_144));
    }

    // A multi-user run's tool line ends with the rule against echoing the speaker's prefixed message; every other run's
    // frame is unchanged byte for byte.
    [Fact]
    public void AMultiUserRunsToolLineEndsWithTheNoEchoRule()
    {
        var tools = HarnessToolCatalog.ForConversation(false, true, cloakVoice: true);
        var plain = RuntimeContextStatusService.ToolUseNudge(tools);
        Assert.Equal(plain, RuntimeContextStatusService.ToolUseNudge(tools, multiUserChannel: false));
        Assert.Equal(plain[..^1] + " Write only your own reply: never repeat the message or its [user: NAME]: prefix. " +
            "To \"[user: Sam]: hi\" reply \"Hey Sam!\", not \"[user: Sam]: hi\".\n",
            RuntimeContextStatusService.ToolUseNudge(tools, multiUserChannel: true));
        Assert.Equal(MultiUserChannel.FrameRule + "\n", RuntimeContextStatusService.ToolUseNudge([], multiUserChannel: true));
        var status = new RuntimeContextStatusService();
        Assert.EndsWith(MultiUserChannel.FrameRule + "\n[/Harness context status]",
            status.Create(1_000, 262_144, tools: tools, multiUserChannel: true));
    }

    [Fact]
    public async Task AMultiUserRunRecordsTheNoEchoRuleInItsStatus()
    {
        var input = Guid.NewGuid();
        var recorded = new List<string>();
        var sink = new RuntimeStatusSink(TestWorkspaces.Owner, input, false, (_, content, _) =>
        {
            recorded.Add(content);
            return Task.FromResult(true);
        }, multiUserChannel: true);
        var messages = new List<HarnessMessage> { HarnessMessage.Instruction("policy"), HarnessMessage.User("[user: Sam]: hi").WithSource(input) };

        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, new RecordingMetrics(),
            new StaticRuntimeSettingsAccessor(50), new RuntimeContextStatusService(), new RecordingCapability(_ => Task.FromResult(true)),
            CancellationToken.None, statusSink: sink);

        var frame = Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.Contains(MultiUserChannel.FrameRule, frame.Content, StringComparison.Ordinal);
        Assert.Equal(frame.Content, Assert.Single(recorded));
    }

    // A cron run's status names the scheduler's deadline (ScheduledRunTimeLimit) before its closing marker, in the recorded frame.
    [Fact]
    public async Task ACronRunRecordsItsDeadlineInItsStatus()
    {
        var input = Guid.NewGuid();
        var recorded = new List<string>();
        var line = ScheduledRunTimeLimit.StatusLine(new DateTime(2026, 11, 20, 19, 0, 0, DateTimeKind.Utc), 3_600, InstanceTimeZone.Named("UTC"));
        Assert.Equal("Scheduled run: 60-minute limit, ends 2026-11-20 19:00 UTC. Pace the work so the final reply is written before then.", line);
        var sink = new RuntimeStatusSink(TestWorkspaces.Owner, input, false, (_, content, _) =>
        {
            recorded.Add(content);
            return Task.FromResult(true);
        }, scheduleLine: line);
        var messages = new List<HarnessMessage> { HarnessMessage.Instruction("policy"), HarnessMessage.User("Sweep.").WithSource(input) };

        var prepared = await RunWorker.PreparePromptAsync(
            Provider(), messages, HarnessToolChoice.Auto, new RecordingMetrics(),
            new StaticRuntimeSettingsAccessor(50), new RuntimeContextStatusService(), new RecordingCapability(_ => Task.FromResult(true)),
            CancellationToken.None, statusSink: sink);

        var frame = Assert.Single(prepared.Messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.EndsWith(line + "\n[/Harness context status]", frame.Content, StringComparison.Ordinal);
        Assert.Equal(frame.Content, Assert.Single(recorded));
    }

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
