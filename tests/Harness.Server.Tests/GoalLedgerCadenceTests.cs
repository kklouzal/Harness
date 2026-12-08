using Xunit;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Text.Json;

namespace Harness.Server.Tests;

public sealed class GoalLedgerCadenceTests
{
    [PostgreSqlFact]
    public async Task ObserverSerializesOnlyItsConversationAndReleasesCancelledWaiters()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-concurrency-{Guid.NewGuid():N}", "Ledger concurrency owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<GoalLedgerProjection?>? first = null;
        Task<GoalLedgerProjection?>? same = null;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, CancellationToken.None))!;
            var pairs = new[] { (Conversation: Guid.NewGuid(), Run: Guid.NewGuid()), (Conversation: Guid.NewGuid(), Run: Guid.NewGuid()) };
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            foreach (var pair in pairs)
            {
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Concurrent ledger', 'Complete the work.');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Concurrent ledger');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                    VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Preserve this goal.');
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("conversation", pair.Conversation);
                seed.Parameters.AddWithValue("run", pair.Run);
                await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var plugin = new CadencePlugin(provider.Type, false) { FirstCompletionStarted = started, ReleaseFirstCompletion = release };
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));
            Task<GoalLedgerProjection?> Observe(int index, CancellationToken token) => observer.ObserveAsync(
                owner.Id, pairs[index].Conversation, pairs[index].Run, false, token);
            first = Observe(0, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            same = Observe(0, TestContext.Current.CancellationToken);
            using (var cancelled = new CancellationTokenSource())
            {
                var waiter = Observe(0, cancelled.Token);
                await cancelled.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            }
            // This must finish while the first provider call remains blocked. There
            // is no polling or timing-based assumption about semaphore acquisition.
            Assert.NotNull(await Observe(1, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
            Assert.Equal(2, plugin.ObserverCalls);
            Assert.False(same.IsCompleted);
            release.TrySetResult();
            Assert.Equal(await first, await same);
            Assert.Equal(2, plugin.ObserverCalls); // The serialized repeat is a no-op.
            Assert.NotNull(await Observe(0, TestContext.Current.CancellationToken));
            Assert.Equal(2, plugin.ObserverCalls);
            var leases = Assert.IsAssignableFrom<System.Collections.IDictionary>(
                typeof(GoalLedgerObserver).GetField("observationLeases",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(observer));
            Assert.Empty(leases);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                await Task.WhenAll(new[] { first, same }.OfType<Task<GoalLedgerProjection?>>());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }

    [PostgreSqlFact]
    public Task DeferredActiveRoundsAwaitEveryBoundaryAndObserveFinalOutput() => VerifyRunAsync(false);

    [PostgreSqlFact]
    public Task DeferredShadowRoundsAwaitEveryBoundaryWithoutInjectingGoals() => VerifyRunAsync(false, shadow: true);

    [PostgreSqlFact]
    public Task NativeBubbleAndToolObserveWithoutMutatingTheLiveProviderRequest() => VerifyNativeRunAsync();

    [PostgreSqlFact]
    public Task NativeShadowToolWaitsWithoutInjectingGoals() => VerifyNativeRunAsync(shadow: true);

    [PostgreSqlFact]
    public Task NativeMalformedReceiptWaitsForGoalObservation() => VerifyNativeRunAsync(malformed: true);

    [PostgreSqlFact]
    public Task NativeFailedToolObservationPreservesProviderContinuation() => VerifyNativeRunAsync(failTool: true);

    [PostgreSqlFact]
    public Task NativeShadowFailedToolObservationPreservesProviderContinuation() => VerifyNativeRunAsync(shadow: true, failTool: true);

    [PostgreSqlFact]
    public Task NativeTerminalQuestionSurvivesFailedFinalObservation() => VerifyNativeRunAsync(failTool: true, terminal: true);

    [PostgreSqlFact]
    public Task NativeShadowTerminalQuestionSurvivesFailedFinalObservation() => VerifyNativeRunAsync(shadow: true, failTool: true, terminal: true);

    private static async Task VerifyNativeRunAsync(bool shadow = false, bool malformed = false, bool failTool = false, bool terminal = false)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-native-cadence-{Guid.NewGuid():N}", "Native ledger cadence");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var root = Directory.CreateTempSubdirectory("harness-native-ledger-cadence-").FullName;
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id,owner_user_id,name,system_prompt)
                VALUES (@agent,@owner,'Native cadence','Complete the requested work.');
                INSERT INTO conversations (id,owner_user_id,agent_id,title)
                VALUES (@conversation,@owner,@agent,'Native cadence');
                INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at)
                VALUES (@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Verify the task and report the result.');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync(token);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null,
                provider.RequestTimeout, AgentId: agent);
            var enteredToolObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseToolObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var plugin = new CadencePlugin(provider.Type, false)
            {
                BeforeCompletion = async (call, cancellationToken) =>
                {
                    if (call != 3) return;
                    if (!terminal)
                    {
                        enteredToolObservation.TrySetResult();
                        await releaseToolObservation.Task.WaitAsync(cancellationToken);
                    }
                    if (failTool) throw new InvalidOperationException("Native tool goal observation failed.");
                }
            };
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var subscription = broadcaster.Subscribe(owner.Id, conversation)!;
            var observer = new GoalLedgerObserver(new(shadow ? GoalLedgerRolloutMode.Shadow : GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));
            var clock = new GoalLedgerRefreshSessionTests.ManualTimeProvider();
            var executor = new NativeCadenceExecutor(provider.Type, async (request, cancellationToken) =>
            {
                Assert.Equal(1, plugin.ObserverCalls);
                var originalMessages = request.Messages.ToArray();
                var originalContent = string.Join('\n', originalMessages.Select(message => message.Content));
                if (shadow) Assert.DoesNotContain("CADENCE_LEDGER_", originalContent);
                else Assert.Contains("CADENCE_LEDGER_1", originalContent);
                await request.ToolCompositionCallback!(true);
                await request.OutputCompletedCallback!([
                    new(true, "PRIVATE_REASONING_MUST_NOT_BE_OBSERVED"),
                    new(false, "NATIVE_DURABLE_PROGRESS")], cancellationToken);
                Assert.Null(clock.Due);
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(1, plugin.ObserverCalls);
                await request.ToolCompositionCallback!(false);
                clock.Advance(TimeSpan.FromSeconds(2));
                // Observe persisted state-change notifications, not provider-call
                // completion: only the former follows the ledger transaction.
                while (true)
                {
                    await subscription.DurableStateChanges.ReadAsync(cancellationToken)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                    await using var verify = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM conversation_goal_ledger_updates
                            WHERE owner_user_id=@owner AND conversation_id=@conversation
                              AND status='succeeded' AND revision=2),
                            (SELECT status FROM runs WHERE id=@run);
                        """, connection);
                    verify.Parameters.AddWithValue("owner", owner.Id);
                    verify.Parameters.AddWithValue("conversation", conversation);
                    verify.Parameters.AddWithValue("run", run);
                    await using var reader = await verify.ExecuteReaderAsync(cancellationToken);
                    Assert.True(await reader.ReadAsync(cancellationToken));
                    Assert.Equal("running", reader.GetString(1));
                    if (reader.GetBoolean(0)) break;
                }
                Assert.Equal(2, plugin.ObserverCalls);
                Assert.Contains("NATIVE_DURABLE_PROGRESS", plugin.ObserverPayloads[1]);
                Assert.DoesNotContain("PRIVATE_REASONING_MUST_NOT_BE_OBSERVED", plugin.ObserverPayloads[1]);
                Assert.Equal(originalMessages, request.Messages);
                Assert.Equal(originalContent, string.Join('\n', request.Messages.Select(message => message.Content)));
                Assert.DoesNotContain("CADENCE_LEDGER_2", originalContent);
                if (terminal)
                {
                    var question = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("native-cadence-question", AskUserTool.Name,
                            """{"prompt":"Choose a release lane.","choices":[{"label":"Canary"},{"label":"Stable"}]}"""), []), cancellationToken);
                    Assert.True(question.Success);
                    Assert.Equal(2, plugin.ObserverCalls);
                    return new HarnessTurnResult("native-cadence-thread", "native-cadence-turn",
                        null, null, [], new(null, null, null), HarnessFinishReason.Completed, []);
                }
                var tool = request.OrderedToolCallback!(new HarnessToolInvocation(
                    new HarnessToolCall("native-cadence-tool", ContextTools.StatusName, malformed ? "{" : "{}"), []), cancellationToken);
                try
                {
                    await enteredToolObservation.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                    Assert.False(tool.IsCompleted);
                    Assert.Contains(ContextTools.StatusName, plugin.ObserverPayloads[2]);
                    Assert.Equal(originalMessages, request.Messages);
                }
                finally { releaseToolObservation.TrySetResult(); }
                var response = await tool;
                Assert.Equal(!malformed, response.Success);
                Assert.Equal(3, plugin.ObserverCalls);
                return new HarnessTurnResult("native-cadence-thread", "native-cadence-turn",
                    "Verification complete.", null, [], new(null, null, null), HarnessFinishReason.Completed,
                    [new(false, "Verification complete.")]);
            });
            var execution = RunWorker.ExecuteClaimedRunAsync(connectionString, TestWorkspaces.Create(root), claim,
                executor, plugin, ProviderCapabilities.InlineToolExecution | ProviderCapabilities.NativeContinuation,
                deltaBroadcaster: broadcaster, cancellationToken: token,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                providerNativeContinuation: executor, timeProvider: clock,
                goalLedgerObserver: observer, contextStatusService: new(new()));
            if (terminal)
            {
                await execution;
                Assert.Equal(3, plugin.ObserverCalls);
                Assert.Contains("Choose a release lane.", plugin.ObserverPayloads[2]);
                await using var verify = new NpgsqlCommand("""
                    SELECT status FROM runs WHERE id=@run;
                    SELECT content FROM messages WHERE run_id=@run AND role='assistant' ORDER BY run_sequence DESC LIMIT 1;
                    """, connection);
                verify.Parameters.AddWithValue("run", run);
                await using var reader = await verify.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.True(await reader.NextResultAsync(token));
                Assert.True(await reader.ReadAsync(token));
                Assert.Contains("Choose a release lane.", reader.GetString(0));
            }
            else if (failTool)
            {
                await execution;
                await using var warning = new NpgsqlCommand("SELECT status,goal_ledger_error FROM runs WHERE id=@run", connection);
                warning.Parameters.AddWithValue("run", run);
                await using var reader = await warning.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Equal(shadow, reader.IsDBNull(1));
            }
            else
            {
                await execution;
                Assert.Equal(4, plugin.ObserverCalls);
                Assert.Contains("Verification complete.", plugin.ObserverPayloads[3]);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class NativeCadenceExecutor(string providerType,
        Func<HarnessTurnRequest, CancellationToken, Task<HarnessTurnResult>> execute)
        : IProviderTurnExecutor, IProviderNativeContinuationCapability
    {
        public string ProviderType => providerType;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider,
            HarnessTurnRequest request, CancellationToken cancellationToken) => execute(request, cancellationToken);
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken)
            => Task.FromResult("native-ledger-cadence-test");
    }

    [PostgreSqlFact]
    public Task FailedFinalObservationDoesNotFailCompletedMainWork() => VerifyRunAsync(true);

    [PostgreSqlFact]
    public Task FailedShadowFinalObservationDoesNotFailCompletedMainWork() => VerifyRunAsync(true, shadow: true);

    [PostgreSqlFact]
    public Task FailedInitialGoalObservationContinuesWithoutProjection() => VerifyRunAsync(false, failedBoundary: 1);

    [PostgreSqlFact]
    public Task FailedDeferredGoalObservationPreservesPreviouslyDeliveredGuidance() => VerifyRunAsync(false, failedBoundary: 2);

    [PostgreSqlFact]
    public Task FailedShadowInitialGoalObservationContinues() => VerifyRunAsync(false, shadow: true, failedBoundary: 1);

    [PostgreSqlFact]
    public Task MidRunGoalNoticesPreserveTheInitialSystemRuntimeSnapshot() =>
        VerifyRunAsync(false, verifyStableRuntimeCarrier: true);

    [PostgreSqlFact]
    public Task MidRunGoalNoticesPreserveTheInitialUserPrefixedRuntimeSnapshot() =>
        VerifyRunAsync(false, verifyStableRuntimeCarrier: false);

    [PostgreSqlFact]
    public Task FailedGuidanceReceiptKeepsTheSerializedSystemCarrierAcrossDeferredRequests() =>
        VerifyRunAsync(false, verifyStableRuntimeCarrier: true, failGuidanceReceipt: true);

    [PostgreSqlFact]
    public Task FailedGuidanceReceiptKeepsTheSerializedUserCarrierAcrossDeferredRequests() =>
        VerifyRunAsync(false, verifyStableRuntimeCarrier: false, failGuidanceReceipt: true);

    private static async Task VerifyRunAsync(bool failFinal, bool shadow = false, int? failedBoundary = null,
        bool? verifyStableRuntimeCarrier = null, bool failGuidanceReceipt = false)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-cadence-{Guid.NewGuid():N}", "Ledger cadence owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var root = Directory.CreateTempSubdirectory("harness-ledger-cadence-").FullName;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(
                owner.Id, CancellationToken.None))!;
            var agent = Guid.NewGuid();
            var conversation = Guid.NewGuid();
            var run = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Cadence', 'Complete the requested work.');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Cadence');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Inspect context four times, then finish.');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var claim = new RunWorker.RunClaim(run, owner.Id, conversation, provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null,
                provider.RequestTimeout, AgentId: agent);
            var entered = Enumerable.Range(0, 6).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var releases = Enumerable.Range(0, 6).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var clock = new FrozenTimeProvider();
            var plugin = new CadencePlugin(provider.Type, failFinal)
            {
                Shadow = shadow,
                FailedBoundary = failedBoundary,
                VerifyStableRuntimeCarrier = verifyStableRuntimeCarrier,
                StopGuidanceAfterFirstInput = failGuidanceReceipt,
                AfterMainInput = failGuidanceReceipt ? async (call, token) =>
                {
                    if (call != 1) return;
                    // The main provider already received the first request. A
                    // competing audit version makes its receipt write fail,
                    // independently of canonical goals and source epoch.
                    await using var concurrent = new NpgsqlConnection(connectionString);
                    await concurrent.OpenAsync(token);
                    await using var conflict = new NpgsqlCommand("""
                        UPDATE goal_guidance_contexts SET version=version+1
                        WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run)
                            AND jsonb_typeof(payload->'pending')='object';
                        """, concurrent);
                    conflict.Parameters.AddWithValue("run", run);
                    Assert.Equal(1, await conflict.ExecuteNonQueryAsync(token));
                }
                : null,
                BeforeCompletion = async (call, token) =>
                {
                    entered[call - 1].TrySetResult();
                    await releases[call - 1].Task.WaitAsync(token);
                    if (verifyStableRuntimeCarrier is not null) clock.Advance(TimeSpan.FromMinutes(1));
                    if (call == failedBoundary) throw new InvalidOperationException("Goal boundary observation failed.");
                }
            };
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(shadow ? GoalLedgerRolloutMode.Shadow : GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));

            var execution = RunWorker.ExecuteClaimedRunAsync(connectionString, TestWorkspaces.Create(root), claim,
                plugin, plugin, ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                timeProvider: clock,
                goalLedgerObserver: observer, contextStatusService: new(new()),
                runtimeContextStatusService: verifyStableRuntimeCarrier is null ? null : new RuntimeContextStatusService(clock),
                providerRuntimeSystemMessage: verifyStableRuntimeCarrier is bool supportsSystem ? new LateSystemCapability(supportsSystem) : null);

            try
            {
                for (var boundary = 0; boundary < 6; boundary++)
                {
                    await entered[boundary].Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                    Assert.Equal(Math.Min(boundary, 5), plugin.MainCalls);
                    Assert.False(execution.IsCompleted);
                    releases[boundary].TrySetResult();
                }
                await execution;
            }
            finally
            {
                foreach (var release in releases) release.TrySetResult();
                await execution;
            }
            Assert.Equal(5, plugin.MainCalls);
            Assert.Equal(6, plugin.ObserverCalls);
            Assert.Contains("CADENCE_FINAL_OUTCOME", plugin.ObserverPayloads[^1], StringComparison.Ordinal);
            Assert.Contains("tool", plugin.ObserverPayloads[1], StringComparison.OrdinalIgnoreCase);
            await using var verify = new NpgsqlCommand("SELECT status FROM runs WHERE id=@run", connection);
            verify.Parameters.AddWithValue("run", run);
            Assert.Equal("succeeded", await verify.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            if (failedBoundary is not null || failFinal)
            {
                await using var warning = new NpgsqlCommand("SELECT goal_ledger_error FROM runs WHERE id=@run", connection);
                warning.Parameters.AddWithValue("run", run);
                var value = await warning.ExecuteScalarAsync(TestContext.Current.CancellationToken);
                if (shadow) Assert.Equal(DBNull.Value, value);
                else Assert.IsType<string>(value);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Registry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class CadencePlugin(string type, bool failFinal) : IProviderPlugin,
        IProviderPromptMetricsCapability, IProviderTextCompletionCapability,
        IProviderFunctionSubmissionCapability, IProviderTurnExecutor
    {
        public string ProviderType => type;
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Ledger cadence",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.FunctionSubmission, []);
        internal int MainCalls { get; private set; }
        private int lastDeliveredBoundary;
        internal bool Shadow { get; init; }
        internal bool? VerifyStableRuntimeCarrier { get; init; }
        internal bool StopGuidanceAfterFirstInput { get; init; }
        internal Func<int, CancellationToken, Task>? AfterMainInput { get; init; }
        private string[]? previousWireMessages;
        internal int? FailedBoundary { get; init; }
        internal Func<int, CancellationToken, Task>? BeforeCompletion { get; init; }
        private int observerCalls;
        internal int ObserverCalls => Volatile.Read(ref observerCalls);
        internal TaskCompletionSource? FirstCompletionStarted { get; init; }
        internal TaskCompletionSource? ReleaseFirstCompletion { get; init; }
        internal List<string> ObserverPayloads { get; } = [];
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 32_768), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            Assert.Empty(tools);
            return CountPlainPromptTokensAsync(provider, messages, token);
        }

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false,
                Function: PersistentGoalLedgerContract.SubmissionFunction), options);
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Structured completion required.");
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(new HarnessTextCompletionOptions(false,
                Function: PersistentGoalLedgerContract.SubmissionFunction), options with { Attribution = null });
            Assert.Equal(ProviderCallPurpose.GoalLedger, options.Attribution?.Purpose);
            var call = Interlocked.Increment(ref observerCalls);
            lock (ObserverPayloads) ObserverPayloads.Add(messages[1].Content!);
            if (call == 1 && FirstCompletionStarted is not null)
            {
                FirstCompletionStarted.TrySetResult();
                await ReleaseFirstCompletion!.Task.WaitAsync(cancellationToken);
            }
            if (BeforeCompletion is not null) await BeforeCompletion(call, cancellationToken);
            var ledger = GoalLedgerTestDelta.FromPrompt(messages[1].Content!,
                $"CADENCE_LEDGER_{call}", "Inspect context boundary " + call);
            if (failFinal && MainCalls == 5) throw new InvalidOperationException("Final goal provider unavailable.");
            return new HarnessTextCompletion(ledger,
                HarnessFinishReason.Completed, new HarnessTextUsage(100, 30, 130));
        }
        public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken)
        {
            MainCalls++;
            Assert.Equal(MainCalls, ObserverCalls);
            var content = string.Join('\n', request.Messages.Select(message => message.Content));
            HarnessTranscript.Validate(request.Messages);
            if (VerifyStableRuntimeCarrier is bool systemRole)
            {
                Assert.Equal(systemRole, request.Messages.Any(message => message.Kind == HarnessMessageKind.RuntimeInstruction));
                Assert.All(request.Messages.Where(message => message.Kind == HarnessMessageKind.GoalGuidance),
                    message => Assert.Equal(systemRole, message.GoalSystemRole));
                var translated = OpenAiChatMessageTranslator.Translate(request.Messages)
                    .Select(message => JsonSerializer.Serialize(message)).ToArray();
                Assert.Contains(translated, message => message.Contains("[Harness context status]", StringComparison.Ordinal));
                if (previousWireMessages is not null)
                {
                    Assert.True(translated.Length > previousWireMessages.Length);
                    Assert.Equal(previousWireMessages, translated.Take(previousWireMessages.Length));
                }
                previousWireMessages = translated;
            }
            if (Shadow) Assert.DoesNotContain("CADENCE_LEDGER_", content, StringComparison.Ordinal);
            else
            {
                // Each fixture result changes the actual goal outcome, not just
                // a progress label. Critical updates reach the next request;
                // prior acknowledged guidance remains in the stable prefix.
                if (ObserverCalls != FailedBoundary && (!StopGuidanceAfterFirstInput || MainCalls == 1))
                    lastDeliveredBoundary = ObserverCalls;
                if (StopGuidanceAfterFirstInput)
                {
                    Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.GoalGuidance);
                    if (MainCalls > 1) Assert.DoesNotContain($"CADENCE_LEDGER_{MainCalls}", content);
                }
                if (lastDeliveredBoundary == 0) Assert.DoesNotContain("CADENCE_LEDGER_", content, StringComparison.Ordinal);
                else Assert.Contains($"CADENCE_LEDGER_{lastDeliveredBoundary}", content, StringComparison.Ordinal);
                if (ObserverCalls == FailedBoundary)
                    Assert.DoesNotContain($"CADENCE_LEDGER_{ObserverCalls}", content, StringComparison.Ordinal);
                Assert.All(request.Messages.Where(message => message.Kind == HarnessMessageKind.User),
                    message => Assert.DoesNotContain("CADENCE_LEDGER_", message.Content));
                if (MainCalls > 1 && FailedBoundary != 1) Assert.Contains("CADENCE_LEDGER_1", content);
            }
            if (AfterMainInput is not null) await AfterMainInput(MainCalls, cancellationToken);
            return MainCalls <= 4
                ? new HarnessTurnResult(null, null, null, null,
                    [new($"cadence-{MainCalls}", ContextTools.StatusName, "{}")],
                    new(null, null, null), HarnessFinishReason.ToolCalls)
                : new HarnessTurnResult(null, null, "CADENCE_FINAL_OUTCOME", null, [],
                    new(null, null, null), HarnessFinishReason.Completed);
        }
    }

    // Freeze debounce timers so only explicit iteration boundaries advance the ledger.
    private sealed class FrozenTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override long GetTimestamp() => 0;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private sealed class LateSystemCapability(bool supported) : IProviderRuntimeSystemMessageCapability
    {
        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(supported);
        }
    }

    [Fact]
    public void AdditiveGuidancePreservesOriginalUserStatusAndInterveningEvidence()
    {
        var canonical = HarnessMessage.User("Continue the implementation.").WithSource(Guid.NewGuid());
        var runtime = HarnessMessage.RuntimeInstruction("Existing immutable runtime status");
        var assistant = HarnessMessage.Assistant("Verified the change.").WithSource(Guid.NewGuid());
        var steering = HarnessMessage.User("Preserve the API contract too.").WithSource(Guid.NewGuid());
        var messages = new[] { HarnessMessage.Instruction("System"), runtime, canonical, assistant, steering };
        var initial = new GoalGuidanceFrame(Guid.NewGuid(), canonical.SourceMessageId!.Value, true, "initial goal state",
            false, true, 16, "tokens", 1, DateTimeOffset.UnixEpoch);
        var update = new GoalGuidanceFrame(Guid.NewGuid(), steering.SourceMessageId!.Value, true, "new goal state",
            false, true, 16, "tokens", 2, DateTimeOffset.UnixEpoch.AddMinutes(1));
        var first = GoalGuidance.Project(messages, [initial]);
        var refreshed = GoalGuidance.Project(first, [initial, update]);
        var ordinary = refreshed.Where(message => message.Kind != HarnessMessageKind.GoalGuidance).ToArray();
        Assert.Equal(messages.Length, ordinary.Length);
        for (var index = 0; index < messages.Length; index++) Assert.Same(messages[index], ordinary[index]);
        Assert.Same(runtime, Assert.Single(refreshed, message => message.Kind == HarnessMessageKind.RuntimeInstruction));
        Assert.Equal(2, refreshed.Count(message => message.Kind == HarnessMessageKind.GoalGuidance));
        Assert.Equal("initial goal state", Assert.Single(first, message => message.Kind == HarnessMessageKind.GoalGuidance).Content);
        Assert.Equal("Continue the implementation.", canonical.Content);
        Assert.Equal("Preserve the API contract too.", steering.Content);
        HarnessTranscript.Validate(refreshed);
    }

    [Fact]
    public void SourceAnchorsDoNotRewriteEqualTextOrUserQuotedGoalMarkers()
    {
        var unrelated = HarnessMessage.User("[Harness goal update]\noriginal").WithSource(Guid.NewGuid());
        var anchored = HarnessMessage.User(unrelated.Content!).WithSource(Guid.NewGuid());
        var frame = new GoalGuidanceFrame(Guid.NewGuid(), anchored.SourceMessageId!.Value, true,
            "Actual managed guidance", false, true, 16, "tokens", 1, DateTimeOffset.UnixEpoch);
        var input = new[] { unrelated, anchored };
        var result = GoalGuidance.Project(input, [frame]);
        Assert.Same(unrelated, result[0]);
        Assert.Equal(frame.Id, result[1].GoalDeliveryId);
        Assert.Same(anchored, result[2]);
        var wire = GoalGuidance.ForProvider(result);
        Assert.Same(unrelated, wire[0]);
        Assert.Equal("Actual managed guidance\n\n" + anchored.Content, wire[1].Content);
        Assert.Equal(unrelated.Content, anchored.Content);
    }

    [Fact]
    public void UnavailableGuidanceAnchorNeverDropsConversationData()
    {
        var message = HarnessMessage.User("New intent with a quoted ledger marker.").WithSource(Guid.NewGuid());
        var missing = new GoalGuidanceFrame(Guid.NewGuid(), Guid.NewGuid(), false, "unavailable old guidance",
            false, true, 16, "tokens", 1, DateTimeOffset.UnixEpoch);
        var result = GoalGuidance.Project([message], [missing]);
        Assert.Same(message, Assert.Single(result));
        Assert.DoesNotContain(result, item => item.Kind == HarnessMessageKind.GoalGuidance);
    }
}
