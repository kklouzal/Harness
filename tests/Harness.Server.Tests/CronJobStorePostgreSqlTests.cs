using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CronJobStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MutationsEnforceRevisionAndActiveRunGuardsThenDeleteHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-mutation-{Guid.NewGuid():N}", "Cron Mutation User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var input = new CronJobInput(
                "Initial prompt.", 60, 60, false, false, provider!, provider!.Model, null);
            var created = await store.CreateAsync(
                owner.Id, agentId, input, now, TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            Assert.InRange(
                Math.Abs((created.Job!.NextRunAt - now.AddSeconds(input.IntervalSeconds)).Ticks),
                0, 10);
            var otherAgentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, otherAgentId);
            Assert.Empty((await store.ListForToolAsync(
                owner.Id,
                otherAgentId,
                new CronTools.ListArguments(created.Job!.Id, 1, 0),
                TestContext.Current.CancellationToken))!.Jobs);
            Assert.Equal(CronMutationStatus.NotFound, (await store.UpdateAsync(
                owner.Id,
                created.Job.Id,
                created.Job.Revision,
                input with { Prompt = "Wrong agent." },
                now,
                TestContext.Current.CancellationToken,
                otherAgentId)).Status);

            var updated = await store.UpdateAsync(
                owner.Id, created.Job!.Id, created.Job.Revision,
                input with { Prompt = "Revised prompt.", IntervalSeconds = 120 },
                now, TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, updated.Status);
            Assert.Equal("Revised prompt.", updated.Job!.Prompt);
            Assert.Equal(1, updated.Job.Revision);
            Assert.InRange(
                Math.Abs((updated.Job.NextRunAt - now.AddSeconds(120)).Ticks),
                0, 10);
            var stale = await store.UpdateAsync(
                owner.Id, created.Job.Id, created.Job.Revision, input,
                now, TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Conflict, stale.Status);

            await ForceDue(connectionString, created.Job.Id, now.AddMinutes(-1));
            var queued = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.NotNull(queued.QueuedRunId);
            Assert.Equal(CronMutationStatus.Active, await store.DeleteAsync(
                owner.Id, created.Job.Id, TestContext.Current.CancellationToken));
            Assert.Equal(CronMutationStatus.Active, (await store.UpdateAsync(
                owner.Id, created.Job.Id, updated.Job.Revision, input,
                now, TestContext.Current.CancellationToken)).Status);

            var cancelled = await store.CancelActiveAsync(
                owner.Id, created.Job.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(cancelled);
            Assert.True(cancelled.Progressed);
            Assert.Null(cancelled.CancelledRunId);
            Assert.Equal(CronMutationStatus.Succeeded, await store.DeleteAsync(
                owner.Id, created.Job.Id, TestContext.Current.CancellationToken));
            Assert.Empty((await store.ListAsync(
                owner.Id, agentId, TestContext.Current.CancellationToken))!);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The sweep's owners are a snapshot taken before its actions, so each action reads the account again under FOR KEY SHARE,
    // as a run claim does (ledger ML2): a disablement holding the account row makes it wait, and nothing is queued after it.
    [PostgreSqlFact]
    public async Task AnActionWaitsForADisablementInProgressAndQueuesNothingAfterIt()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-disabled-{Guid.NewGuid():N}", "Cron Disabled User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(owner.Id, agentId, new CronJobInput("Due now.", 60, 60, false, false, provider!, provider!.Model, null), now, token);
            await using (var due = new NpgsqlConnection(connectionString))
            {
                await due.OpenAsync(token);
                await using var command = new NpgsqlCommand("UPDATE cron_jobs SET next_run_at=@due WHERE id=@id", due);
                command.Parameters.AddWithValue("id", created.Job!.Id);
                command.Parameters.AddWithValue("due", now.AddMinutes(-1));
                await command.ExecuteNonQueryAsync(token);
            }

            await using var disabling = await AccountRowBarrier.DisableAsync(connectionString, owner.Id, token);
            var action = store.ProcessOneAsync(owner.Id, now, token);
            await AccountRowBarrier.UntilWaitingAsync(connectionString, token);
            Assert.False(action.IsCompleted);
            await disabling.CommitAsync(token);

            Assert.Null((await action.WaitAsync(TimeSpan.FromSeconds(10), token)).QueuedRunId);
            Assert.Equal(0L, await AccountRowBarrier.RunsAsync(connectionString, owner.Id, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // A provider whose Use for no longer includes conversations holds its jobs as a disabled one does: no occurrence is
    // queued to fail, and the schedule does not report the owner due, so the scheduler does not spin on it.
    [PostgreSqlFact]
    public async Task AJobOnAProviderNoLongerForConversationsIsHeldNotQueued()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-use-for-{Guid.NewGuid():N}", "Cron Use For User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        var providerId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        async Task SetUseForAsync(string useFor)
        {
            await using var command = new NpgsqlCommand(
                "UPDATE providers SET configuration = configuration || jsonb_build_object('useFor', @use_for) WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", providerId);
            command.Parameters.AddWithValue("use_for", useFor);
            await command.ExecuteNonQueryAsync(token);
        }
        try
        {
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled,
                    display_order, embedding_dimensions, configuration)
                VALUES (@id, NULL, @name, 'llama.cpp', 'https://cron-use-for.invalid/', 'model', 30, TRUE,
                    (SELECT count(*)::integer FROM providers WHERE owner_user_id IS NULL), 8,
                    '{"baseUrl": "https://cron-use-for.invalid/", "embeddingDimensions": 8, "useFor": "both"}'::jsonb)
                """, connection))
            {
                insert.Parameters.AddWithValue("id", providerId);
                insert.Parameters.AddWithValue("name", $"Cron use for {providerId:N}");
                await insert.ExecuteNonQueryAsync(token);
            }
            var provider = await new ProviderRegistryStore(configuration).GetAsync(owner.Id, providerId, token);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(owner.Id, agentId, new CronJobInput("Due now.", 60, 60, false, false, provider!, provider!.Model, null), now, token);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            await ForceDue(connectionString, created.Job!.Id, now.AddMinutes(-1));

            await SetUseForAsync("embeddings");
            Assert.DoesNotContain(owner.Id, (await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.Null((await store.ProcessOneAsync(owner.Id, now, token)).QueuedRunId);
            Assert.Equal(0L, await AccountRowBarrier.RunsAsync(connectionString, owner.Id, token));
            // Reranking is exclusive, so it holds the job too.
            await SetUseForAsync("reranking");
            Assert.DoesNotContain(owner.Id, (await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.Null((await store.ProcessOneAsync(owner.Id, now, token)).QueuedRunId);
            Assert.Equal(0L, await AccountRowBarrier.RunsAsync(connectionString, owner.Id, token));

            // Back to a setting with conversations, the held occurrence is queued.
            await SetUseForAsync("conversations");
            Assert.Contains(owner.Id, (await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.NotNull((await store.ProcessOneAsync(owner.Id, now, token)).QueuedRunId);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            await using var delete = new NpgsqlCommand("DELETE FROM providers WHERE id=@id", connection);
            delete.Parameters.AddWithValue("id", providerId);
            await delete.ExecuteNonQueryAsync(token);
        }
    }

    // Agent deletion holds the schedule lock for its whole transaction. That serializes the same owner's cron mutations,
    // but another owner's schedule takes its own key and goes on (the key used to be one for every owner).
    [PostgreSqlFact]
    public async Task TheScheduleLockSerializesOneOwnerWithoutStallingAnother()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var holderConfiguration = PostgresTestSupport.Configuration(connectionString, $"cron-lock-holder-{Guid.NewGuid():N}", "Cron Lock Holder");
        var otherConfiguration = PostgresTestSupport.Configuration(connectionString, $"cron-lock-other-{Guid.NewGuid():N}", "Cron Lock Other");
        var holder = await TestDatabase.InitializeAsync(holderConfiguration);
        var other = await TestDatabase.InitializeAsync(otherConfiguration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var holderProvider = (await new ProviderRegistryStore(holderConfiguration).GetDefaultChatAsync(holder.Id, token))!;
            var otherProvider = (await new ProviderRegistryStore(otherConfiguration).GetDefaultChatAsync(other.Id, token))!;
            var holderAgent = Guid.NewGuid();
            var otherAgent = Guid.NewGuid();
            await InsertAgent(connectionString, holder.Id, holderAgent);
            await InsertAgent(connectionString, other.Id, otherAgent);
            var store = new CronJobStore(holderConfiguration, new ConversationDeletionSettlement(holderConfiguration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;

            await using (var held = await OwnerDb.BeginAsync(connectionString, holder.Id, token))
            {
                await store.LockScheduleForMutationAsync(held, token);
                var otherCreated = await store.CreateAsync(other.Id, otherAgent,
                    new CronJobInput("Other owner.", 60, 60, false, false, otherProvider, otherProvider.Model, null), now, token)
                    .WaitAsync(TimeSpan.FromSeconds(15), token);
                Assert.Equal(CronMutationStatus.Succeeded, otherCreated.Status);

                var sameOwner = store.CreateAsync(holder.Id, holderAgent,
                    new CronJobInput("Same owner.", 60, 60, false, false, holderProvider, holderProvider.Model, null), now, token);
                await UntilWaiting();
                Assert.False(sameOwner.IsCompleted);
                await held.CommitAsync(token);
                Assert.Equal(CronMutationStatus.Succeeded, (await sameOwner.WaitAsync(TimeSpan.FromSeconds(15), token)).Status);
            }

            // An edit that waited for a scheduler pass sees the occurrence that pass admitted, and is refused.
            var job = (await store.CreateAsync(holder.Id, holderAgent,
                new CronJobInput("Edited while admitted.", 60, 60, false, false, holderProvider, holderProvider.Model, null), now, token)).Job!;
            await using (var admitting = await OwnerDb.BeginAsync(connectionString, holder.Id, token))
            {
                await store.LockScheduleForMutationAsync(admitting, token);
                await using (var occurrence = new NpgsqlCommand("""
                    SELECT 1 FROM cron_jobs WHERE id=@job FOR UPDATE;
                    INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                    INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                        VALUES(@job,@run,@owner,@agent,@conversation,clock_timestamp());
                    """, admitting.Connection, admitting.Transaction))
                {
                    occurrence.Parameters.AddWithValue("job", job.Id);
                    occurrence.Parameters.AddWithValue("run", Guid.NewGuid());
                    occurrence.Parameters.AddWithValue("owner", holder.Id);
                    occurrence.Parameters.AddWithValue("agent", holderAgent);
                    occurrence.Parameters.AddWithValue("conversation", job.ConversationId);
                    await occurrence.ExecuteNonQueryAsync(token);
                }
                var edit = store.UpdateAsync(holder.Id, job.Id, job.Revision,
                    new CronJobInput("Changed.", 60, 60, false, false, holderProvider, holderProvider.Model, null), now, token);
                await UntilWaiting();
                await admitting.CommitAsync(token);
                Assert.Equal(CronMutationStatus.Active, (await edit.WaitAsync(TimeSpan.FromSeconds(15), token)).Status);
            }

            Task UntilWaiting() => TestWait.UntilAsync(async () =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand(
                    """
                    SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                        WHERE l.locktype='advisory' AND NOT l.granted AND l.classid=1214715
                          AND a.application_name = current_setting('application_name'))
                    """, connection);
                return await command.ExecuteScalarAsync(token) is true;
            });
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, holder.Id, other.Id); }
    }

    [PostgreSqlFact]
    public async Task IsolatedQueueOwnsFreshContinuationAndSnapshotsImmutableContextMode()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-isolated-{Guid.NewGuid():N}", "Cron Isolated User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(
                owner.Id,
                agentId,
                new CronJobInput(
                    "Start fresh.", 60, 60, true, false, provider!, provider!.Model, null),
                now,
                TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            Assert.True(created.Job!.Isolated);

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    UPDATE execution_scopes c
                    SET provider_continuation_id='ordinary-thread',
                        provider_continuation_fingerprint=repeat('0', 64)
                    FROM cron_jobs j
                    WHERE j.id=@job_id AND c.conversation_id=j.conversation_id AND c.kind='ordinary';
                    UPDATE cron_jobs SET next_run_at=@due WHERE id=@job_id;
                    """, connection);
                command.Parameters.AddWithValue("job_id", created.Job.Id);
                command.Parameters.AddWithValue("due", now.AddMinutes(-1));
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var queued = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.NotNull(queued.QueuedRunId);
            await using (var editConnection = new NpgsqlConnection(connectionString))
            {
                await editConnection.OpenAsync(TestContext.Current.CancellationToken);
                await using var edit = new NpgsqlCommand("UPDATE cron_jobs SET isolated=false WHERE id=@id", editConnection);
                edit.Parameters.AddWithValue("id", created.Job.Id);
                await edit.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var claim = await RunWorker.ClaimAsync(
                connectionString, TestContext.Current.CancellationToken);
            Assert.NotNull(claim);
            Assert.Equal(queued.QueuedRunId, claim.Id);
            Assert.True(claim.Isolated);

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var query = new NpgsqlCommand("""
                SELECT c.provider_continuation_id, c.provider_continuation_fingerprint,
                    (SELECT provider_continuation_id FROM execution_scopes ordinary
                        WHERE ordinary.conversation_id=c.conversation_id AND ordinary.kind='ordinary')
                FROM execution_scopes c
                INNER JOIN cron_job_runs cr ON cr.run_id=c.root_run_id
                WHERE cr.cron_job_id=@job_id;
                """, verify);
            query.Parameters.AddWithValue("job_id", created.Job.Id);
            await using var reader = await query.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal("ordinary-thread", reader.GetString(2));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OneShotQueuesOnceThenRemovesOnlyItsPrivateHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-one-shot-{Guid.NewGuid():N}", "Cron One Shot User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var oneShot = await store.CreateAsync(
                owner.Id,
                agentId,
                new CronJobInput(
                    "Run once.", 60, 60, true, true,
                    provider!, provider!.Model, null),
                now,
                TestContext.Current.CancellationToken);
            var recurring = await store.CreateAsync(
                owner.Id,
                agentId,
                new CronJobInput(
                    "Keep running.", 60, 60, false, false,
                    provider, provider.Model, null),
                now,
                TestContext.Current.CancellationToken);
            Assert.True(oneShot.Job!.OneShot);
            var retirementCutoff = oneShot.Job.CreatedAt;
            await ForceDue(connectionString, oneShot.Job.Id, now.AddMinutes(-1));

            var queued = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.NotNull(queued.QueuedRunId);
            await ForceDue(connectionString, oneShot.Job.Id, now.AddMinutes(-1));
            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT one_shot_run_id FROM cron_jobs WHERE id=@job_id;
                    UPDATE runs
                    SET status='failed', started_at=created_at, completed_at=clock_timestamp(),
                        error='Expected test failure.'
                    WHERE id=@run_id;
                    INSERT INTO conversation_wakes (
                        id, owner_user_id, conversation_id, kind, source_id,
                        content, wake_at)
                    SELECT @wake_id, owner_user_id, conversation_id, 'runtime',
                           @run_id, '[Harness scheduled continuation]', @wake_at
                    FROM cron_jobs WHERE id=@job_id;
                    """, connection);
                command.Parameters.AddWithValue("job_id", oneShot.Job.Id);
                command.Parameters.AddWithValue("run_id", queued.QueuedRunId!.Value);
                command.Parameters.AddWithValue("wake_id", Guid.NewGuid());
                command.Parameters.AddWithValue("wake_at", now.AddSeconds(-1));
                Assert.Equal(
                    queued.QueuedRunId,
                    (Guid?)await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            }

            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));

            using var wakeSignal = new ConversationWakeSignal();
            var wakeStore = new ConversationWakeStore(configuration, wakeSignal);
            var continuation = await wakeStore.TryQueueDueRunAsync(
                owner.Id, queued.ConversationId!.Value, provider.Type, null, now,
                TestContext.Current.CancellationToken);
            Assert.NotNull(continuation);
            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(30), await store.NextWakeDelayAsync(
                now, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            var continuationClaim = await RunWorker.ClaimAsync(
                connectionString, TestContext.Current.CancellationToken);
            Assert.NotNull(continuationClaim);
            Assert.Equal(continuation!.RunId, continuationClaim!.Id);
            Assert.True(continuationClaim.Isolated);
            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(30), await store.NextWakeDelayAsync(
                now, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            var goals = new GoalLedgerStore(configuration);
            var admitted = await goals.BeginAsync(owner.Id, queued.ConversationId.Value,
                continuation.RunId, true, provider, TestContext.Current.CancellationToken);
            Assert.True(admitted.HasNewEvents);
            await CompleteWhileGoalAdmissionWaits(connectionString, owner.Id,
                queued.ConversationId.Value, continuation.RunId, provider);

            // An already admitted observer owns its history until it settles.
            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(30), await store.NextWakeDelayAsync(
                now, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            // A waiting observer reaches admission after terminal persistence and
            // cannot create another attempt, including after a process restart.
            var late = await new GoalLedgerStore(configuration).BeginAsync(owner.Id,
                queued.ConversationId.Value, continuation.RunId, true, provider,
                TestContext.Current.CancellationToken);
            Assert.False(late.HasNewEvents);
            await goals.FailAsync(admitted, owner.Id, queued.ConversationId.Value,
                "Expected held test failure.", TestContext.Current.CancellationToken);

            var question = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var pendingQuestion = new NpgsqlCommand("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                        provider_result_content,command,status,exit_code,requested_at,completed_at)
                    VALUES(@question,@owner,@agent,@conversation,@run,1,1,'pending-question',gen_random_uuid(),
                        'ask_user','{"prompt":"Continue?","choices":[{"label":"Yes"},{"label":"No"}]}',
                        '{"status":"awaiting_user"}','ask_user','succeeded',0,
                        clock_timestamp() - interval '1 second',clock_timestamp());
                    INSERT INTO pending_user_questions(conversation_id,owner_user_id,run_id,tool_execution_id)
                    VALUES(@conversation,@owner,@run,@question);
                    """, connection);
                pendingQuestion.Parameters.AddWithValue("question", question);
                pendingQuestion.Parameters.AddWithValue("owner", owner.Id);
                pendingQuestion.Parameters.AddWithValue("agent", agentId);
                pendingQuestion.Parameters.AddWithValue("conversation", queued.ConversationId.Value);
                pendingQuestion.Parameters.AddWithValue("run", continuation.RunId);
                await pendingQuestion.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            Assert.Null(await store.RetireNextOneShotAsync(null, retirementCutoff, TestContext.Current.CancellationToken));
            Assert.NotNull(Assert.Single((await store.ListAsync(owner.Id, agentId, TestContext.Current.CancellationToken))!,
                job => job.Id == oneShot.Job.Id));
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                Assert.True(await PendingUserQuestionStore.ClearAsync(connection, transaction, owner.Id,
                    queued.ConversationId.Value, question, TestContext.Current.CancellationToken));
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            Assert.False((await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken)).Progressed);
            var retired = Assert.IsType<CronRetirementAttempt>(await store.RetireNextOneShotAsync(
                null, retirementCutoff, TestContext.Current.CancellationToken));
            Assert.Equal(CronMutationStatus.Succeeded, retired.Outcome);
            Assert.Equal(oneShot.Job.Id, retired.Cursor.Id);

            var deleted = await goals.BeginAsync(owner.Id, queued.ConversationId.Value,
                continuation.RunId, true, provider, TestContext.Current.CancellationToken);
            Assert.False(deleted.HasNewEvents);

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var query = new NpgsqlCommand("""
                SELECT
                    (SELECT count(*) FROM cron_jobs WHERE id=@one_shot_id),
                    (SELECT count(*) FROM runs WHERE id=@run_id),
                    (SELECT next_run_at FROM cron_jobs WHERE id=@recurring_id);
                """, verify);
            query.Parameters.AddWithValue("one_shot_id", oneShot.Job.Id);
            query.Parameters.AddWithValue("run_id", queued.QueuedRunId.Value);
            query.Parameters.AddWithValue("recurring_id", recurring.Job!.Id);
            await using var reader = await query.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, reader.GetInt64(0));
            Assert.Equal(0, reader.GetInt64(1));
            Assert.Equal(recurring.Job!.NextRunAt, reader.GetDateTime(2));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TimeoutKeepsRunActiveUntilWorkerUnwindsThenStartsOnePendingRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-timeout-{Guid.NewGuid():N}", "Cron Timeout User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);

            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(
                owner.Id, agentId,
                new CronJobInput(
                    "Run for a while.", 60, 60, false, false, provider!, provider!.Model, null),
                now, TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            await ForceDue(connectionString, created.Job!.Id, now.AddMinutes(-1));
            var queued = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.NotNull(queued.QueuedRunId);

            await SetRunRunning(
                connectionString, queued.QueuedRunId!.Value, now.AddMinutes(-2));
            await InsertRunningTool(
                connectionString, created.Job.Id, queued.QueuedRunId.Value);
            await ForceDue(connectionString, created.Job.Id, now.AddMinutes(-1));
            var timeout = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.Equal(queued.QueuedRunId, timeout.CancelledRunId);

            var whileUnwinding = await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken);
            Assert.False(whileUnwinding.Progressed);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT r.status, cr.timed_out_at IS NOT NULL,
                           j.pending_due_at IS NOT NULL,
                           r.provider_id, r.provider_model,
                           r.provider_request_timeout_seconds,
                           t.status, t.error
                    FROM runs r
                    INNER JOIN cron_job_runs cr ON cr.run_id=r.id
                    INNER JOIN cron_jobs j ON j.id=cr.cron_job_id
                    INNER JOIN tool_executions t ON t.run_id=r.id
                    WHERE r.id=@run_id;
                    """, connection);
                command.Parameters.AddWithValue("run_id", queued.QueuedRunId.Value);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal("running", reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
                Assert.True(reader.GetBoolean(2));
                Assert.Equal(provider.Id, reader.GetGuid(3));
                Assert.Equal(provider.Model, reader.GetString(4));
                Assert.Equal((int)provider.RequestTimeout.TotalSeconds, reader.GetInt32(5));
                Assert.Equal("execution_failed", reader.GetString(6));
                Assert.Equal("Scheduled run exceeded its maximum duration.", reader.GetString(7));
            }

            await RunWorker.MarkFailedAsync(
                connectionString, owner.Id, queued.QueuedRunId.Value, "Run was cancelled.");
            Assert.Equal("cancelled", await GetRunStatus(
                connectionString, queued.QueuedRunId.Value));
            var resumed = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);
            Assert.NotNull(resumed.QueuedRunId);
            Assert.NotEqual(queued.QueuedRunId, resumed.QueuedRunId);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task StoreSchedulesFromCadenceHidesConversationsAndCollapsesMissedRuns()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-{Guid.NewGuid():N}", "Cron User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);

            var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = new DateTime(2026, 8, 30, 1, 0, 0, DateTimeKind.Utc);
            var input = new CronJobInput(
                "Check the workspace.", 60, 60, false, false, provider!, provider!.Model, null);
            var first = await store.CreateAsync(
                owner.Id, agentId, input, now, TestContext.Current.CancellationToken);
            var second = await store.CreateAsync(
                owner.Id, agentId, input with { Prompt = "Check it again." }, now,
                TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, first.Status);
            Assert.Equal(CronMutationStatus.Succeeded, second.Status);
            var otherAgentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, otherAgentId);
            var third = await store.CreateAsync(
                owner.Id, otherAgentId, input with { Prompt = "Check another agent." }, now,
                TestContext.Current.CancellationToken);
            Assert.Equal(CronMutationStatus.Succeeded, third.Status);
            Assert.All(new[] { first.Job, second.Job, third.Job }, job =>
                Assert.Equal(now.AddSeconds(input.IntervalSeconds), job!.NextRunAt));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var schedules = new NpgsqlCommand("""
                    SELECT count(*)
                    FROM cron_jobs
                    WHERE owner_user_id=@owner_user_id
                      AND next_run_at=@next_run_at;
                    """, connection);
                schedules.Parameters.AddWithValue("owner_user_id", owner.Id);
                schedules.Parameters.AddWithValue("next_run_at", now.AddSeconds(60));
                Assert.Equal(3L, await schedules.ExecuteScalarAsync(
                    TestContext.Current.CancellationToken));

                Assert.Equal(CronMutationStatus.Succeeded, await store.DeleteAsync(
                    owner.Id, third.Job!.Id, TestContext.Current.CancellationToken));
                schedules.CommandText = """
                    SELECT count(*)
                    FROM cron_jobs
                    WHERE id=ANY(@ids) AND next_run_at=@next_run_at;
                    """;
                schedules.Parameters.AddWithValue(
                    "ids", new[] { first.Job!.Id, second.Job!.Id });
                Assert.Equal(2L, await schedules.ExecuteScalarAsync(
                    TestContext.Current.CancellationToken));

                await using var due = new NpgsqlCommand("""
                    UPDATE cron_jobs
                    SET next_run_at=@due
                    WHERE id=@id;
                    """, connection);
                due.Parameters.AddWithValue("id", first.Job!.Id);
                due.Parameters.AddWithValue("due", now.AddMinutes(-1));
                await due.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var queued = await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken);
            Assert.NotNull(queued.QueuedRunId);

            await ForceDue(connectionString, first.Job!.Id, now.AddMinutes(-1));
            var deferred = await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken);
            Assert.True(deferred.Progressed);
            Assert.Null(deferred.QueuedRunId);
            await ForceDue(connectionString, first.Job.Id, now.AddMinutes(-1));
            _ = await store.ProcessOneAsync(now, TestContext.Current.CancellationToken);

            await SetRunTerminal(connectionString, queued.QueuedRunId!.Value);
            var resumed = await store.ProcessOneAsync(
                now, TestContext.Current.CancellationToken);
            Assert.NotNull(resumed.QueuedRunId);

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT
                    (SELECT count(*) FROM cron_job_runs WHERE cron_job_id=@id),
                    (SELECT count(*) FROM cron_jobs WHERE id=@id AND pending_due_at IS NOT NULL),
                    (SELECT count(*) FROM conversations c
                     WHERE c.agent_id=@agent_id
                       AND NOT EXISTS (
                           SELECT 1 FROM cron_jobs j WHERE j.conversation_id=c.id));
                """, verify);
            command.Parameters.AddWithValue("id", first.Job.Id);
            command.Parameters.AddWithValue("agent_id", agentId);
            await using var result = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await result.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, result.GetInt64(0));
            Assert.Equal(0, result.GetInt64(1));
            Assert.Equal(0, result.GetInt64(2));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task ForceDue(string connectionString, Guid jobId, DateTime due)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE cron_jobs SET next_run_at=@due WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("due", due);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task InsertAgent(
        string connectionString,
        Guid ownerUserId,
        Guid agentId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent_id, @owner_user_id, 'Scheduler', 'Work carefully.');
            """, connection);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task SetRunRunning(
        string connectionString,
        Guid runId,
        DateTime startedAt)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET status='running', started_at=@started_at WHERE id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("started_at", startedAt);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task InsertRunningTool(
        string connectionString,
        Guid jobId,
        Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH lifecycle_time AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, command, status,
                stdout, stderr, requested_at, started_at)
            SELECT gen_random_uuid(), j.owner_user_id, j.agent_id, j.conversation_id,
                   @run_id, 1, 1, 'cron_timeout_tool', 'sleep 300', 'running',
                   '', '', t.value, t.value
            FROM cron_jobs j CROSS JOIN lifecycle_time t
            WHERE j.id=@job_id;
            """, connection);
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.AddWithValue("run_id", runId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task CompleteWhileGoalAdmissionWaits(string connectionString,
        Guid owner, Guid conversation, Guid run, ProviderConfig provider)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var blocker = new NpgsqlConnection(connectionString);
        await blocker.OpenAsync(timeout.Token);
        await using var transaction = await blocker.BeginTransactionAsync(timeout.Token);
        await using (var locked = new NpgsqlCommand(
            "SELECT id FROM conversations WHERE id=@id FOR UPDATE", blocker, transaction))
        {
            locked.Parameters.AddWithValue("id", conversation);
            Assert.Equal(conversation, await locked.ExecuteScalarAsync(timeout.Token));
        }
        var application = $"cron-goal-waiter-{Guid.NewGuid():N}";
        var waiterConnection = new NpgsqlConnectionStringBuilder(connectionString)
        { ApplicationName = application }.ConnectionString;
        var waiterStore = new GoalLedgerStore(PostgresTestSupport.Configuration(
            waiterConnection, application, "Cron goal waiter"));
        var admission = waiterStore.BeginAsync(owner, conversation, run, true, provider, timeout.Token);
        try
        {
            await using var monitor = new NpgsqlConnection(connectionString);
            await monitor.OpenAsync(timeout.Token);
            await using var waiting = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                    WHERE application_name=@application AND wait_event_type='Lock'
                        AND @blocker=ANY(pg_blocking_pids(pid)));
                """, monitor);
            waiting.Parameters.AddWithValue("application", application);
            waiting.Parameters.AddWithValue("blocker", blocker.ProcessID);
            while (await waiting.ExecuteScalarAsync(timeout.Token) is not true)
                await Task.Delay(10, timeout.Token);
            Assert.False(admission.IsCompleted);
            await using var complete = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded', started_at=created_at,
                    completed_at=clock_timestamp() WHERE id=@run;
                """, blocker, transaction);
            complete.Parameters.AddWithValue("run", run);
            Assert.Equal(1, await complete.ExecuteNonQueryAsync(timeout.Token));
            await transaction.CommitAsync(timeout.Token);
            Assert.False((await admission).HasNewEvents);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await admission; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    private static async Task SetRunTerminal(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs
            SET status='succeeded', started_at=created_at, completed_at=clock_timestamp()
            WHERE id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<string> GetRunStatus(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status FROM runs WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", runId);
        return (string)(await command.ExecuteScalarAsync(
            TestContext.Current.CancellationToken))!;
    }
}

