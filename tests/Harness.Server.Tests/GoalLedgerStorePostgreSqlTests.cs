using Npgsql;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class GoalLedgerStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task LedgerBudgetUsesRunSnapshotOrCurrentConversationModelWithinOwnerScope()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"ledger-budget-{Guid.NewGuid():N}", "Ledger budget test");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, "Canonical user content");
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE conversations SET provider_id=@provider,selected_model='conversation-model',reasoning_effort='none'
                    WHERE id=@conversation;
                    UPDATE runs SET provider_id=p.id,provider_name=p.name,provider_type=p.type,
                        provider_base_url=p.base_url,provider_model='run-model',provider_configuration=p.configuration,
                        provider_request_timeout_seconds=p.request_timeout_seconds,provider_reasoning_effort='high'
                    FROM providers p WHERE runs.id=@run AND p.id=@provider;
                    """, connection);
                command.Parameters.AddWithValue("provider", provider.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", run);
                await command.ExecuteNonQueryAsync();
            }
            var store = new GoalLedgerStore(configuration);
            var snapshot = Assert.IsType<GoalLedgerMainRequest>(await store.ReadMainRequestAsync(owner.Id, conversation, run, CancellationToken.None));
            Assert.Equal(provider.Id, snapshot.Provider.Id);
            Assert.Equal("run-model", snapshot.Provider.Model);
            Assert.Equal(provider.ConfigurationJson, snapshot.Provider.ConfigurationJson);
            Assert.Equal("high", snapshot.MeasurementOptions.ReasoningEffort);
            var current = Assert.IsType<GoalLedgerMainRequest>(await store.ReadMainRequestAsync(owner.Id, conversation, Guid.Empty, CancellationToken.None));
            Assert.Equal("conversation-model", current.Provider.Model);
            Assert.Equal("none", current.MeasurementOptions.ReasoningEffort);
            Assert.Null(await store.ReadMainRequestAsync(Guid.NewGuid(), conversation, run, CancellationToken.None));
            Assert.Null(await store.ReadMainRequestAsync(owner.Id, Guid.NewGuid(), run, CancellationToken.None));
            var source = await store.BeginAsync(owner.Id, conversation, run, false, provider, CancellationToken.None);
            Assert.Equal("Canonical user content", source.SourceUserContent);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task TokenFittingShrinksEvidenceWithoutDroppingItOrRepeatingGenerations()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"ledger-fit-{Guid.NewGuid():N}", "Ledger fit test");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new ExactGoalLedgerPlugin(provider.Type) { CountPayloadTokens = true };
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active,
                new HashSet<Guid>(), new HashSet<Guid>()), new(configuration),
                new StaticGoalLedgerRegistry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));
            var content = new string('x', 14_500);
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, content);
            Assert.NotNull(await observer.ObserveAsync(owner.Id, conversation, run, false, CancellationToken.None));
            Assert.Equal(1, plugin.CallCount);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var finish = new NpgsqlCommand(
                    "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", connection);
                finish.Parameters.AddWithValue("run", run);
                await finish.ExecuteNonQueryAsync();
            }
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand(
                    "SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection);
                query.Parameters.AddWithValue("conversation", conversation);
                var scope = (Guid)(await query.ExecuteScalarAsync())!;
                while (string.Concat(plugin.ObservedContents).Length < content.Length)
                    Assert.NotNull(await observer.ObserveScopeAsync(owner.Id, conversation, scope, CancellationToken.None));
            }
            Assert.True(plugin.CallCount > 1);
            Assert.Equal(plugin.CallCount, plugin.MetadataCallCount);
            Assert.Equal(content, string.Concat(plugin.ObservedContents));
            Assert.All(plugin.Admissions, admission =>
            {
                Assert.InRange(admission.Completion, GoalLedgerSettings.MinimumCompletionTokens, GoalLedgerSettings.MaxCompletionTokens);
                Assert.True((long)admission.Prompt + admission.Completion + 4096 <= 8192);
            });
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public Task OutputLimitPersistsUsageAndRetryResumesEvidenceWhileNoOpCostsNoProviderCall() =>
        RejectedCompletionPersistsUsageAndRetryResumesEvidence(false);

    [PostgreSqlFact]
    public Task InvalidFunctionSubmissionPersistsUsageAndRetryResumesEvidence() =>
        RejectedCompletionPersistsUsageAndRetryResumesEvidence(true);

    [PostgreSqlFact]
    public Task UnexpectedToolFinishIsHeldWithoutMisreportingOutputExhaustion() =>
        RejectedCompletionPersistsUsageAndRetryResumesEvidence(false, HarnessFinishReason.ToolCalls);

    private static async Task RejectedCompletionPersistsUsageAndRetryResumesEvidence(bool invalidFunction,
        HarnessFinishReason finishReason = HarnessFinishReason.OutputLimit)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"ledger-output-{Guid.NewGuid():N}", "Ledger output test");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, CancellationToken.None));
            await using (var configurationConnection = new NpgsqlConnection(cs))
            {
                await configurationConnection.OpenAsync();
                await using var select = new NpgsqlCommand("UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider WHERE owner_user_id=@owner", configurationConnection);
                select.Parameters.AddWithValue("provider", provider.Id);
                select.Parameters.AddWithValue("owner", owner.Id);
                await select.ExecuteNonQueryAsync();
            }
            var plugin = new ExactGoalLedgerPlugin(provider.Type) { FinishReason = finishReason, InvalidFunction = invalidFunction };
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active,
                new HashSet<Guid>(), new HashSet<Guid>()), new(configuration),
                new StaticGoalLedgerRegistry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, "Preserve this pending goal.");
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => observer.ObserveAsync(
                owner.Id, conversation, run, false, CancellationToken.None));
            Assert.Equal(3996, plugin.LastCompletionAllowance);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT status,completion_tokens,error FROM conversation_goal_ledger_updates WHERE run_id=@run;
                    """, connection);
                command.Parameters.AddWithValue("run", run);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("failed", reader.GetString(0));
                Assert.Equal(invalidFunction ? 90 : 30, reader.GetInt32(1));
                Assert.Contains(invalidFunction ? "No tool call was submitted" : finishReason == HarnessFinishReason.OutputLimit
                    ? "output limit" : "unexpected tool-call finish reason", reader.GetString(2), StringComparison.Ordinal);
                if (!invalidFunction && finishReason == HarnessFinishReason.ToolCalls)
                    Assert.DoesNotContain("output limit", reader.GetString(2), StringComparison.Ordinal);
            }
            plugin.FinishReason = HarnessFinishReason.Completed;
            // The foreground failure already holds this generation before its run ends.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT ledger.failed_generation=ledger.dirty_generation,ledger.scope_id
                    FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE scope.conversation_id=@conversation AND scope.kind='ordinary';
                    """, connection);
                query.Parameters.AddWithValue("conversation", conversation);
                Guid scope;
                await using (var reader = await query.ExecuteReaderAsync())
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.GetBoolean(0));
                    scope = reader.GetGuid(1);
                }
                await using var finish = new NpgsqlCommand("UPDATE runs SET status='failed',completed_at=clock_timestamp() WHERE id=@run", connection);
                finish.Parameters.AddWithValue("run", run);
                await finish.ExecuteNonQueryAsync();
                var after = Guid.Empty;
                while (await GoalLedgerPendingWorker.ReadPendingAsync(cs, after, CancellationToken.None) is { } pending)
                {
                    Assert.NotEqual(scope, pending.Scope);
                    after = pending.Scope;
                }
                Assert.Equal(invalidFunction ? 3 : 1, plugin.CallCount);
            }
            plugin.InvalidFunction = false;
            var countsBeforeHold = (plugin.CallCount, plugin.MetadataCallCount, plugin.PromptCount);
            await Assert.ThrowsAnyAsync<GoalLedgerUnavailableException>(() => observer.ObserveAsync(
                owner.Id, conversation, run, false, CancellationToken.None));
            Assert.Equal(countsBeforeHold, (plugin.CallCount, plugin.MetadataCallCount, plugin.PromptCount));
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var change = new NpgsqlCommand("""
                    INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES (gen_random_uuid(),@owner,@conversation,@run,1,'assistant','A new execution result is available.');
                    SELECT count(*) FROM conversation_goal_ledger_updates WHERE run_id=@run;
                    """, connection);
                change.Parameters.AddWithValue("owner", owner.Id);
                change.Parameters.AddWithValue("conversation", conversation);
                change.Parameters.AddWithValue("run", run);
                Assert.Equal(1L, await change.ExecuteScalarAsync());
            }
            var recovered = await observer.ObserveAsync(owner.Id, conversation, run, false, CancellationToken.None);
            Assert.NotNull(recovered);
            var unchanged = await observer.ObserveAsync(owner.Id, conversation, run, false, CancellationToken.None);
            Assert.Equal(recovered, unchanged);
            Assert.Equal(invalidFunction ? 4 : 2, plugin.CallCount);
            Assert.Equal(2, plugin.MetadataCallCount);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public Task WaitingObserversRecheckFailureHoldWithoutProviderWorkOrStaleProjection() =>
        WaitingObserversRecheckFailureHold(false);

    [PostgreSqlFact]
    public Task PendingAdmissionFailureIsHeldBeforeWaitingObserverResumes() =>
        WaitingObserversRecheckFailureHold(true);

    private static async Task WaitingObserversRecheckFailureHold(bool admissionFailure)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"ledger-held-race-{Guid.NewGuid():N}", "Ledger held race");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] observations = [];
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, token));
            await using (var configured = new NpgsqlConnection(cs))
            {
                await configured.OpenAsync(token);
                await using var select = new NpgsqlCommand("UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider WHERE owner_user_id=@owner", configured);
                select.Parameters.AddWithValue("provider", provider.Id);
                select.Parameters.AddWithValue("owner", owner.Id);
                await select.ExecuteNonQueryAsync(token);
            }
            var plugin = new ExactGoalLedgerPlugin(provider.Type);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var registry = new StaticGoalLedgerRegistry(provider);
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active,
                new HashSet<Guid>(), new HashSet<Guid>()), new(configuration),
                registry, new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, "Keep this existing goal.");
            Assert.NotNull(await observer.ObserveAsync(owner.Id, conversation, run, false, token));
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var command = new NpgsqlCommand("""
                INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (gen_random_uuid(),@owner,@conversation,@run,1,'assistant','New progress requires review.');
                """, connection))
            {
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", run);
                await command.ExecuteNonQueryAsync(token);
            }
            plugin.FinishReason = HarnessFinishReason.OutputLimit;
            plugin.BeforeCompletion = async ct =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };
            GoalLedgerPendingWork? pending = null;
            if (admissionFailure)
            {
                plugin.BeforeCompletion = null;
                registry.BeforeDefaultGoal = async ct =>
                {
                    registry.BeforeDefaultGoal = null;
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    throw new InvalidOperationException("Synthetic admission failure before a persisted attempt.");
                };
                await using var select = new NpgsqlCommand("""
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                    SELECT ledger.scope_id,ledger.dirty_generation,ledger.progress_revision
                    FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE scope.conversation_id=@conversation;
                    """, connection);
                select.Parameters.AddWithValue("run", run);
                select.Parameters.AddWithValue("conversation", conversation);
                await using var selected = await select.ExecuteReaderAsync(token);
                Assert.True(await selected.ReadAsync(token));
                pending = new(owner.Id, conversation, selected.GetGuid(0), selected.GetInt64(1), selected.GetInt64(2));
            }
            var predecessor = pending is null
                ? observer.ObserveAsync(owner.Id, conversation, run, false, token)
                : observer.ObservePendingAsync(pending, token);
            await entered.Task.WaitAsync(token);
            // ObserveAsync reaches its occupied semaphore before returning these tasks.
            var activeWaiter = observer.ObserveAsync(owner.Id, conversation, run, false, token);
            var nonblockingWaiter = observer.ObserveAsync(owner.Id, conversation, run, false, token, failClosed: false);
            observations = [predecessor, activeWaiter, nonblockingWaiter];
            Assert.False(activeWaiter.IsCompleted);
            Assert.False(nonblockingWaiter.IsCompleted);
            var counts = (plugin.CallCount, plugin.MetadataCallCount, plugin.PromptCount);
            release.TrySetResult();
            if (admissionFailure) Assert.Null(await predecessor);
            else await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => predecessor);
            var held = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => activeWaiter);
            Assert.IsType<GoalLedgerAdmissionHeldException>(held.InnerException);
            Assert.Null(await nonblockingWaiter);
            Assert.Equal(counts, (plugin.CallCount, plugin.MetadataCallCount, plugin.PromptCount));
            Assert.Equal(admissionFailure ? 1 : 2, plugin.CallCount); // Admission failures generate nothing.
            await using var verify = new NpgsqlCommand("""
                SELECT count(*),count(*) FILTER (WHERE status='failed'),count(*) FILTER (WHERE status='pending')
                FROM conversation_goal_ledger_updates WHERE run_id=@run;
                """, connection);
            verify.Parameters.AddWithValue("run", run);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(admissionFailure ? 1 : 2, reader.GetInt64(0));
            Assert.Equal(admissionFailure ? 0 : 1, reader.GetInt64(1));
            Assert.Equal(0, reader.GetInt64(2));
        }
        finally
        {
            release.TrySetResult();
            foreach (var observation in observations)
            {
                try { await observation; }
                catch (GoalLedgerUnavailableException) { /* Expected failed/held results are asserted above. */ }
            }
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task BoundedCatchUpPreservesProgressAndResumesTheRemainingLongEvent()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"ledger-catchup-{Guid.NewGuid():N}", "Ledger catch-up test");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, CancellationToken.None));
            var plugin = new ExactGoalLedgerPlugin(provider.Type);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active,
                new HashSet<Guid>(), new HashSet<Guid>()), new(configuration),
                new StaticGoalLedgerRegistry(provider), new([plugin]), broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));
            // This formerly required ten 16K provider generations. The wider
            // fetch still leaves multiple cursor fragments, proving resumption.
            var content = new string('x', 16_384 * 9 + 10);
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, content);
            Assert.NotNull(await observer.ObserveAsync(
                owner.Id, conversation, run, false, CancellationToken.None));
            Assert.Equal(1, plugin.CallCount);
            Assert.Equal(1, plugin.MetadataCallCount);
            Guid scope;
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using (var finish = new NpgsqlCommand(
                    "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", connection))
                {
                    finish.Parameters.AddWithValue("run", run);
                    await finish.ExecuteNonQueryAsync();
                }
                await using (var scopeQuery = new NpgsqlCommand(
                    "SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection))
                {
                    scopeQuery.Parameters.AddWithValue("conversation", conversation);
                    scope = (Guid)(await scopeQuery.ExecuteScalarAsync())!;
                }
                await using var query = new NpgsqlCommand("""
                    SELECT ledger.failed_generation<ledger.dirty_generation,
                        ledger.dirty_generation>ledger.observed_generation,
                        (SELECT count(*) FROM conversation_goal_ledger_updates WHERE run_id=@run AND status='pending')
                    FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE scope.conversation_id=@conversation;
                    """, connection);
                query.Parameters.AddWithValue("conversation", conversation);
                query.Parameters.AddWithValue("run", run);
                await using var reader = await query.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.Equal(0, reader.GetInt64(2));
            }
            while (string.Concat(plugin.ObservedContents).Length < content.Length)
                Assert.NotNull(await observer.ObserveScopeAsync(owner.Id, conversation, scope, CancellationToken.None));
            Assert.InRange(plugin.CallCount, 2, 9);
            Assert.Equal(plugin.CallCount, plugin.MetadataCallCount);
            Assert.Equal(content, string.Concat(plugin.ObservedContents));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task EvidenceAdmissionBoundsAggregateFetchedTextAcrossLargePendingEvents()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            cs, $"ledger-fetch-window-{Guid.NewGuid():N}", "Ledger fetch window test");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run) = await InsertRunningConversationAsync(
                cs, owner.Id, "Preserve this requested outcome.");
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    SELECT gen_random_uuid(),@owner,@conversation,@run,sequence,'assistant',repeat(chr(96+sequence),50000)
                    FROM generate_series(1,3) sequence;
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("run", run);
                await command.ExecuteNonQueryAsync(token);
            }

            var source = await new GoalLedgerStore(configuration).BeginAsync(
                owner.Id, conversation, run, false, null, token,
                maxInputBytes: GoalLedgerSettings.MaxObserverInputBytes);
            var fetchedCharacters = source.Events.Sum(item => item.Content.EnumerateRunes().Count());
            Assert.InRange(fetchedCharacters,
                GoalLedgerStore.MaxObservedEventCharacters,
                GoalLedgerStore.MaxObservedEventCharacters + 1);
            Assert.True(source.HasMoreEvents);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task FailureOfStaleProviderSnapshotCannotHoldANewerBatchGeneration()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"ledger-provider-fence-{Guid.NewGuid():N}", "Provider snapshot owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, "Preserve requested outcome.");
            var registry = new ProviderRegistryStore(config);
            var store = new GoalLedgerStore(config);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await Change("UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id=@owner");
            foreach (var change in new[]
            {
                "UPDATE providers SET model=model||'-changed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)",
                "UPDATE providers SET enabled=NOT enabled WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)",
                "UPDATE providers SET request_timeout_seconds=request_timeout_seconds+1 WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)",
                "UPDATE provider_defaults SET default_goal_ledger_provider_id=NULL WHERE owner_user_id=@owner",
                "UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id=@owner"
            })
            {
                var oldProvider = await registry.GetDefaultGoalLedgerAsync(owner.Id, token);
                await Change(change);
                if (oldProvider is not null && (!oldProvider.Enabled
                    || (await registry.GetAsync(owner.Id, oldProvider.Id, token)) is not { Enabled: true }))
                {
                    // An unusable snapshot is rejected before a pending receipt,
                    // rather than pretending provider IO failed after dispatch.
                    await Assert.ThrowsAsync<ProviderUnavailableException>(() => store.BeginAsync(
                        owner.Id, conversation, run, false, oldProvider, token));
                    continue;
                }
                // Reproduce later catch-up (or a pre-Begin configuration race):
                // the source sees the new generation but still carries the old provider.
                var source = await store.BeginAsync(owner.Id, conversation, run, false, oldProvider, token);
                await store.FailAsync(source, owner.Id, conversation, "old provider failed", token, new HarnessTextUsage(10, 2, 12));
                await using var read = new NpgsqlCommand("""
                    SELECT ledger.failed_generation<ledger.dirty_generation,attempt.status,attempt.total_tokens
                    FROM goal_ledgers ledger JOIN conversation_goal_ledger_updates attempt ON attempt.execution_scope_id=ledger.scope_id
                    WHERE attempt.id=@attempt;
                    """, connection);
                read.Parameters.AddWithValue("attempt", source.AttemptId);
                await using var reader = await read.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.True(reader.GetBoolean(0));
                Assert.Equal("failed", reader.GetString(1));
                Assert.Equal(12, reader.GetInt32(2));
            }
            await Change("UPDATE providers SET enabled=TRUE WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            var current = await registry.GetDefaultGoalLedgerAsync(owner.Id, token);
            var matched = await store.BeginAsync(owner.Id, conversation, run, false, current, token);
            await Change("UPDATE providers SET name=name||' renamed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            await store.FailAsync(matched, owner.Id, conversation, "current provider failed", token);
            await using var held = new NpgsqlCommand("SELECT failed_generation=dirty_generation FROM goal_ledgers WHERE scope_id=@scope", connection);
            held.Parameters.AddWithValue("scope", matched.ScopeId);
            Assert.True((bool)(await held.ExecuteScalarAsync(token))!);

            async Task Change(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                await command.ExecuteNonQueryAsync(token);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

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
            await store.ApplyAsync(first, owner.Id, conversation, GoalLedgerTestDelta.ForLedger(first, ledger), null,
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
            Assert.NotNull(next.PreviousLedger);
            Assert.All(next.PersistentState!.Goals, goal => Assert.True(goal.SupportPending));
            Assert.Contains(next.Events, item => item.Content == "Corrected request");
            Assert.DoesNotContain(next.Events, item => item.Content == "Original request");

            await EditAsync(nextRun);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyAsync(
                next, owner.Id, conversation, GoalLedgerTestDelta.ForLedger(next, ledger), null, CancellationToken.None));
            await store.FailAsync(next, owner.Id, conversation,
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
                NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(4096));

            var exception = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() =>
                observer.ObserveAsync(
                    owner.Id, conversationId, runId, isolated: false,
                    CancellationToken.None));

            Assert.Contains("Goal-ledger provider timed out.", exception.Message,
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
    public async Task ObserverUsesOneCallForValidProposalsAndTwoCorrectionsForRejectionsInBothModes()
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
            // Failure holds are fenced against the canonical configured provider.
            await using (var configured = new NpgsqlConnection(connectionString))
            {
                await configured.OpenAsync(TestContext.Current.CancellationToken);
                await using var select = new NpgsqlCommand(
                    "UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider WHERE owner_user_id=@owner", configured);
                select.Parameters.AddWithValue("provider", provider.Id);
                select.Parameters.AddWithValue("owner", owner.Id);
                await select.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var plugin = new ExactGoalLedgerPlugin(provider.Type);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var registry = new StaticGoalLedgerRegistry(provider);
            var store = new GoalLedgerStore(configuration);
            using var broadcaster = new AssistantDeltaBroadcaster();

            var (shadowConversation, shadowRun) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Observe this in shadow.");
            var runtime = new MutableRuntimeSettingsAccessor();
            var shadow = new GoalLedgerObserver(
                new GoalLedgerSettings(GoalLedgerRolloutMode.Shadow,
                    new HashSet<Guid>(), new HashSet<Guid>()),
                store, registry, adapters, broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, runtime);

            Assert.Null(await shadow.ObserveAsync(
                owner.Id, shadowConversation, shadowRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(1, plugin.CallCount);
            Assert.Null(plugin.LastOptions?.JsonSchema);
            Assert.Equal("submit_goal_delta", plugin.LastOptions?.Function?.Name);
            Assert.False(plugin.LastOptions!.EnableThinking);
            Assert.Equal(0, plugin.LastTemperature);
            Assert.Equal(HarnessPromptCaching.PreferReuse, plugin.LastPromptCaching);
            Assert.Equal(GoalLedgerSettings.MaxProviderResponseBytes,
                plugin.LastMaxResponseBytes);

            // Resolve every observation and guidance boundary on this same observer instance.
            // No-new-evidence projections must also obey the current mode.
            runtime.Value = runtime.Value with { GoalLedgerMode = "active", GoalLedgerEnableThinking = true };
            Assert.True(await shadow.GuidanceEnabledAsync(owner.Id, shadowConversation, CancellationToken.None));
            Assert.NotNull(await shadow.ObserveAsync(owner.Id, shadowConversation, shadowRun, false, CancellationToken.None));
            Assert.Equal(1, plugin.CallCount);
            foreach (var mode in new[] { "shadow", "disabled" })
            {
                runtime.Value = runtime.Value with { GoalLedgerMode = mode };
                Assert.False(await shadow.GuidanceEnabledAsync(owner.Id, shadowConversation, CancellationToken.None));
                Assert.Null(await shadow.ObserveAsync(owner.Id, shadowConversation, shadowRun, false, CancellationToken.None));
                Assert.Equal(1, plugin.CallCount);
            }
            runtime.Value = runtime.Value with { GoalLedgerMode = "active" };
            var (thinkingConversation, thinkingRun) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Observe this with reasoning enabled.");
            plugin.ExpectedOptions = new(true, Function: PersistentGoalLedgerContract.SubmissionFunction,
                ThinkingTokenBudget: 1024);
            Assert.NotNull(await shadow.ObserveAsync(owner.Id, thinkingConversation, thinkingRun, false, CancellationToken.None));
            Assert.True(plugin.LastOptions!.EnableThinking);
            Assert.Equal(1024, plugin.LastOptions.ThinkingTokenBudget);
            Assert.Equal(3996, plugin.LastCompletionAllowance);
            runtime.Value = runtime.Value with { GoalLedgerMode = "shadow", GoalLedgerEnableThinking = false };

            var (activeConversation, activeRun) = await InsertRunningConversationAsync(
                connectionString, owner.Id, "Observe and inject this.");
            var active = new GoalLedgerObserver(
                new GoalLedgerSettings(GoalLedgerRolloutMode.Active,
                    new HashSet<Guid>(), new HashSet<Guid>()),
                store, registry, adapters, broadcaster,
                NullLogger<GoalLedgerObserver>.Instance, new MutableRuntimeSettingsAccessor
                { Value = runtime.Value with { GoalLedgerMode = "active", GoalLedgerEnableThinking = true } });

            var projection = Assert.IsType<GoalLedgerProjection>(await active.ObserveAsync(
                owner.Id, activeConversation, activeRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(3, plugin.CallCount);
            Assert.Contains("Current focus: Implement the requested feature", projection.Content,
                StringComparison.Ordinal);
            Assert.Equal(1, projection.Revision);

            plugin.CompletionContent = "not JSON";
            var (failedShadowConversation, failedShadowRun) =
                await InsertRunningConversationAsync(
                    connectionString, owner.Id, "Shadow goal validation remains strict just like active.");
            plugin.ExpectedOptions = new(false, Function: PersistentGoalLedgerContract.SubmissionFunction);
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => shadow.ObserveAsync(
                owner.Id, failedShadowConversation, failedShadowRun, isolated: false,
                CancellationToken.None));
            var callsAfterShadowFailure = plugin.CallCount;
            var heldShadow = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => shadow.ObserveAsync(
                owner.Id, failedShadowConversation, failedShadowRun, isolated: false,
                CancellationToken.None));
            Assert.IsType<GoalLedgerAdmissionHeldException>(heldShadow.InnerException);
            Assert.Equal(callsAfterShadowFailure, plugin.CallCount);

            var (failedActiveConversation, failedActiveRun) =
                await InsertRunningConversationAsync(
                    connectionString, owner.Id, "Active goal validation must reject invalid proposals.");
            plugin.ExpectedOptions = new(true, Function: PersistentGoalLedgerContract.SubmissionFunction,
                ThinkingTokenBudget: 1024);
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => active.ObserveAsync(
                owner.Id, failedActiveConversation, failedActiveRun, isolated: false,
                CancellationToken.None));
            Assert.Equal(9, plugin.CallCount); // Three successful calls and two failed observations with three calls each.
            Assert.True(plugin.LastOptions!.EnableThinking); // Corrective calls preserve the admitted setting.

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
    public async Task StorePersistsIncrementalRevisionsUsesOnlyTheUnprocessedSuffixAndIsolatesCron()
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
            Assert.Empty(first.PersistentState!.Goals);
            Assert.False(first.EarlierEventsOmitted);
            Assert.Collection(first.Events, item =>
            {
                Assert.Equal("user", item.Role);
                Assert.Equal("Start the work.", item.Content);
            });
            var initialLedger = new GoalLedger(new string('f', 400),
                Enumerable.Range(0, 8).Select(index =>
                    new GoalLedgerGoal(new string('g', 400) + index, "active", [])).ToArray());
            await store.ApplyAsync(first, owner.Id, conversationId,
                GoalLedgerTestDelta.ForLedger(first, initialLedger), new HarnessTextUsage(10, 4, 14), CancellationToken.None);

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
            await store.ApplyAsync(second, owner.Id, conversationId,
                GoalLedgerTestDelta.ForLedger(second, new GoalLedger("Finish", [new("Complete the work", "active",
                    [new("progress", "Halfway done")])])),
                usage: null, CancellationToken.None);

            var isolatedRun = Guid.NewGuid();
            var isolatedUser = Guid.NewGuid();
            await FinishAndStartNextAsync(
                connectionString, owner.Id, conversationId, secondRun, isolatedRun, isolatedUser,
                "Ordinary turn complete.", "Run this occurrence alone.", isolated: true);
            var isolated = await store.BeginAsync(
                owner.Id, conversationId, isolatedRun, isolated: true, provider: null,
                CancellationToken.None);

            Assert.Equal(3, isolated.Revision);
            Assert.Empty(isolated.PersistentState!.Goals);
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
        string userContent,
        bool isolated = false)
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
            INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
            SELECT @scope,@owner,@conversation,'isolated',@next_run WHERE @isolated;
            INSERT INTO runs (id, owner_user_id, conversation_id, execution_scope_id, status, started_at)
            VALUES (@next_run, @owner, @conversation, CASE WHEN @isolated THEN @scope ELSE NULL END, 'running', clock_timestamp());
            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (@next_user, @owner, @conversation, @next_run, 0, 'user', @user);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("completed_run", completedRunId);
        command.Parameters.AddWithValue("next_run", nextRunId);
        command.Parameters.AddWithValue("scope", Guid.NewGuid());
        command.Parameters.AddWithValue("isolated", isolated);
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

        internal Func<CancellationToken, Task>? BeforeDefaultGoal { get; set; }

        public async Task<ProviderConfig?> GetDefaultGoalLedgerAsync(
            Guid ownerUserId, CancellationToken cancellationToken)
        {
            if (BeforeDefaultGoal is not null) await BeforeDefaultGoal(cancellationToken);
            return provider;
        }

        public Task<ProviderConfig?> GetDefaultCompactionAsync(
            Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider);
    }

    private sealed class ExactGoalLedgerPlugin(string providerType) :
        IProviderPlugin,
        IProviderPromptMetricsCapability,
        IProviderTextCompletionCapability,
        IProviderFunctionSubmissionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(
            providerType,
            "Exact goal observer",
            ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
                ProviderCapabilities.FunctionSubmission,
            []);

        internal int CallCount { get; private set; }
        internal HarnessTextCompletionOptions? LastOptions { get; private set; }
        internal HarnessTextCompletionOptions ExpectedOptions { get; set; } = new(false,
            Function: PersistentGoalLedgerContract.SubmissionFunction);
        internal double? LastTemperature { get; private set; }
        internal HarnessPromptCaching LastPromptCaching { get; private set; }
        internal int LastMaxResponseBytes { get; private set; }
        internal int MetadataCallCount { get; private set; }
        internal int PromptCount { get; private set; }
        internal Func<CancellationToken, Task>? BeforeCompletion { get; set; }
        internal int LastCompletionAllowance { get; private set; }
        internal HarnessFinishReason FinishReason { get; set; } = HarnessFinishReason.Completed;
        internal bool InvalidFunction { get; set; }
        internal List<string> ObservedContents { get; } = [];
        internal bool CountPayloadTokens { get; init; }
        internal List<(int Prompt, int Completion)> Admissions { get; } = [];
        private int CountTokens(IReadOnlyList<HarnessMessage> messages) => CountPayloadTokens
            ? (messages.Sum(message => message.Content?.Length ?? 0) + 3) / 4 : 100;
        internal bool BlockMetadata { get; init; }
        internal string? CompletionContent { get; set; }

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

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            Assert.Empty(tools);
            return CountPlainPromptTokensAsync(provider, messages, token);
        }

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken)
        {
            PromptCount++;
            return Task.FromResult(CountTokens(messages));
        }

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            Assert.Equal(ExpectedOptions, options);
            return CountPlainPromptTokensAsync(provider, messages, cancellationToken);
        }

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            CancellationToken cancellationToken) => throw new InvalidOperationException(
                "The observer must use the private function submission overload.");

        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens,
            double? temperature,
            int maxResponseBytes,
            HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options,
            CancellationToken cancellationToken)
        {
            Assert.Equal(ExpectedOptions, options);
            CallCount++;
            if (BeforeCompletion is not null) await BeforeCompletion(cancellationToken);
            LastCompletionAllowance = maxCompletionTokens;
            Admissions.Add((CountTokens(messages), maxCompletionTokens));
            using (var payload = System.Text.Json.JsonDocument.Parse(messages[1].Content!))
                foreach (var item in payload.RootElement.GetProperty("events").EnumerateArray())
                    ObservedContents.Add(item.GetProperty("content").GetString()!);
            LastOptions = options;
            LastTemperature = temperature;
            LastPromptCaching = promptCaching;
            LastMaxResponseBytes = maxResponseBytes;
            if (InvalidFunction) throw new ProviderFunctionSubmissionException("Test provider", "missing_call", new HarnessTextUsage(100, 30, 130));
            return new HarnessTextCompletion(
                CompletionContent ?? GoalLedgerTestDelta.FromPrompt(messages[1].Content!,
                    "Implement the requested feature", "Finish the vertical slice"), FinishReason,
                new HarnessTextUsage(100, 30, 130));
        }
    }
}
