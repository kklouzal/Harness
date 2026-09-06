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
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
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
    public Task DeferredRoundsCoalesceAndFinalOutputIsObserved() => VerifyRunAsync(false);

    [PostgreSqlFact]
    public async Task NativeBubbleRefreshesLedgerMidTurnWithoutMutatingTheLiveProviderRequest()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-native-cadence-{Guid.NewGuid():N}", "Native ledger cadence");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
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
            var plugin = new CadencePlugin(provider.Type, false);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var subscription = broadcaster.Subscribe(owner.Id, conversation)!;
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));
            var clock = new GoalLedgerRefreshSessionTests.ManualTimeProvider();
            var executor = new NativeCadenceExecutor(provider.Type, async (request, cancellationToken) =>
            {
                Assert.Equal(1, plugin.ObserverCalls);
                var originalMessages = request.Messages.ToArray();
                var originalContent = string.Join('\n', originalMessages.Select(message => message.Content));
                Assert.Contains("CADENCE_LEDGER_1", originalContent);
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
                return new HarnessTurnResult("native-cadence-thread", "native-cadence-turn",
                    "Verification complete.", null, [], new(null, null, null), HarnessFinishReason.Completed,
                    [new(false, "Verification complete.")]);
            });
            await RunWorker.ExecuteClaimedRunAsync(connectionString, new(root), claim,
                executor, plugin, ProviderCapabilities.InlineToolExecution | ProviderCapabilities.NativeContinuation,
                deltaBroadcaster: broadcaster, cancellationToken: token,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                providerNativeContinuation: executor, timeProvider: clock,
                goalLedgerObserver: observer, contextStatusService: new(new()));
            Assert.Equal(3, plugin.ObserverCalls);
            Assert.Contains("Verification complete.", plugin.ObserverPayloads[2]);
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

    private static async Task VerifyRunAsync(bool failFinal)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"ledger-cadence-{Guid.NewGuid():N}", "Ledger cadence owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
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
            var plugin = new CadencePlugin(provider.Type, failFinal);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()),
                new(configuration), new Registry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));

            await RunWorker.ExecuteClaimedRunAsync(connectionString, new(root), claim,
                plugin, plugin, ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                timeProvider: new FrozenTimeProvider(),
                goalLedgerObserver: observer, contextStatusService: new(new()));

            Assert.Equal(5, plugin.MainCalls);
            Assert.Equal(2, plugin.ObserverCalls);
            Assert.Contains("CADENCE_FINAL_OUTCOME", plugin.ObserverPayloads[^1], StringComparison.Ordinal);
            Assert.Contains("tool", plugin.ObserverPayloads[1], StringComparison.OrdinalIgnoreCase);
            await using var verify = new NpgsqlCommand("SELECT status FROM runs WHERE id=@run", connection);
            verify.Parameters.AddWithValue("run", run);
            Assert.Equal("succeeded", await verify.ExecuteScalarAsync(TestContext.Current.CancellationToken));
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
        IProviderStructuredOutputCapability, IProviderTurnExecutor
    {
        public string ProviderType => type;
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Ledger cadence",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion | ProviderCapabilities.StructuredOutput, []);
        internal int MainCalls { get; private set; }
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
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(100);
        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Structured completion required.");
        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref observerCalls);
            lock (ObserverPayloads) ObserverPayloads.Add(messages.Last().Content!);
            if (call == 1 && FirstCompletionStarted is not null)
            {
                FirstCompletionStarted.TrySetResult();
                await ReleaseFirstCompletion!.Task.WaitAsync(cancellationToken);
            }
            var ledger = JsonSerializer.Serialize(new
            {
                focus = $"CADENCE_LEDGER_{call}",
                goals = new[] { new { outcome = "Inspect context", state = "active", details = Array.Empty<object>() } }
            });
            return new HarnessTextCompletion(failFinal && MainCalls == 5 ? "invalid JSON" : ledger,
                HarnessFinishReason.Completed, new HarnessTextUsage(100, 30, 130));
        }
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken)
        {
            MainCalls++;
            Assert.Equal(1, ObserverCalls);
            var content = string.Join('\n', request.Messages.Select(message => message.Content));
            Assert.Contains($"CADENCE_LEDGER_{ObserverCalls}", content, StringComparison.Ordinal);
            Assert.Equal(1, content.Split("CADENCE_LEDGER_", StringSplitOptions.None).Length - 1);
            return Task.FromResult(MainCalls <= 4
                ? new HarnessTurnResult(null, null, null, null,
                    [new($"cadence-{MainCalls}", ContextTools.StatusName, "{}")],
                    new(null, null, null), HarnessFinishReason.ToolCalls)
                : new HarnessTurnResult(null, null, "CADENCE_FINAL_OUTCOME", null, [],
                    new(null, null, null), HarnessFinishReason.Completed));
        }
    }

    // Fast rounds do not advance the debounce clock; the final durable refresh
    // must consume all their evidence in one call irrespective of database speed.
    private sealed class FrozenTimeProvider : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Fact]
    public void RefreshRestoresOnlyItsProjectedUserAndPreservesInterveningEvidence()
    {
        var canonical = HarnessMessage.User("Continue the implementation.");
        var projected = HarnessMessage.User("old ledger\n\nold status\n\n" + canonical.Content);
        var assistant = HarnessMessage.Assistant("Verified the change.");
        var steering = HarnessMessage.User("Preserve the API contract too.");
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction("System"),
            HarnessMessage.RuntimeInstruction("old runtime status"),
            projected,
            assistant,
            steering
        };

        RunWorker.RestoreProjectedPromptUser(messages, canonical, projected);

        Assert.Same(canonical, messages[1]);
        Assert.Same(assistant, messages[2]);
        Assert.Same(steering, messages[3]);
        Assert.DoesNotContain(messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction);
        Assert.True(TransientPromptEnvelope.TryProject(messages, ["new ledger"], false, out var refreshed));
        Assert.Equal("new ledger\n\n" + steering.Content, refreshed[^1].Content);
        Assert.DoesNotContain(refreshed, message => message.Content?.Contains("old ledger", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void RefreshDoesNotRewriteAnEqualButUnrelatedUserMessage()
    {
        var canonical = HarnessMessage.User("original");
        var projected = HarnessMessage.User("ledger\n\noriginal");
        var unrelated = HarnessMessage.User(projected.Content!);
        var messages = new List<HarnessMessage> { unrelated, projected };

        RunWorker.RestoreProjectedPromptUser(messages, canonical, projected);

        Assert.Same(unrelated, messages[0]);
        Assert.Same(canonical, messages[1]);
    }

    [Fact]
    public void RefreshRejectsMissingProjectionInsteadOfDroppingConversationData()
    {
        var messages = new List<HarnessMessage> { HarnessMessage.User("new intent") };
        Assert.Throws<InvalidOperationException>(() => RunWorker.RestoreProjectedPromptUser(
            messages, HarnessMessage.User("original"), HarnessMessage.User("missing projection")));
        Assert.Equal("new intent", Assert.Single(messages).Content);
    }
}
