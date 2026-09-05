using Npgsql;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task SourceEditsPreventStaleReuseAndInFlightCompletion()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"goal-edit-{Guid.NewGuid():N}", "Goal edit owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var (conversation, run) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Original request");
            var store = new GoalLedgerStore(configuration);
            var ledger = new GoalLedger("Original request", [new("Original result", "active", [])]);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null,
                CancellationToken.None);
            await store.CompleteAsync(first.AttemptId, owner.Id, conversation, ledger, null,
                CancellationToken.None);

            async Task EditAsync(Guid editedRun)
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE messages SET content='Corrected request'
                    WHERE run_id=@run AND owner_user_id=@owner AND role='user';
                    """, connection);
                command.Parameters.AddWithValue("run", editedRun);
                command.Parameters.AddWithValue("owner", owner.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            await EditAsync(run);
            var nextRun = Guid.NewGuid();
            await FinishAndStartNextAsync(connectionString, owner.Id, conversation,
                run, nextRun, Guid.NewGuid(), "Acknowledged", "Continue");
            var next = await store.BeginAsync(owner.Id, conversation, nextRun, false, null,
                CancellationToken.None);
            Assert.Null(next.PreviousLedger);
            Assert.Contains(next.Events, item => item.Content == "Corrected request");
            Assert.DoesNotContain(next.Events, item => item.Content == "Original request");

            await EditAsync(nextRun);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAsync(
                next.AttemptId, owner.Id, conversation, ledger, null, CancellationToken.None));
            await store.FailAsync(next.AttemptId, owner.Id, conversation,
                "Source changed during observation", CancellationToken.None);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ObserverRequestTimeoutCoversMetadataDiscovery()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"goal-timeout-{Guid.NewGuid():N}", "Goal timeout owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var registryStore = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registryStore.GetDefaultChatAsync(
                owner.Id, CancellationToken.None)) with
            {
                RequestTimeout = TimeSpan.FromSeconds(1)
            };
            var plugin = new ExactGoalLedgerPlugin(provider.Type) { BlockMetadata = true };
            var (conversationId, runId) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Bound every observer stage.");
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(
                new GoalLedgerSettings(GoalLedgerRolloutMode.Active,
                    new HashSet<Guid>(), new HashSet<Guid>()),
                new GoalLedgerStore(configuration), new StaticGoalLedgerRegistry(provider),
                new ProviderAdapterCatalog([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance);

            var exception = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() =>
                observer.ObserveAsync(
                    owner.Id, conversationId, runId, isolated: false,
                    CancellationToken.None));

            Assert.Contains("failed before the main provider", exception.Message,
                StringComparison.Ordinal);
            Assert.Equal(1, plugin.MetadataCallCount);
            Assert.Equal(0, plugin.CallCount);
            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT status, error
                FROM conversation_goal_ledger_updates
                WHERE run_id=@run AND owner_user_id=@owner;
                """, verify);
            command.Parameters.AddWithValue("run", runId);
            command.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("failed", reader.GetString(0));
            Assert.Equal("Goal-ledger provider timed out.", reader.GetString(1));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ObserverMakesOneStrictCallPerObservedRunAndShadowNeverProjects()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"goal-observer-{Guid.NewGuid():N}", "Goal observer owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var registryStore = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registryStore.GetDefaultChatAsync(
                owner.Id, CancellationToken.None));
            var plugin = new ExactGoalLedgerPlugin(provider.Type);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var registry = new StaticGoalLedgerRegistry(provider);
            var store = new GoalLedgerStore(configuration);
            using var broadcaster = new AssistantDeltaBroadcaster();

            var (shadowConversation, shadowRun) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Observe this in shadow.");
            var shadow = new GoalLedgerObserver(
                new GoalLedgerSettings(GoalLedgerRolloutMode.Shadow,
                    new HashSet<Guid>(), new HashSet<Guid>()),
                store, registry, adapters, broadcaster,
                NullLogger<GoalLedgerObserver>.Instance);

            Assert.Null(await shadow.ObserveAsync(
                owner.Id, shadowConversation, shadowRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(1, plugin.CallCount);
            Assert.NotNull(plugin.LastOptions?.JsonSchema);
            Assert.True(plugin.LastOptions!.DisableThinking);
            Assert.Equal(0, plugin.LastTemperature);
            Assert.Equal(HarnessPromptCaching.PreferReuse, plugin.LastPromptCaching);
            Assert.Equal(GoalLedgerSettings.MaxProviderResponseBytes,
                plugin.LastMaxResponseBytes);

            var (activeConversation, activeRun) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Observe and inject this.");
            var active = new GoalLedgerObserver(
                new GoalLedgerSettings(GoalLedgerRolloutMode.Active,
                    new HashSet<Guid>(), new HashSet<Guid>()),
                store, registry, adapters, broadcaster,
                NullLogger<GoalLedgerObserver>.Instance);

            var projection = Assert.IsType<GoalLedgerProjection>(await active.ObserveAsync(
                owner.Id, activeConversation, activeRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(2, plugin.CallCount);
            Assert.Contains("Current focus: Implement the requested feature", projection.Content,
                StringComparison.Ordinal);
            Assert.Equal(1, projection.Revision);

            plugin.CompletionContent = "not JSON";
            var (failedShadowConversation, failedShadowRun) =
                await InsertRunningConversationAsync(
                    connectionString, owner.Id, "Shadow failure must not block this run.");
            Assert.Null(await shadow.ObserveAsync(
                owner.Id, failedShadowConversation, failedShadowRun, isolated: false,
                CancellationToken.None));

            var (failedActiveConversation, failedActiveRun) =
                await InsertRunningConversationAsync(
                    connectionString, owner.Id, "Active failure must fail closed.");
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => active.ObserveAsync(
                owner.Id, failedActiveConversation, failedActiveRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(4, plugin.CallCount);

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();
            await using var verifyCommand = new NpgsqlCommand("""
                SELECT run_id, status, error
                FROM conversation_goal_ledger_updates
                WHERE owner_user_id=@owner AND run_id=ANY(@runs)
                ORDER BY run_id;
                """, verify);
            verifyCommand.Parameters.AddWithValue("owner", owner.Id);
            verifyCommand.Parameters.AddWithValue(
                "runs", new[] { failedShadowRun, failedActiveRun });
            await using var reader = await verifyCommand.ExecuteReaderAsync();
            var failures = new List<(Guid RunId, string Status, string Error)>();
            while (await reader.ReadAsync())
                failures.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            Assert.Equal(2, failures.Count);
            Assert.All(failures, failure =>
            {
                Assert.Equal("failed", failure.Status);
                Assert.Contains("invalid JSON", failure.Error, StringComparison.Ordinal);
            });
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task StorePersistsReplacementRevisionsUsesOnlyTheUnprocessedSuffixAndIsolatesCron()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"goal-ledger-{Guid.NewGuid():N}", "Goal ledger owner");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var firstRun = Guid.NewGuid();
        var firstUser = Guid.NewGuid();
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Ledger agent', 'Be exact.');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Ledger conversation');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                    VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                    INSERT INTO messages (
                        id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (@message, @owner, @conversation, @run, 0, 'user', 'Start the work.');
                    """, connection);
                command.Parameters.AddWithValue("agent", agentId);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversationId);
                command.Parameters.AddWithValue("run", firstRun);
                command.Parameters.AddWithValue("message", firstUser);
                await command.ExecuteNonQueryAsync();
            }

            var store = new GoalLedgerStore(configuration);
            var first = await store.BeginAsync(
                owner.Id, conversationId, firstRun, isolated: false, provider: null,
                CancellationToken.None);
            Assert.Equal(1, first.Revision);
            Assert.Null(first.PreviousLedger);
            Assert.False(first.EarlierEventsOmitted);
            Assert.Collection(first.Events, item =>
            {
                Assert.Equal("user", item.Role);
                Assert.Equal("Start the work.", item.Content);
            });
            var initialLedger = new GoalLedger(new string('f', 400),
                Enumerable.Range(0, 8).Select(_ =>
                    new GoalLedgerGoal(new string('g', 410), "active", [])).ToArray());
            await store.CompleteAsync(first.AttemptId, owner.Id, conversationId,
                initialLedger, new HarnessTextUsage(10, 4, 14), CancellationToken.None);

            var secondRun = Guid.NewGuid();
            var secondUser = Guid.NewGuid();
            await FinishAndStartNextAsync(
                connectionString, owner.Id, conversationId, firstRun, secondRun, secondUser,
                "Work is halfway done.", "Finish and polish it.");
            var second = await store.BeginAsync(
                owner.Id, conversationId, secondRun, isolated: false, provider: null,
                CancellationToken.None);

            Assert.Equal(2, second.Revision);
            Assert.Equal(initialLedger.Focus, second.PreviousLedger?.Focus);
            Assert.Equal(initialLedger.Goals[0].Outcome,
                second.PreviousLedger!.Goals[0].Outcome);
            Assert.Equal(["assistant", "user"], second.Events.Select(item => item.Role));
            Assert.Equal("Work is halfway done.", second.Events[0].Content);
            Assert.Equal("Finish and polish it.", second.Events[1].Content);
            await store.CompleteAsync(second.AttemptId, owner.Id, conversationId,
                new GoalLedger("Finish", [new("Complete the work", "active",
                    [new("progress", "Halfway done")])]),
                usage: null, CancellationToken.None);

            var isolatedRun = Guid.NewGuid();
            var isolatedUser = Guid.NewGuid();
            await FinishAndStartNextAsync(
                connectionString, owner.Id, conversationId, secondRun, isolatedRun, isolatedUser,
                "Ordinary turn complete.", "Run this occurrence alone.");
            var isolated = await store.BeginAsync(
                owner.Id, conversationId, isolatedRun, isolated: true, provider: null,
                CancellationToken.None);

            Assert.Equal(3, isolated.Revision);
            Assert.Null(isolated.PreviousLedger);
            Assert.Collection(isolated.Events, item =>
            {
                Assert.Equal("user", item.Role);
                Assert.Equal("Run this occurrence alone.", item.Content);
            });

            await using (var failRun = new NpgsqlConnection(connectionString))
            {
                await failRun.OpenAsync();
                await using var failRunCommand = new NpgsqlCommand("""
                    UPDATE runs
                    SET status='failed', completed_at=clock_timestamp(), error='worker failed'
                    WHERE id=@run AND owner_user_id=@owner;
                    """, failRun);
                failRunCommand.Parameters.AddWithValue("run", isolatedRun);
                failRunCommand.Parameters.AddWithValue("owner", owner.Id);
                Assert.Equal(1, await failRunCommand.ExecuteNonQueryAsync());
            }
            await RunWorker.FailInterruptedRunsAsync(connectionString);
            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();
            await using var verifyCommand = new NpgsqlCommand("""
                SELECT status, ledger IS NULL, error, completed_at IS NOT NULL
                FROM conversation_goal_ledger_updates
                WHERE id=@id AND owner_user_id=@owner;
                """, verify);
            verifyCommand.Parameters.AddWithValue("id", isolated.AttemptId);
            verifyCommand.Parameters.AddWithValue("owner", owner.Id);
            await using var reader = await verifyCommand.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("failed", reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
            Assert.Contains("Server restarted", reader.GetString(2),
                StringComparison.OrdinalIgnoreCase);
            Assert.True(reader.GetBoolean(3));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task FinishAndStartNextAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid completedRunId,
        Guid nextRunId,
        Guid nextUserId,
        string assistantContent,
        string userContent)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp()
            WHERE id=@completed_run AND owner_user_id=@owner;
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @completed_run, 1,
                    'assistant', @assistant);
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
            VALUES (@next_run, @owner, @conversation, 'running', clock_timestamp());
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (@next_user, @owner, @conversation, @next_run, 0, 'user', @user);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("completed_run", completedRunId);
        command.Parameters.AddWithValue("next_run", nextRunId);
        command.Parameters.AddWithValue("next_user", nextUserId);
        command.Parameters.AddWithValue("assistant", assistantContent);
        command.Parameters.AddWithValue("user", userContent);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(Guid ConversationId, Guid RunId)> InsertRunningConversationAsync(
        string connectionString,
        Guid ownerId,
        string userContent)
    {
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent, @owner, 'Observer agent', 'Be exact.');
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation, @owner, @agent, 'Observer conversation');
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
            VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', @content);
            """, connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("content", userContent);
        await command.ExecuteNonQueryAsync();
        return (conversationId, runId);
    }

    private sealed class StaticGoalLedgerRegistry(ProviderConfig provider)
        : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(
            Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultChatAsync(
            Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultGoalLedgerAsync(
            Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(
            Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class ExactGoalLedgerPlugin(string providerType) :
        IProviderPlugin,
        IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability,
        IProviderStructuredOutputCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(
            providerType,
            "Exact goal observer",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
                ProviderCapabilities.StructuredOutput,
            []);

        internal int CallCount { get; private set; }
        internal HarnessTextCompletionOptions? LastOptions { get; private set; }
        internal double? LastTemperature { get; private set; }
        internal HarnessPromptCaching LastPromptCaching { get; private set; }
        internal int LastMaxResponseBytes { get; private set; }
        internal int MetadataCallCount { get; private set; }
        internal bool BlockMetadata { get; init; }
        internal string CompletionContent { get; set; } =
            """{"focus":"Implement the requested feature","goals":[{"outcome":"Finish the vertical slice","state":"active","details":[]}]}""";

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);

        public async Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken)
        {
            MetadataCallCount++;
            if (BlockMetadata)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, 8_192),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null));
        }

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(100);

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(100);

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => throw new InvalidOperationException(
                "The observer must use the structured-output overload.");

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastOptions = options;
            LastTemperature = temperature;
            LastPromptCaching = promptCaching;
            LastMaxResponseBytes = maxResponseBytes;
            return Task.FromResult(new HarnessTextCompletion(
                CompletionContent, HarnessFinishReason.Completed,
                new HarnessTextUsage(100, 30, 130)));
        }
    }
}
