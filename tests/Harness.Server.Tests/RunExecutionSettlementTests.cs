using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static PlaywrightOwnershipCatalog DeletionNativeCatalogue(Fixture fixture, Guid? conversation = null) =>
        new(new ExecFileFence(Guid.NewGuid(), 0),
        [new(fixture.AgentId, conversation ?? fixture.ConversationId, "fixture", SlotId: 1, ActivityRevision: 1,
            Open: true, HasNativeOwner: true, Preparing: false, HasActiveOperations: false,
            HasUnsettledAction: false, CleanupInProgress: false, HasOperationalFailure: false,
            SettlementConfirmed: false, ResourcesRetired: false)]);

    private static RunExecutionSettlement.DeletionLease AcquiredDeletionLease(RunExecutionSettlement.DeletionAdmission admission)
    {
        Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Acquired, admission.Status);
        return Assert.IsType<RunExecutionSettlement.DeletionLease>(admission.Lease);
    }

    private static async Task<(Guid Conversation, Guid Run)> SeedDeletionChildAsync(Fixture fixture)
    {
        var child = Guid.NewGuid();
        var run = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET status='succeeded',started_at=COALESCE(started_at,created_at),
                completed_at=GREATEST(clock_timestamp(),COALESCE(started_at,created_at)) WHERE id=@parent;
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Deletion lease child');
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@child,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@child,@run,0,'user','Bounded child fixture.');
            -- One reading for both times: separate clock_timestamp() calls (the requested_at default
            -- and completed_at) can be evaluated out of order and break the lifecycle-times check.
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
                SELECT @tool,@owner,@agent,@conversation,@parent,1,1,'delegate',gen_random_uuid(),
                    'subagent_create','{}','subagent_create','succeeded',at,at,0 FROM (SELECT clock_timestamp() AS at) now;
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@run,@owner,@conversation,@conversation,@child,'task-1','Deletion lease child',@tool);
            INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
                child_conversation_id,member_id)
                SELECT @run,@owner,@conversation,@parent,execution_scope_id,@child,@run
                FROM runs WHERE id=@parent;
            """, connection);
        command.Parameters.AddWithValue("parent", fixture.RunId);
        command.Parameters.AddWithValue("child", child);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("tool", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
        return (child, run);
    }

    private static async Task RetirementTerminalAsync(Fixture fixture, Guid runId, string error = "Original cancellation detail.")
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET status='cancelled',completed_at=clock_timestamp(),error=@error WHERE id=@run;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("error", error);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task AssertRetirementHistoryAsync(Fixture fixture, string error = "Original cancellation detail.")
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT status,error FROM runs WHERE id=@run", connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("cancelled", reader.GetString(0));
        Assert.Equal(error, reader.GetString(1));
    }

    private static async Task SeedRetirementConversationsAsync(Fixture fixture, int count)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title)
            SELECT gen_random_uuid(),@owner,@agent,'Retirement capacity fixture' FROM generate_series(1,@count);
            INSERT INTO runs(id,owner_user_id,conversation_id,status)
            SELECT gen_random_uuid(),@owner,id,'queued' FROM conversations
            WHERE owner_user_id=@owner AND title='Retirement capacity fixture';
            """, connection);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        command.Parameters.AddWithValue("count", count);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunExecutionSettlementCases
    {
        // A running run without an executor would wait for the next server start, and a claim repeated after it was committed
        // would find nothing: the row decides which of the two happened.
        [PostgreSqlTheory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AClaimWhoseCommitLostItsConnectionIsExecutedExactlyIfItTookEffect(bool paused, bool committed)
        {
            var fixture = await CreateFixture();
            await using var proxy = new DatabaseConnectionProxy(fixture.ConnectionString);
            var token = TestContext.Current.CancellationToken;
            try
            {
                if (paused)
                    await ExecuteAsync(fixture.ConnectionString, """
                        UPDATE runs SET status='running', started_at=clock_timestamp(), provider_wait_since=clock_timestamp(),
                            provider_wait_resume_at=clock_timestamp(), provider_wait_state=@value::jsonb WHERE id=@id
                        """, fixture.RunId, new RunResumeState().Serialize());
                proxy.Lose(committed ? DatabaseConnectionProxy.Loss.CommitReply : DatabaseConnectionProxy.Loss.CommitRequest);

                var claiming = RunWorker.ClaimAsync(proxy.ConnectionString, token);

                if (!committed)
                {
                    await Assert.ThrowsAnyAsync<NpgsqlException>(() => claiming);
                    claiming = RunWorker.ClaimAsync(proxy.ConnectionString, token);
                }
                var claim = await claiming;
                Assert.Equal((fixture.RunId, paused), (claim?.Id, claim?.Resume is not null));
                Assert.Equal("running", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT status FROM runs WHERE id=@id AND provider_wait_since IS NULL", fixture.RunId));
                Assert.Null(await RunWorker.ClaimAsync(proxy.ConnectionString, token));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task DeletionRootLeaseBlocksQueuedDescendantsWhileUnrelatedClaimsContinue()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            RunExecutionSettlement.DeletionLease? deletion = null;
            RunExecutionSettlement.Execution? execution = null;
            try
            {
                var child = await SeedDeletionChildAsync(fixture);
                await SeedRetirementConversationsAsync(fixture, 1);
                deletion = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(
                    fixture.ConnectionString, fixture.UserId, fixture.ConversationId, () => { }, default));
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using var locked = new NpgsqlCommand("SELECT id FROM conversations WHERE id=@root FOR UPDATE", connection, transaction);
                    locked.Parameters.AddWithValue("root", fixture.ConversationId);
                    Assert.Equal(fixture.ConversationId, await locked.ExecuteScalarAsync());
                    execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                        fixture.ConnectionString, () => { }).WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.NotEqual(fixture.ConversationId, execution.Claim.ConversationId);
                    Assert.NotEqual(child.Conversation, execution.Claim.ConversationId);
                    await transaction.RollbackAsync();
                }
                execution.Dispose();
                await RetirementTerminalAsync(fixture, execution.Claim.Id);
                execution = null;
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                deletion.Dispose();
                deletion = null;
                execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                    fixture.ConnectionString, () => { }));
                Assert.Equal(child.Run, execution.Claim.Id);
            }
            finally
            {
                deletion?.Dispose();
                execution?.Dispose();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeletionRootRejectsDescendantGuardsAfterDatabaseTermination(bool failedCleanup)
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement.Execution? execution = null;
            try
            {
                var child = await SeedDeletionChildAsync(fixture);
                execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(child.Run, execution.Claim.Id);
                await RetirementTerminalAsync(fixture, child.Run);
                await settlement.RetireAsync(execution,
                    _ => failedCleanup ? Task.FromException(new IOException("Unconfirmed physical child cleanup.")) : physical.Task,
                    TimeSpan.Zero, default, () => { }, () => { }, _ => Task.CompletedTask);
                execution.Dispose();
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, fixture.ConversationId, () => { }, default)).Status);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await settlement.AcquireAgentDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, fixture.AgentId, () => { }, default)).Status);
                Assert.True(settlement.HoldsConversation(child.Conversation));
            }
            finally
            {
                physical.TrySetResult();
                execution?.Dispose();
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeletionLeasesRejectOverlappingForestsAndWholeAgents(bool childFirst)
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            RunExecutionSettlement.DeletionLease? first = null;
            RunExecutionSettlement.DeletionLease? wholeAgent = null;
            try
            {
                var child = await SeedDeletionChildAsync(fixture);
                first = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, childFirst ? child.Conversation : fixture.ConversationId, () => { }, default));
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, childFirst ? fixture.ConversationId : child.Conversation, () => { }, default)).Status);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await settlement.AcquireAgentDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, fixture.AgentId, () => { }, default)).Status);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.NotFound,
                    (await settlement.AcquireAgentDeletionAsync(fixture.ConnectionString,
                        Guid.NewGuid(), fixture.AgentId, () => { }, default)).Status);
                first.Dispose();
                first = null;
                wholeAgent = AcquiredDeletionLease(await settlement.AcquireAgentDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.AgentId, () => { }, default));
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, child.Conversation, () => { }, default)).Status);
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
            }
            finally
            {
                first?.Dispose();
                wholeAgent?.Dispose();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task DeletionNativeProofRequiresExactOperationAndCannotReleaseSuccessor()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            RunExecutionSettlement.DeletionLease? deletion = null;
            RunExecutionSettlement.DeletionLease? recovery = null;
            RunExecutionSettlement.DeletionLease? successor = null;
            var releases = 0;
            try
            {
                var catalogue = DeletionNativeCatalogue(fixture);
                deletion = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => releases++, default));
                var first = deletion.BeginNativeCleanup(catalogue);
                deletion.ConfirmNativeCleanup(first);
                var pending = deletion.BeginNativeCleanup(catalogue);
                deletion.Dispose();
                deletion.ConfirmNativeCleanup(first);
                Assert.True(deletion.RequiresRecovery);
                Assert.Empty(settlement.SnapshotQuarantinedCronAliases());
                Assert.Equal(0, releases);
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                recovery = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                Assert.NotSame(deletion, recovery);
                Assert.Same(pending, recovery.PendingNativeCleanup);
                var retried = recovery.BeginNativeCleanup(catalogue);
                deletion.ConfirmNativeCleanup(pending); // Older proof cannot settle this newer RPC.
                deletion.Dispose();
                Assert.True(recovery.RequiresRecovery);
                Assert.Equal(1, settlement.DeletionAdmissionCount);
                recovery.NativeCleanupNotAdmitted(retried); // Only this request had no effects.
                Assert.True(recovery.RequiresRecovery);
                var previousRecovery = recovery;
                recovery.Dispose();
                recovery = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                // The service independently verifies complete same-fence absence of
                // captured slots; this state-owner test supplies that owned proof.
                recovery.ConfirmNativeRecovery(recovery.PendingNativeCleanup!);
                previousRecovery.NativeCleanupNotAdmitted(retried);
                Assert.False(recovery.RequiresRecovery);
                recovery.Dispose();
                Assert.Equal(1, releases);
                successor = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                Assert.Throws<ArgumentException>(() => successor.ConfirmNativeCleanup(pending));
                deletion.ConfirmNativeCleanup(pending);
                deletion.Dispose();
                Assert.Equal(1, settlement.DeletionAdmissionCount);
                Assert.Equal(1, releases);
            }
            finally
            {
                successor?.Dispose();
                recovery?.Dispose();
                deletion?.Dispose();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SavedDeletionRecoveryPrecedesFreshQueuedOrMissingTargetChecks(bool missingTarget)
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            RunExecutionSettlement.DeletionLease? original = null;
            RunExecutionSettlement.DeletionLease? recovery = null;
            try
            {
                original = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                var pending = original.BeginNativeCleanup(DeletionNativeCatalogue(fixture));
                original.Dispose();
                if (missingTarget)
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync();
                    await using var remove = new NpgsqlCommand("DELETE FROM conversations WHERE id=@root", connection);
                    remove.Parameters.AddWithValue("root", fixture.ConversationId);
                    Assert.Equal(1, await remove.ExecuteNonQueryAsync());
                }
                // Invalid configuration proves recovery did not perform a new DB
                // lookup before handing back the saved exact scope/controller.
                recovery = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync("invalid_connection_option=value",
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                Assert.Equal(fixture.AgentId, recovery.AgentId);
                Assert.Equal(fixture.UserId, recovery.OwnerUserId);
                Assert.Equal(fixture.ConversationId, recovery.RootConversationId);
                Assert.Same(pending, recovery.PendingNativeCleanup);
                recovery.ConfirmNativeRecovery(pending);
                recovery.Dispose();
                if (missingTarget)
                    Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.NotFound,
                        (await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString, fixture.UserId,
                            fixture.ConversationId, () => { }, default)).Status);
                else
                {
                    using var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                    Assert.Equal(fixture.RunId, execution.Claim.Id);
                }
            }
            finally
            {
                recovery?.Dispose();
                original?.Dispose();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task DeletionCapacityRetainsUnknownOwnersAndShutdownRejectsBeforeLookup()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var held = new List<(RunExecutionSettlement.DeletionLease Lease, RunExecutionSettlement.DeletionLease.NativeCleanup Operation)>();
            RunExecutionSettlement.DeletionLease? replacement = null;
            RunExecutionSettlement.Execution? unrelated = null;
            try
            {
                Assert.Equal(PlaywrightSessionManager.MaximumSessions, RunExecutionSettlement.MaximumDeletionLeases);
                await SeedRetirementConversationsAsync(fixture, RunExecutionSettlement.MaximumDeletionLeases);
                Guid[] conversations;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var read = new NpgsqlCommand("SELECT id FROM conversations WHERE owner_user_id=@owner ORDER BY id", connection);
                    read.Parameters.AddWithValue("owner", fixture.UserId);
                    var ids = new List<Guid>();
                    await using var reader = await read.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
                    conversations = [.. ids];
                }
                foreach (var conversation in conversations.Take(RunExecutionSettlement.MaximumDeletionLeases))
                {
                    var lease = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                        fixture.UserId, conversation, () => { }, default,
                        new RunExecutionSettlement.DeletionAlias(RunExecutionSettlement.DeletionAliasNamespace.CronJob, Guid.NewGuid())));
                    held.Add((lease, lease.BeginNativeCleanup(DeletionNativeCatalogue(fixture, conversation))));
                    lease.Dispose();
                }
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                var selection = settlement.SnapshotQuarantinedCronAliases();
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, selection.Count);
                Assert.All(selection, item => Assert.Equal(fixture.UserId, item.OwnerUserId));
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, selection.Select(item => item.Alias).Distinct().Count());
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await settlement.AcquireConversationDeletionAsync("invalid_connection_option=value", fixture.UserId,
                        conversations[^1], () => { }, default)).Status);
                unrelated = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(conversations[^1], unrelated.Claim.ConversationId);
                unrelated.Dispose();
                using (var recovery = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(
                           "invalid_connection_option=value", fixture.UserId, conversations[0], () => { }, default)))
                {
                    Assert.Same(held[0].Operation, recovery.PendingNativeCleanup);
                    held[0].Lease.ConfirmNativeCleanup(held[0].Operation);
                    Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                }
                replacement = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, conversations[^1], () => { }, default));
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                held[0].Lease.ConfirmNativeCleanup(held[0].Operation);
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                await settlement.DrainRetirementsAsync();
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await settlement.AcquireAgentDeletionAsync("invalid_connection_option=value", fixture.UserId,
                        fixture.AgentId, () => { }, default)).Status);
            }
            finally
            {
                unrelated?.Dispose();
                replacement?.Dispose();
                foreach (var (lease, operation) in held) { lease.ConfirmNativeCleanup(operation); lease.Dispose(); }
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CancelledDeletionAdmissionPublishesNoLeaseAndReleasesClaimGate()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settlement.AcquireConversationDeletionAsync(
                    "invalid_connection_option=value", fixture.UserId, fixture.ConversationId, () => { }, cancellation.Token));
                Assert.Equal(0, settlement.DeletionAdmissionCount);
                using (AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                           fixture.UserId, fixture.ConversationId, () => { }, default))) { }
                using var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(fixture.RunId, execution.Claim.Id);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task PendingDeletionAdmissionsShareTheNativeOwnerBoundBeforeWaitingForClaimGate()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            using var lifetime = new CancellationTokenSource();
            using var cancelledWaiter = new CancellationTokenSource();
            var pending = new List<Task<RunExecutionSettlement.DeletionAdmission>>();
            var limited = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Pooling = true,
                MaxPoolSize = 1,
                Timeout = 30,
                ApplicationName = "deletion-admission-" + Guid.NewGuid().ToString("N")
            }.ConnectionString;
            await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
            await occupied.OpenAsync();
            try
            {
                // An independently owned, private one-connection pool delays the
                // real lookup without global SQL locks or an implementation seam.
                for (var index = 0; index < RunExecutionSettlement.MaximumDeletionLeases; index++)
                    pending.Add(settlement.AcquireAgentDeletionAsync(limited, fixture.UserId,
                        fixture.AgentId, () => { }, index == 1 ? cancelledWaiter.Token : lifetime.Token));
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                Assert.All(pending, task => Assert.False(task.IsCompleted));
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await settlement.AcquireAgentDeletionAsync("invalid_connection_option=value", fixture.UserId,
                        fixture.AgentId, () => { }, default).WaitAsync(TimeSpan.FromSeconds(5))).Status);
                cancelledWaiter.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending[1]);
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases - 1, settlement.DeletionAdmissionCount);
                pending.Add(settlement.AcquireAgentDeletionAsync(limited, fixture.UserId,
                    fixture.AgentId, () => { }, lifetime.Token));
                Assert.Equal(RunExecutionSettlement.MaximumDeletionLeases, settlement.DeletionAdmissionCount);
                await occupied.CloseAsync();
                var outcomes = await Task.WhenAll(pending.Where((_, index) => index != 1)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(outcomes, outcome => outcome.Status == RunExecutionSettlement.DeletionAdmissionStatus.Acquired);
                Assert.All(outcomes, outcome => Assert.True(outcome.Status is
                    RunExecutionSettlement.DeletionAdmissionStatus.Acquired or RunExecutionSettlement.DeletionAdmissionStatus.Active));
                foreach (var outcome in outcomes) outcome.Lease?.Dispose();
                Assert.Equal(0, settlement.DeletionAdmissionCount);
            }
            finally
            {
                lifetime.Cancel();
                cancelledWaiter.Cancel();
                await occupied.CloseAsync();
                try
                {
                    foreach (var task in pending)
                    {
                        try { (await task).Lease?.Dispose(); }
                        catch (OperationCanceledException) { }
                    }
                }
                finally
                {
                    NpgsqlConnection.ClearPool(occupied);
                    await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                }
            }
        }

        [PostgreSqlFact]
        public async Task MissingDeletionAliasRecoversOnlyItsSavedOwnerWithoutRecreatingTarget()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var alias = new RunExecutionSettlement.DeletionAlias(RunExecutionSettlement.DeletionAliasNamespace.CronJob, Guid.NewGuid());
            RunExecutionSettlement.DeletionLease? original = null;
            RunExecutionSettlement.DeletionLease? recovery = null;
            try
            {
                original = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default, alias));
                var pending = original.BeginNativeCleanup(DeletionNativeCatalogue(fixture));
                original.Dispose();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var remove = new NpgsqlCommand("DELETE FROM conversations WHERE id=@root", connection);
                    remove.Parameters.AddWithValue("root", fixture.ConversationId);
                    Assert.Equal(1, await remove.ExecuteNonQueryAsync());
                }
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.NotFound,
                    (await settlement.AcquireDeletionAliasRecoveryAsync(Guid.NewGuid(), alias, default)).Status);
                recovery = AcquiredDeletionLease(await settlement.AcquireDeletionAliasRecoveryAsync(fixture.UserId, alias, default));
                Assert.Equal(fixture.ConversationId, recovery.RootConversationId);
                Assert.Equal(fixture.AgentId, recovery.AgentId);
                Assert.Same(pending, recovery.PendingNativeCleanup);
                Assert.Equal(1, settlement.DeletionAdmissionCount);
                original.Dispose();
                recovery.ConfirmNativeRecovery(pending);
                recovery.Dispose();
                Assert.Equal(0, settlement.DeletionAdmissionCount);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.NotFound,
                    (await settlement.AcquireDeletionAliasRecoveryAsync(fixture.UserId, alias, default)).Status);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.NotFound,
                    (await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString, fixture.UserId,
                        fixture.ConversationId, () => { }, default)).Status);
            }
            finally
            {
                recovery?.Dispose();
                original?.Dispose();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task DeletionAliasPublicationAndCancelledRecoveryRemainSerializedWithClaims()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var alias = new RunExecutionSettlement.DeletionAlias(RunExecutionSettlement.DeletionAliasNamespace.CronJob, Guid.NewGuid());
            using var lifetime = new CancellationTokenSource();
            using var cancelledRecovery = new CancellationTokenSource();
            var pending = new List<Task<RunExecutionSettlement.DeletionAdmission>>();
            RunExecutionSettlement.DeletionLease? first = null;
            RunExecutionSettlement.DeletionLease? original = null;
            RunExecutionSettlement.DeletionLease? other = null;
            RunExecutionSettlement.DeletionLease? recovered = null;
            RunExecutionSettlement.DeletionLease.NativeCleanup? unknown = null;
            var limited = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Pooling = true,
                MaxPoolSize = 1,
                Timeout = 30,
                ApplicationName = "deletion-alias-" + Guid.NewGuid().ToString("N")
            }.ConnectionString;
            await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
            try
            {
                await SeedRetirementConversationsAsync(fixture, 1);
                Guid otherRoot;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var read = new NpgsqlCommand("SELECT id FROM conversations WHERE owner_user_id=@owner AND id<>@root", connection);
                    read.Parameters.AddWithValue("owner", fixture.UserId);
                    read.Parameters.AddWithValue("root", fixture.ConversationId);
                    otherRoot = (Guid)(await read.ExecuteScalarAsync())!;
                }
                await occupied.OpenAsync();
                var initial = settlement.AcquireConversationDeletionAsync(limited, fixture.UserId,
                    fixture.ConversationId, () => { }, lifetime.Token, alias);
                pending.Add(initial);
                var duplicate = settlement.AcquireConversationDeletionAsync(limited, fixture.UserId,
                    otherRoot, () => { }, lifetime.Token, alias);
                pending.Add(duplicate);
                Assert.False(initial.IsCompleted);
                Assert.False(duplicate.IsCompleted);
                await occupied.CloseAsync();
                first = AcquiredDeletionLease(await initial.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(fixture.ConversationId, first.RootConversationId);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Active,
                    (await duplicate.WaitAsync(TimeSpan.FromSeconds(5))).Status);
                Assert.Equal(1, settlement.DeletionAdmissionCount);
                first.Dispose();

                original = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default));
                unknown = original.BeginNativeCleanup(DeletionNativeCatalogue(fixture));
                original.Dispose();
                await occupied.OpenAsync();
                var publication = settlement.AcquireConversationDeletionAsync(limited, fixture.UserId,
                    otherRoot, () => { }, lifetime.Token, alias);
                pending.Add(publication);
                var cancelled = settlement.AcquireConversationDeletionAsync(fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, () => { }, cancelledRecovery.Token, alias);
                pending.Add(cancelled);
                Assert.False(cancelled.IsCompleted);
                cancelledRecovery.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
                var attachment = settlement.AcquireConversationDeletionAsync(fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, () => { }, lifetime.Token, alias);
                pending.Add(attachment);
                Assert.False(attachment.IsCompleted);
                await occupied.CloseAsync();
                other = AcquiredDeletionLease(await publication.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(otherRoot, other.RootConversationId);
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await attachment.WaitAsync(TimeSpan.FromSeconds(5))).Status);
                other.Dispose();
                recovered = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync("invalid_connection_option=value",
                    fixture.UserId, fixture.ConversationId, () => { }, default, alias));
                Assert.Same(unknown, recovered.PendingNativeCleanup);
                recovered.ConfirmNativeRecovery(unknown);
                recovered.Dispose();
                Assert.Equal(0, settlement.DeletionAdmissionCount);
            }
            finally
            {
                lifetime.Cancel();
                cancelledRecovery.Cancel();
                await occupied.CloseAsync();
                try
                {
                    foreach (var task in pending)
                    {
                        try { (await task).Lease?.Dispose(); }
                        catch (OperationCanceledException) { }
                    }
                }
                finally
                {
                    first?.Dispose();
                    other?.Dispose();
                    recovered?.Dispose();
                    if (original is not null && unknown is not null) original.ConfirmNativeCleanup(unknown);
                    original?.Dispose();
                    NpgsqlConnection.ClearPool(occupied);
                    await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                }
            }
        }

        [PostgreSqlFact]
        public async Task CronRecoverySnapshotRetainsQueuedScopesAndExcludesPendingOrActiveControllers()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var alias = new RunExecutionSettlement.DeletionAlias(RunExecutionSettlement.DeletionAliasNamespace.CronJob, Guid.NewGuid());
            using var blockedLifetime = new CancellationTokenSource();
            using var cancelledRecovery = new CancellationTokenSource();
            var limited = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Pooling = true,
                MaxPoolSize = 1,
                Timeout = 30,
                ApplicationName = "cron-recovery-selection-" + Guid.NewGuid().ToString("N")
            }.ConnectionString;
            await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
            RunExecutionSettlement.DeletionLease? original = null;
            RunExecutionSettlement.DeletionLease? recovery = null;
            RunExecutionSettlement.DeletionLease.NativeCleanup? unknown = null;
            Task<RunExecutionSettlement.DeletionAdmission>? blocked = null;
            Task<RunExecutionSettlement.DeletionAdmission>? waitingRecovery = null;
            try
            {
                await RetirementTerminalAsync(fixture, fixture.RunId);
                original = AcquiredDeletionLease(await settlement.AcquireConversationDeletionAsync(fixture.ConnectionString,
                    fixture.UserId, fixture.ConversationId, () => { }, default, alias));
                unknown = original.BeginNativeCleanup(DeletionNativeCatalogue(fixture));
                Assert.Empty(settlement.SnapshotQuarantinedCronAliases());
                original.Dispose();
                var queued = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO runs(id,owner_user_id,conversation_id,status)
                        VALUES(@run,@owner,@conversation,'queued');
                        """, connection);
                    insert.Parameters.AddWithValue("run", queued);
                    insert.Parameters.AddWithValue("owner", fixture.UserId);
                    insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await insert.ExecuteNonQueryAsync();
                }
                var selected = Assert.Single(settlement.SnapshotQuarantinedCronAliases());
                Assert.Equal(fixture.UserId, selected.OwnerUserId);
                Assert.Equal(alias, selected.Alias);
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));

                await occupied.OpenAsync();
                blocked = settlement.AcquireAgentDeletionAsync(limited, fixture.UserId, fixture.AgentId, () => { }, blockedLifetime.Token);
                waitingRecovery = settlement.AcquireDeletionAliasRecoveryAsync(fixture.UserId, alias, cancelledRecovery.Token);
                Assert.False(waitingRecovery.IsCompleted);
                Assert.Empty(settlement.SnapshotQuarantinedCronAliases());
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await settlement.AcquireDeletionAliasRecoveryAsync(fixture.UserId, alias, default)).Status);
                cancelledRecovery.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingRecovery);
                Assert.Equal(selected, Assert.Single(settlement.SnapshotQuarantinedCronAliases()));
                await occupied.CloseAsync();
                Assert.Equal(RunExecutionSettlement.DeletionAdmissionStatus.Unavailable,
                    (await blocked.WaitAsync(TimeSpan.FromSeconds(5))).Status);

                recovery = AcquiredDeletionLease(await settlement.AcquireDeletionAliasRecoveryAsync(selected.OwnerUserId, selected.Alias, default));
                Assert.Empty(settlement.SnapshotQuarantinedCronAliases());
                recovery.Dispose(); // Abandonment is not physical proof; selection resumes.
                Assert.Equal(selected, Assert.Single(settlement.SnapshotQuarantinedCronAliases()));
                recovery = AcquiredDeletionLease(await settlement.AcquireDeletionAliasRecoveryAsync(selected.OwnerUserId, selected.Alias, default));
                recovery.ConfirmNativeRecovery(recovery.PendingNativeCleanup!);
                recovery.Dispose();
                Assert.Empty(settlement.SnapshotQuarantinedCronAliases());
                using var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(queued, execution.Claim.Id);
                await AssertRetirementHistoryAsync(fixture);
            }
            finally
            {
                blockedLifetime.Cancel();
                cancelledRecovery.Cancel();
                await occupied.CloseAsync();
                try
                {
                    foreach (var task in new[] { blocked, waitingRecovery })
                    {
                        if (task is null) continue;
                        try { (await task).Lease?.Dispose(); }
                        catch (OperationCanceledException) { }
                    }
                }
                finally
                {
                    recovery?.Dispose();
                    if (original is not null && unknown is not null) original.ConfirmNativeCleanup(unknown);
                    original?.Dispose();
                    NpgsqlConnection.ClearPool(occupied);
                    await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                }
            }
        }

        [PostgreSqlFact]
        public async Task FailedCleanupGuardExhaustionWaitsBeforeClaimAndVerifiedOwnerFreesExactlyOneSlot()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var leases = new List<RunExecutionSettlement.Execution>();
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var admissionBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelledWait = new CancellationTokenSource();
            using var remainingWait = new CancellationTokenSource();
            Task<RunExecutionSettlement.Execution?>? cancelledClaim = null;
            Task<RunExecutionSettlement.Execution?>? waitingClaim = null;
            RunExecutionSettlement.Execution? successorLease = null;
            var reportedFailures = 0;
            var capacityReports = 0;
            var releases = 0;
            try
            {
                Assert.Equal(TrackedFileExecutionRegistry.ForegroundCapacity + RunExecutionSettlement.MaximumPendingRetirements,
                    RunExecutionSettlement.MaximumConversationGuards);
                await SeedRetirementConversationsAsync(fixture, RunExecutionSettlement.MaximumConversationGuards - 1);
                for (var index = 0; index < RunExecutionSettlement.MaximumConversationGuards; index++)
                {
                    var lease = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                        fixture.ConnectionString, () => Interlocked.Increment(ref releases)));
                    leases.Add(lease);
                    await RetirementTerminalAsync(fixture, lease.Claim.Id);
                    if (index < RunExecutionSettlement.MaximumConversationGuards - 1)
                    {
                        var failure = new IOException("Physical cleanup remains unconfirmed.");
                        await settlement.RetireAsync(lease, _ => Task.FromException(failure), TimeSpan.Zero,
                            CancellationToken.None, () => throw new InvalidOperationException("A completed failure is not pending."),
                            () => throw new InvalidOperationException("A failed cleanup is not proof."), observed =>
                            {
                                Assert.Same(failure, observed);
                                reportedFailures++;
                                return Task.CompletedTask;
                            });
                    }
                    else
                        await settlement.RetireAsync(lease, _ => physical.Task, TimeSpan.Zero, CancellationToken.None,
                            () => { }, () => confirmed.TrySetResult(), failure => Task.FromException(failure));
                    lease.Dispose();
                }
                Assert.Equal(RunExecutionSettlement.MaximumConversationGuards - 1, reportedFailures);
                Assert.Equal(1, settlement.PendingRetirementCount);
                Assert.Equal(0, releases);
                Assert.All(leases, lease => Assert.True(settlement.HoldsConversation(lease.Claim.ConversationId)));
                var successor = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var insert = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status)
                    VALUES(@run,@owner,@conversation,'queued');
                    """, connection))
                {
                    insert.Parameters.AddWithValue("run", successor);
                    insert.Parameters.AddWithValue("owner", fixture.UserId);
                    insert.Parameters.AddWithValue("conversation", leases[^1].Claim.ConversationId);
                    await insert.ExecuteNonQueryAsync();
                }
                void Blocked()
                {
                    Interlocked.Increment(ref capacityReports);
                    admissionBlocked.TrySetResult();
                }
                cancelledClaim = settlement.ClaimAsync(fixture.ConnectionString, () => { }, cancelledWait.Token, Blocked);
                waitingClaim = settlement.ClaimAsync(fixture.ConnectionString, () => { }, remainingWait.Token, Blocked);
                await admissionBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(cancelledClaim.IsCompleted);
                Assert.False(waitingClaim.IsCompleted);
                Assert.Equal(1, capacityReports);
                await using (var inspect = new NpgsqlCommand("SELECT status FROM runs WHERE id=@run", connection))
                {
                    inspect.Parameters.AddWithValue("run", successor);
                    Assert.Equal("queued", await inspect.ExecuteScalarAsync());
                }
                Assert.All(leases, lease => Assert.True(settlement.HoldsConversation(lease.Claim.ConversationId)));
                cancelledWait.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledClaim);
                Assert.False(waitingClaim.IsCompleted);
                physical.TrySetResult();
                await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                successorLease = Assert.IsType<RunExecutionSettlement.Execution>(
                    await waitingClaim.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(successor, successorLease.Claim.Id);
                Assert.Equal(1, releases);
                leases[^1].ConfirmCleanup();
                leases[^1].Dispose();
                Assert.True(settlement.HoldsConversation(successorLease.Claim.ConversationId));
                Assert.All(leases.Take(leases.Count - 1), lease =>
                    Assert.True(settlement.HoldsConversation(lease.Claim.ConversationId)));
                Assert.Equal(1, releases);
            }
            finally
            {
                cancelledWait.Cancel();
                remainingWait.Cancel();
                physical.TrySetResult();
                try
                {
                    if (cancelledClaim is not null)
                    {
                        try { (await cancelledClaim)?.Dispose(); }
                        catch (OperationCanceledException) { }
                    }
                    if (waitingClaim is not null && successorLease is null)
                    {
                        try { successorLease = await waitingClaim; }
                        catch (OperationCanceledException) { }
                    }
                }
                finally
                {
                    successorLease?.Dispose();
                    foreach (var lease in leases) lease.Dispose();
                    try { await settlement.DrainRetirementsAsync(); }
                    finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                }
            }
        }

        [PostgreSqlFact]
        public async Task DeferredCleanupReleasesOnlyAfterProofAndOwnerDisposalAndCannotReleaseSuccessor()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement.Execution? first = null;
            RunExecutionSettlement.Execution? successorLease = null;
            var releases = 0;
            try
            {
                first = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                    fixture.ConnectionString, () => Interlocked.Increment(ref releases)));
                await RetirementTerminalAsync(fixture, first.Claim.Id);
                var successor = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO runs(id,owner_user_id,conversation_id,status)
                        VALUES(@run,@owner,@conversation,'queued');
                        """, connection);
                    insert.Parameters.AddWithValue("run", successor);
                    insert.Parameters.AddWithValue("owner", fixture.UserId);
                    insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await insert.ExecuteNonQueryAsync();
                }
                var pending = 0;
                await settlement.RetireAsync(first, _ => physical.Task, TimeSpan.Zero, CancellationToken.None,
                    () => pending++, () => confirmed.TrySetResult(), failure => Task.FromException(failure));
                Assert.Equal(1, pending);
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                Assert.True(settlement.HoldsAgent(fixture.AgentId));
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                physical.TrySetResult();
                await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                // Positive cleanup alone cannot retire the worker's remaining owner.
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                Assert.Equal(0, releases);
                first.Dispose();
                Assert.Equal(1, releases);
                successorLease = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(successor, successorLease.Claim.Id);
                // A delayed duplicate from the old owner cannot clear a new run's guard.
                first.ConfirmCleanup();
                first.Dispose();
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                Assert.Equal(1, releases);
                await AssertRetirementHistoryAsync(fixture);
            }
            finally
            {
                physical.TrySetResult();
                first?.Dispose();
                successorLease?.Dispose();
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeferredCleanupRequiresSubagentSettlementAndFailureNeverReleases(bool failSubagent)
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subagent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var awaitingSubagent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement.Execution? lease = null;
            Exception? failureObserved = null;
            var releases = 0;
            try
            {
                lease = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                    fixture.ConnectionString, () => Interlocked.Increment(ref releases)));
                await RetirementTerminalAsync(fixture, lease.Claim.Id);
                await settlement.RetireAsync(lease, async _ =>
                {
                    await physical.Task;
                    awaitingSubagent.TrySetResult();
                    await subagent.Task;
                }, TimeSpan.Zero, CancellationToken.None, () => { }, () => observed.TrySetResult(), failure =>
                {
                    failureObserved = failure;
                    observed.TrySetResult();
                    return Task.CompletedTask;
                });
                lease.Dispose();
                physical.TrySetResult();
                await awaitingSubagent.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                Assert.Equal(0, releases);
                var fault = new IOException("Required subagent settlement acknowledgement failed.");
                if (failSubagent) subagent.TrySetException(fault);
                else subagent.TrySetResult();
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(failSubagent, settlement.HoldsConversation(fixture.ConversationId));
                Assert.Equal(failSubagent ? 0 : 1, releases);
                if (failSubagent) Assert.Same(fault, failureObserved);
                else Assert.Null(failureObserved);
                await AssertRetirementHistoryAsync(fixture);
            }
            finally
            {
                physical.TrySetResult();
                subagent.TrySetResult();
                lease?.Dispose();
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlFact]
        public async Task EightPendingRetirementsLeaveUnrelatedConversationsClaimable()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var leases = new List<RunExecutionSettlement.Execution>();
            var proofs = new List<TaskCompletionSource>();
            try
            {
                await SeedRetirementConversationsAsync(fixture, 8);
                for (var index = 0; index < 8; index++)
                {
                    var lease = Assert.IsType<RunExecutionSettlement.Execution>(
                        await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                    leases.Add(lease);
                    await RetirementTerminalAsync(fixture, lease.Claim.Id);
                    var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    proofs.Add(proof);
                    await settlement.RetireAsync(lease, _ => proof.Task, TimeSpan.Zero, CancellationToken.None,
                        () => { }, () => { }, failure => Task.FromException(failure));
                    lease.Dispose();
                }
                Assert.Equal(8, settlement.PendingRetirementCount);
                using var unrelated = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.DoesNotContain(leases, lease => lease.Claim.ConversationId == unrelated.Claim.ConversationId);
            }
            finally
            {
                foreach (var proof in proofs) proof.TrySetResult();
                foreach (var lease in leases) lease.Dispose();
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlFact]
        public async Task RetirementCapacityUsesNativeForegroundLimitAndBackpressuresAdditionalWorkers()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var leases = new List<RunExecutionSettlement.Execution>();
            var proofs = new List<TaskCompletionSource>();
            Task? excess = null;
            try
            {
                Assert.Equal(TrackedFileExecutionRegistry.ForegroundCapacity, RunExecutionSettlement.MaximumPendingRetirements);
                await SeedRetirementConversationsAsync(fixture, RunExecutionSettlement.MaximumPendingRetirements);
                for (var index = 0; index <= RunExecutionSettlement.MaximumPendingRetirements; index++)
                {
                    var lease = Assert.IsType<RunExecutionSettlement.Execution>(
                        await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                    leases.Add(lease);
                    await RetirementTerminalAsync(fixture, lease.Claim.Id);
                    var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    proofs.Add(proof);
                    var retirement = settlement.RetireAsync(lease, _ => proof.Task, TimeSpan.Zero, CancellationToken.None,
                        () => { }, () => { }, failure => Task.FromException(failure));
                    if (index < RunExecutionSettlement.MaximumPendingRetirements)
                    {
                        await retirement;
                        lease.Dispose();
                    }
                    else excess = retirement;
                }
                Assert.False(excess!.IsCompleted);
                Assert.Equal(RunExecutionSettlement.MaximumPendingRetirements, settlement.PendingRetirementCount);
                proofs[^1].TrySetResult();
                await excess.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(settlement.HoldsConversation(leases[^1].Claim.ConversationId));
                leases[^1].Dispose();
                Assert.False(settlement.HoldsConversation(leases[^1].Claim.ConversationId));
            }
            finally
            {
                foreach (var proof in proofs) proof.TrySetResult();
                try { if (excess is not null) await excess; }
                finally
                {
                    foreach (var lease in leases) lease.Dispose();
                    try { await settlement.DrainRetirementsAsync(); }
                    finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                }
            }
        }

        [PostgreSqlFact]
        public async Task ShutdownJoinsOwnedControllerAndDoesNotTreatCancellationAsPhysicalProof()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            using var stopping = new CancellationTokenSource();
            var returnFromTransport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement.Execution? lease = null;
            Exception? observed = null;
            var released = 0;
            try
            {
                lease = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(
                    fixture.ConnectionString, () => released++));
                await RetirementTerminalAsync(fixture, lease.Claim.Id);
                await settlement.RetireAsync(lease, async token =>
                {
                    await returnFromTransport.Task;
                    token.ThrowIfCancellationRequested();
                }, TimeSpan.Zero, stopping.Token, () => { },
                    () => throw new InvalidOperationException("Cancellation is not physical settlement."), failure =>
                    {
                        observed = failure;
                        return Task.CompletedTask;
                    });
                lease.Dispose();
                stopping.Cancel();
                var drain = settlement.DrainRetirementsAsync();
                Assert.False(drain.IsCompleted);
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                returnFromTransport.TrySetResult();
                await drain.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsAssignableFrom<OperationCanceledException>(observed);
                Assert.Equal(0, released);
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                await AssertRetirementHistoryAsync(fixture);
            }
            finally
            {
                stopping.Cancel();
                returnFromTransport.TrySetResult();
                lease?.Dispose();
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlFact]
        public async Task CleanupDiagnosticFailurePreservesOriginalFaultAndSignalsHostingOwner()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement.Execution? lease = null;
            var primary = new TimeoutException("A runtime observation deadline is not settlement proof.");
            var diagnostic = new IOException("Required cleanup diagnostic failed.");
            try
            {
                lease = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                await RetirementTerminalAsync(fixture, lease.Claim.Id);
                await settlement.RetireAsync(lease, _ => proof.Task, TimeSpan.Zero, CancellationToken.None,
                    () => { }, () => throw new InvalidOperationException("Failed cleanup cannot be confirmed."),
                    _ => Task.FromException(diagnostic));
                lease.Dispose();
                proof.TrySetException(primary);
                var fatal = Assert.IsType<AggregateException>(await settlement.RetirementFailure.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains(fatal.Flatten().InnerExceptions, failure => ReferenceEquals(primary, failure));
                Assert.Contains(fatal.Flatten().InnerExceptions, failure => ReferenceEquals(diagnostic, failure));
                Assert.True(settlement.HoldsConversation(fixture.ConversationId));
                var joined = await Assert.ThrowsAsync<AggregateException>(() => settlement.DrainRetirementsAsync());
                Assert.Contains(joined.Flatten().InnerExceptions, failure => ReferenceEquals(primary, failure));
                await AssertRetirementHistoryAsync(fixture);
            }
            finally
            {
                proof.TrySetResult();
                lease?.Dispose();
                // The retained fault above was explicitly joined; a second empty drain is safe.
                try { await settlement.DrainRetirementsAsync(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeletionUsesSharedGuardUntilCleanupIsVerifiedAndDoesNotRecreateWorkspace(bool agent)
        {
            var fixture = await CreateFixture();
            var root = Path.Combine(Path.GetTempPath(), "harness-retirement-delete", Guid.NewGuid().ToString("N"));
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RunExecutionSettlement? settlement = null;
            RunExecutionSettlement.Execution? lease = null;
            try
            {
                await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
                    new CurrentUser(fixture.UserId, "Retirement owner"), root);
                using var client = factory.CreateClient();
                settlement = factory.Services.GetRequiredService<RunExecutionSettlement>();
                lease = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                var path = agent ? $"/api/agents/{fixture.AgentId}" : $"/api/conversations/{fixture.ConversationId}";
                using (var active = await client.DeleteAsync(path)) Assert.Equal(HttpStatusCode.Conflict, active.StatusCode);
                await RetirementTerminalAsync(fixture, lease.Claim.Id);
                await settlement.RetireAsync(lease, _ => physical.Task, TimeSpan.Zero, CancellationToken.None,
                    () => { }, () => confirmed.TrySetResult(), failure => Task.FromException(failure));
                lease.Dispose();
                using (var held = await client.DeleteAsync(path))
                {
                    Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
                    Assert.Contains("foreground execution cleanup remains owned", await held.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                }
                Assert.False(Directory.Exists(Path.Combine(root, WorkspaceSettings.UsersDirectory, fixture.UserId.ToString("D"), fixture.AgentId.ToString("D"))));
                physical.TrySetResult();
                await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                using (var deleted = await client.DeleteAsync(path)) Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                Assert.False(settlement.HoldsConversation(fixture.ConversationId));
                Assert.False(settlement.HoldsAgent(fixture.AgentId));
                lease.ConfirmCleanup();
                lease.Dispose();
                Assert.False(Directory.Exists(Path.Combine(root, WorkspaceSettings.UsersDirectory, fixture.UserId.ToString("D"), fixture.AgentId.ToString("D"))));
            }
            finally
            {
                physical.TrySetResult();
                lease?.Dispose();
                try { if (settlement is not null) await settlement.DrainRetirementsAsync(); }
                finally
                {
                    await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
            }
        }

        [PostgreSqlFact]
        public async Task CleanupDiagnosticPreservesOriginalFullLengthFailureText()
        {
            var fixture = await CreateFixture();
            var original = new string('x', 1_000);
            try
            {
                await RetirementTerminalAsync(fixture, fixture.RunId, original);
                Assert.True(await RunWorker.TryRecordCleanupFailureAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
                await AssertRetirementHistoryAsync(fixture, original);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [Fact]
        public async Task CleanupDiagnosticDeadlineDoesNotEscalateToWorkerFailure()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.False(await RunWorker.TryRecordCleanupFailureAsync(
                "Host=127.0.0.1;Database=unused;Username=unused;Pooling=false", Guid.NewGuid(), Guid.NewGuid(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cancellation.Token));
        }

        [Fact]
        public async Task CleanupDiagnosticDoesNotHideInvalidConfiguration()
        {
            await Assert.ThrowsAsync<ArgumentException>(() => RunWorker.TryRecordCleanupFailureAsync(
                "unsupported_connection_option=value", Guid.NewGuid(), Guid.NewGuid(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        }

        [PostgreSqlFact]
        public async Task SettlementKeepsCancelledSuccessorQueuedWhileOtherConversationsProceed()
        {
            var fixture = await CreateFixture();
            var otherConversation = Guid.NewGuid();
            var otherRun = Guid.NewGuid();
            var successor = Guid.NewGuid();
            var released = 0;
            var settlement = new RunExecutionSettlement();
            try
            {
                using var first = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => released++));
                Assert.Equal(fixture.RunId, first.Claim.Id);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE runs SET status = 'cancelled', completed_at = clock_timestamp()
                        WHERE id = @first;
                        INSERT INTO runs (id, owner_user_id, conversation_id, status)
                        VALUES (@successor, @owner, @conversation, 'queued');
                        INSERT INTO conversations (id, owner_user_id, agent_id, title)
                        VALUES (@other_conversation, @owner, @agent, 'Unrelated');
                        INSERT INTO runs (id, owner_user_id, conversation_id, status)
                        VALUES (@other_run, @owner, @other_conversation, 'queued');
                        """, connection);
                    command.Parameters.AddWithValue("first", fixture.RunId);
                    command.Parameters.AddWithValue("successor", successor);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    command.Parameters.AddWithValue("agent", fixture.AgentId);
                    command.Parameters.AddWithValue("other_conversation", otherConversation);
                    command.Parameters.AddWithValue("other_run", otherRun);
                    await command.ExecuteNonQueryAsync();
                }

                var competing = await Task.WhenAll(
                    settlement.ClaimAsync(fixture.ConnectionString, () => { }),
                    settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                using var other = Assert.Single(competing.OfType<RunExecutionSettlement.Execution>());
                Assert.Equal(otherRun, other.Claim.Id);
                Assert.Single(competing, result => result is null);
                Assert.Equal(0, released);

                // Physical settlement, not the earlier terminal database update, opens admission.
                first.Dispose();
                first.Dispose();
                Assert.Equal(1, released);
                using var next = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(successor, next.Claim.Id);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Found in staging: a Pod lost during a run blocked that conversation until the whole server restarted, for every owner (spec 13.5).
        [PostgreSqlFact]
        public async Task ACleanupThatFailedOnAGenerationIsReleasedByProofThatGenerationEnded()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                var releases = 0;
                var settled = 0;
                var generation = Guid.NewGuid();
                var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => releases++));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    UPDATE runs SET status = 'failed', completed_at = clock_timestamp() WHERE id = @run;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (gen_random_uuid(), @owner, @conversation, 'queued');
                    """, connection))
                {
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                await settlement.RetireAsync(execution, _ => Task.FromException(new ObjectDisposedException("client")), TimeSpan.Zero, CancellationToken.None,
                    () => throw new InvalidOperationException("Not pending."), () => throw new InvalidOperationException("Not proof."), _ =>
                    {
                        settlement.QuarantineUntilGenerationEnds(execution, fixture.UserId, generation, () => { settled++; return Task.CompletedTask; });
                        return Task.CompletedTask;
                    });
                execution.Dispose();
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));

                // Another generation or another owner proves nothing about this one.
                Assert.Equal(0, await settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, Guid.NewGuid()));
                Assert.Equal(0, await settlement.ReleaseAfterGenerationEndedAsync(Guid.NewGuid(), generation));
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(0, releases);

                Assert.Equal(1, await settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, generation));
                Assert.Equal(1, releases);
                Assert.Equal(1, settled);
                // The next turn, which waited in the queue, runs.
                using var next = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(fixture.ConversationId, next.Claim.ConversationId);
                Assert.Equal(0, await settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, generation));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The proof that lets a conversation go on does not depend on a diagnostic: one that fails is reported, and the guard still releases.
        [PostgreSqlFact]
        public async Task AGenerationsEndReleasesTheGuardEvenWhenAnotherRunsDiagnosticFails()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                var releases = 0;
                var generation = Guid.NewGuid();
                var execution = Assert.IsType<RunExecutionSettlement.Execution>(await settlement.ClaimAsync(fixture.ConnectionString, () => releases++));
                await settlement.RetireAsync(execution, _ => Task.FromException(new ObjectDisposedException("client")), TimeSpan.Zero, CancellationToken.None,
                    () => throw new InvalidOperationException("Not pending."), () => throw new InvalidOperationException("Not proof."), _ =>
                    {
                        settlement.QuarantineUntilGenerationEnds(execution, fixture.UserId, generation, () => throw new InvalidOperationException("A diagnostic failed."));
                        return Task.CompletedTask;
                    });
                execution.Dispose();
                Assert.Equal(0, releases);
                await Assert.ThrowsAsync<AggregateException>(() => settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, generation));
                Assert.Equal(1, releases);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task SettlementFailedCleanupQuarantinesConversationAndPreservesTerminalStatus()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                using var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () =>
                        throw new InvalidOperationException("Quarantine must not signal release.")));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    UPDATE runs SET status = 'cancelled', completed_at = clock_timestamp()
                    WHERE id = @run;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'queued');
                    """, connection))
                {
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                execution.RetainAfterCleanupFailure();
                Assert.True(await RunWorker.TryRecordCleanupFailureAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
                execution.Dispose();
                Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                await using var inspect = new NpgsqlCommand(
                    "SELECT status, error FROM runs WHERE id = @run", connection);
                inspect.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await inspect.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("cancelled", reader.GetString(0));
                Assert.Equal(RunWorker.ForegroundCleanupHistory, reader.GetString(1));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A run that never reached an execution environment has nothing there to wait for: when its cleanup fails (in practice
        // a subagent's settlement), the conversation goes on at once instead of waiting for a server restart, and what it
        // records does not claim it waits for an environment to stop.
        [PostgreSqlTheory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task CleanupWarningFollowsOnlyTheUnprovedExecutionGeneration(bool usedGeneration, bool jobRecoveryCancelled)
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                var releases = 0;
                var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => releases++));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    UPDATE runs SET status = 'failed', completed_at = clock_timestamp(), error = 'Original run failure.' WHERE id = @run;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (gen_random_uuid(), @owner, @conversation, 'queued');
                    """, connection))
                {
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }
                // The owner's runtime still runs the generation a run used, so only a run without one can be released now.
                var runtimes = new TestOwnerRuntimes(new NoopExecRuntime());
                Guid? generation = usedGeneration ? Guid.NewGuid() : null;
                runtimes.Status = new(OwnerRuntimeStates.Ready, generation, null, null, false);
                var broadcaster = new AssistantDeltaBroadcaster();
                using var subscription = Assert.IsType<AssistantDeltaBroadcaster.Subscription>(
                    broadcaster.Subscribe(fixture.UserId, fixture.ConversationId));
                await settlement.RetireAsync(execution, _ => Task.FromException(new TimeoutException("Settlement timed out.")),
                    TimeSpan.Zero, CancellationToken.None,
                    () => throw new InvalidOperationException("Not pending."), () => throw new InvalidOperationException("Not proof."),
                    failure => RunWorker.SettleFailedCleanupAsync(fixture.ConnectionString, settlement, runtimes, null,
                        broadcaster, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        execution.Claim, execution, generation, failure));
                execution.Dispose();

                Assert.Equal(usedGeneration ? 0 : 1, releases);
                using (var next = await settlement.ClaimAsync(fixture.ConnectionString, () => { }))
                    Assert.Equal(!usedGeneration, next?.Claim.ConversationId == fixture.ConversationId);
                await using var inspect = new NpgsqlCommand("SELECT error FROM runs WHERE id = @run", connection);
                inspect.Parameters.AddWithValue("run", fixture.RunId);
                var error = (string)(await inspect.ExecuteScalarAsync())!;
                if (generation is { } untilStopped)
                {
                    var historical = "Original run failure.\n" + RunWorker.ForegroundCleanupHistory;
                    var active = "Original run failure.\n" + RunWorker.ForegroundCleanupWaiting;
                    Assert.Equal(historical, error);
                    Assert.Equal(active, global::RunResponse.ReadExecutionError(error, settlement,
                        fixture.UserId, fixture.ConversationId, fixture.RunId));
                    Assert.Equal(historical, global::RunResponse.ReadExecutionError(active, settlement,
                        fixture.UserId, fixture.ConversationId, Guid.NewGuid()));
                    var blockedWait = ConversationReadModelsTests.ReadRecoveredProviderWait(
                        fixture.RunId, fixture.UserId, fixture.ConversationId, settlement);
                    Assert.True(blockedWait.GetProperty("resuming").GetBoolean());
                    Assert.Equal("blocked", blockedWait.GetProperty("executionCleanup").GetString());
                    Assert.True(subscription.DurableStateChanges.TryRead(out _));
                    Assert.Equal(0, await settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, Guid.NewGuid()));
                    if (jobRecoveryCancelled)
                    {
                        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = fixture.ConnectionString }).Build();
                        using var activeJobs = new ExecJobCancellationCoordinator();
                        var recovery = new OwnerGenerationRecovery(new ExecJobRecovery(configuration, new ExecJobWakeSignal(),
                            broadcaster, activeJobs), settlement);
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                            recovery.OnGenerationStoppedAsync(fixture.UserId, untilStopped, new CancellationToken(canceled: true)));
                    }
                    else
                        Assert.Equal(1, await settlement.ReleaseAfterGenerationEndedAsync(fixture.UserId, untilStopped));
                    Assert.Equal(1, releases);
                    Assert.True(subscription.DurableStateChanges.TryRead(out _));
                    Assert.Equal(historical, global::RunResponse.ReadExecutionError(error, settlement,
                        fixture.UserId, fixture.ConversationId, fixture.RunId));
                    Assert.Equal(historical, global::RunResponse.ReadExecutionError(active, settlement,
                        fixture.UserId, fixture.ConversationId, fixture.RunId));
                    var releasedWait = ConversationReadModelsTests.ReadRecoveredProviderWait(
                        fixture.RunId, fixture.UserId, fixture.ConversationId, settlement);
                    Assert.True(releasedWait.GetProperty("resuming").GetBoolean());
                    Assert.False(releasedWait.TryGetProperty("executionCleanup", out _));
                    using var next = await settlement.ClaimAsync(fixture.ConnectionString, () => { });
                    Assert.Equal(fixture.ConversationId, next?.Claim.ConversationId);
                }
                else
                {
                    Assert.DoesNotContain("proved stopped", error, StringComparison.Ordinal);
                    Assert.Contains("nothing of it is still running", error, StringComparison.Ordinal);
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A release stops the server while a run holds its owner's runtime (production 2026-11-09 and 2026-11-10: the model was
        // answering, no command ran). The close of the run's scope is still sent at shutdown and confirmed, so nothing records a
        // cleanup failure and the conversation is not held for an execution environment that has nothing of the run.
        [PostgreSqlFact]
        public async Task AServerStopStillClosesTheRunsScopeSoNothingRecordsACleanupFailure()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                var releases = 0;
                var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => releases++));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    UPDATE runs SET status = 'failed', completed_at = clock_timestamp(), error = 'Server stopped while this run was executing.'
                    WHERE id = @run;
                    """, connection))
                {
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await command.ExecuteNonQueryAsync();
                }
                var scope = new ShutdownScopeRuntime();
                var runtimes = new TestOwnerRuntimes(scope);
                runtimes.Status = new(OwnerRuntimeStates.Ready, runtimes.Generation, null, null, false);
                var runtime = new RetainedExecRuntime(runtimes, fixture.UserId, OwnerRuntimePurpose.Run);
                await runtime.ReadyAsync(CancellationToken.None); // The run used its owner's runtime: it holds a lease.
                using var stopping = new CancellationTokenSource();
                await stopping.CancelAsync();

                await settlement.RetireAsync(execution,
                    token => RunWorker.CloseRunResourcesAsync(execution.Claim, runtime, null, null, token),
                    TimeSpan.FromSeconds(7), stopping.Token,
                    () => throw new InvalidOperationException("Not pending."), () => throw new InvalidOperationException("Not deferred."),
                    failure => RunWorker.SettleFailedCleanupAsync(fixture.ConnectionString, settlement, runtimes, null,
                        new AssistantDeltaBroadcaster(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        execution.Claim, execution, runtime.Generation, failure, serverStopping: true));
                execution.Dispose();

                Assert.Equal([(fixture.AgentId, fixture.RunId)], scope.Closed);
                Assert.Equal(0, runtimes.LiveLeases);
                Assert.Equal(1, releases);
                await using var inspect = new NpgsqlCommand("SELECT error FROM runs WHERE id = @run", connection);
                inspect.Parameters.AddWithValue("run", fixture.RunId);
                Assert.Equal("Server stopped while this run was executing.", (string)(await inspect.ExecuteScalarAsync())!);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task FailureAfterForegroundProofCannotRequestOwnerGenerationRecovery()
        {
            var fixture = await CreateFixture();
            try
            {
                using var broadcaster = new AssistantDeltaBroadcaster();
                var settlement = new RunExecutionSettlement();
                using var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                var scope = new ShutdownScopeRuntime();
                var runtimes = new TestOwnerRuntimes(scope)
                {
                    AfterRelease = () => throw new IOException("Fixture lease bookkeeping failed after release.")
                };
                runtimes.Status = new(OwnerRuntimeStates.Ready, runtimes.Generation, null, null, false);
                var runtime = new RetainedExecRuntime(runtimes, fixture.UserId, OwnerRuntimePurpose.Run);
                await runtime.ReadyAsync(TestContext.Current.CancellationToken);
                await RetirementTerminalAsync(fixture, fixture.RunId);

                await settlement.RetireAsync(execution,
                    token => RunWorker.CloseRunResourcesAsync(execution.Claim, runtime, null, null, token),
                    TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken,
                    () => throw new InvalidOperationException("Fixture cleanup does not defer."),
                    () => throw new InvalidOperationException("Fixture cleanup fails after foreground proof."),
                    failure => RunWorker.SettleFailedCleanupAsync(fixture.ConnectionString, settlement, runtimes, null,
                        broadcaster, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        execution.Claim, execution, runtime.Generation, failure));
                execution.Dispose();

                Assert.Equal([(fixture.AgentId, fixture.RunId)], scope.Closed);
                Assert.Equal(0, runtimes.LiveLeases);
                Assert.False(settlement.HasGenerationQuarantine(fixture.UserId, runtimes.Generation));
                Assert.False(settlement.HoldsConversation(fixture.ConversationId));
                await AssertRetirementHistoryAsync(fixture, "Original cancellation detail.\n" +
                    "Harness could not confirm this run's cleanup, but nothing of it is still running, so this conversation continues.");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // When the close does fail while the server stops, the hold ends with the process and the next start's generation
        // recovery proves the commands stopped; what is recorded says so instead of claiming the conversation waits.
        [PostgreSqlFact]
        public async Task ACleanupThatFailsWhileTheServerStopsRecordsThatTheNextStartConfirmsIt()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand(
                    "UPDATE runs SET status = 'failed', completed_at = clock_timestamp() WHERE id = @run;", connection))
                {
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await command.ExecuteNonQueryAsync();
                }
                var runtimes = new TestOwnerRuntimes(new NoopExecRuntime());
                runtimes.Status = new(OwnerRuntimeStates.Ready, runtimes.Generation, null, null, false);
                await settlement.RetireAsync(execution, _ => Task.FromException(new HttpRequestException("The runtime did not answer.")),
                    TimeSpan.Zero, CancellationToken.None,
                    () => throw new InvalidOperationException("Not pending."), () => throw new InvalidOperationException("Not proof."),
                    failure => RunWorker.SettleFailedCleanupAsync(fixture.ConnectionString, settlement, runtimes, null,
                        new AssistantDeltaBroadcaster(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        execution.Claim, execution, runtimes.Generation, failure, serverStopping: true));
                execution.Dispose();

                await using var inspect = new NpgsqlCommand("SELECT error FROM runs WHERE id = @run", connection);
                inspect.Parameters.AddWithValue("run", fixture.RunId);
                var error = (string)(await inspect.ExecuteScalarAsync())!;
                Assert.Contains("when the server starts again", error, StringComparison.Ordinal);
                Assert.DoesNotContain("proved stopped", error, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task SettlementCancelledClaimDoesNotRetainAdmissionGate()
        {
            var fixture = await CreateFixture();
            var settlement = new RunExecutionSettlement();
            try
            {
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    settlement.ClaimAsync(fixture.ConnectionString, () => { }, cancellation.Token));
                using var execution = Assert.IsType<RunExecutionSettlement.Execution>(
                    await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
                Assert.Equal(fixture.RunId, execution.Claim.Id);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }

    // Stands in for ExecRuntime's scope close, which refuses a cancelled token before sending anything.
    private sealed class ShutdownScopeRuntime : IExecRuntime
    {
        internal List<(Guid Agent, Guid Run)> Closed { get; } = [];
        public ExecFileFence? FileExecutionFence => null;
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Closed.Add((agentId, runId));
            return Task.CompletedTask;
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

// A shutdown leaves a run's scope close a bounded budget instead of cancelling it (RunWorker.CloseRunScopeAsync).
public sealed class RunScopeCloseTests
{
    [Fact]
    public async Task ACloseThatStartsAfterShutdownIsSentWithALiveToken()
    {
        var runtime = new ObservedClose();
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var close = RunWorker.CloseRunScopeAsync(runtime, Guid.NewGuid(), Guid.NewGuid(), stopping.Token, Timeout.InfiniteTimeSpan);
        Assert.False(runtime.Token.IsCancellationRequested);
        runtime.Finish();
        await close;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShutdownDuringACloseLeavesItTheBudgetThenCancelsIt(bool budgetSpent)
    {
        var runtime = new ObservedClose();
        using var stopping = new CancellationTokenSource();
        var close = RunWorker.CloseRunScopeAsync(runtime, Guid.NewGuid(), Guid.NewGuid(), stopping.Token,
            budgetSpent ? TimeSpan.Zero : Timeout.InfiniteTimeSpan);
        Assert.False(runtime.Token.IsCancellationRequested);
        await stopping.CancelAsync();
        // A spent budget cancels the close on its timer; an unspent one never does.
        if (budgetSpent)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(10), runtime.Token));
        else Assert.False(runtime.Token.IsCancellationRequested);
        runtime.Finish();
        await close;
    }

    private sealed class ObservedClose : IExecRuntime
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Token { get; private set; }
        internal void Finish() => _finished.TrySetResult();
        public ExecFileFence? FileExecutionFence => null;
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Token = cancellationToken;
            return _finished.Task;
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