/// <summary>
/// A disablement in progress, as AccountStore makes one: the account row FOR UPDATE, then its state, uncommitted until the test
/// says so. Work reading the account FOR KEY SHARE waits behind it.
/// </summary>
internal sealed class AccountRowBarrier : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private AccountRowBarrier(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    internal static async Task<AccountRowBarrier> DisableAsync(string connectionString, Guid owner, CancellationToken token)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@id FOR UPDATE; UPDATE users SET state='disabled' WHERE id=@id;", connection, transaction);
        command.Parameters.AddWithValue("id", owner);
        await command.ExecuteNonQueryAsync(token);
        return new(connection, transaction);
    }

    internal Task CommitAsync(CancellationToken token) => _transaction.CommitAsync(token);

    /// <summary>Until some session waits for a lock on the account row, which only the FOR KEY SHARE read takes here.</summary>
    internal static Task UntilWaitingAsync(string connectionString, CancellationToken token) => TestWait.UntilAsync(async () =>
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'
                AND application_name = current_setting('application_name') AND query LIKE '%FROM users WHERE id = $1 AND state = ''active'' FOR KEY SHARE%')
            """, connection);
        return await command.ExecuteScalarAsync(token) is true;
    });

    internal static async Task<long> RunsAsync(string connectionString, Guid owner, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM runs WHERE owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
