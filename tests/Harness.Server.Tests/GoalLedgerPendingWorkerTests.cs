using System.Net.Http.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerPendingWorkerTests
{
    [Fact]
    public async Task RuntimeBarrierWaitsForBothRecoveryOwners()
    {
        var readiness = new ServerRecoveryReadiness();
        var wait = readiness.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        readiness.MarkRunsRecovered();
        Assert.False(wait.IsCompleted);
        readiness.MarkJobsRecovered();
        await wait;
        await readiness.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RuntimeBarrierPreservesFailureAndCancellation()
    {
        var readiness = new ServerRecoveryReadiness();
        var failure = new InvalidOperationException("Recovery failed before evidence was settled.");
        readiness.MarkFailed(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => readiness.WaitAsync(TestContext.Current.CancellationToken)));
        using var cancellation = new CancellationTokenSource();
        var pending = new ServerRecoveryReadiness().WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void FailurePolicyPreservesCancellationAndTransientStorageRecovery()
    {
        Assert.False(GoalLedgerObserver.ShouldHoldFailure(new OperationCanceledException()));
        Assert.False(GoalLedgerObserver.ShouldHoldFailure(new TimeoutException()));
        Assert.False(GoalLedgerObserver.ShouldHoldFailure(new NpgsqlException("disconnected", new IOException())));
        Assert.False(GoalLedgerObserver.ShouldHoldFailure(new PostgresException("terminating connection", "FATAL", "FATAL", "57P01")));
        Assert.True(GoalLedgerObserver.ShouldHoldFailure(new GoalLedgerUnavailableException("invalid proposal")));
        Assert.True(GoalLedgerObserver.ShouldHoldFailure(new ProviderUnavailableException("provider outage")));
        Assert.True(GoalLedgerObserver.ShouldHoldFailure(new ProviderFunctionSubmissionException("provider", "missing_call", null)));
    }

    [PostgreSqlFact]
    public async Task SelectedBackgroundWorkDefersWhenForegroundQueuesBeforeAdmission()
    {
        var cs = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"goal-defer-{Guid.NewGuid():N}", "Goal defer owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var message = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "Keep this goal while foreground work starts." }, token);
            message.EnsureSuccessStatusCode();
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            Guid scope;
            await using (var query = new NpgsqlCommand("SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection))
            {
                query.Parameters.AddWithValue("conversation", conversation.Id);
                scope = (Guid)(await query.ExecuteScalarAsync(token))!;
            }
            var after = Guid.Empty;
            GoalLedgerPendingWork? selected = null;
            while ((await GoalLedgerPendingWorker.ReadPendingAsync(cs, owner.Id, after, token)).Work is { } pending)
            {
                if (pending.Scope == scope) { selected = pending; break; }
                after = pending.Scope;
            }
            Assert.NotNull(selected);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using (var queue = new NpgsqlCommand("""
                SELECT id FROM conversations WHERE id=@conversation FOR UPDATE;
                INSERT INTO runs (id,owner_user_id,conversation_id,status)
                VALUES (gen_random_uuid(),@owner,@conversation,'queued');
                """, connection, transaction))
            {
                queue.Parameters.AddWithValue("conversation", conversation.Id);
                queue.Parameters.AddWithValue("owner", owner.Id);
                await queue.ExecuteNonQueryAsync(token);
            }
            var admission = new GoalLedgerStore(configuration).BeginAsync(owner.Id, conversation.Id,
                Guid.Empty, false, null, token, executionScopeId: scope);
            Assert.False(admission.IsCompleted);
            await transaction.CommitAsync(token);
            await Assert.ThrowsAsync<GoalLedgerAdmissionDeferredException>(() => admission);
            await using var verify = new NpgsqlCommand("""
                SELECT failed_generation,(SELECT count(*) FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation)
                FROM goal_ledgers WHERE scope_id=@scope;
                """, connection);
            verify.Parameters.AddWithValue("conversation", conversation.Id);
            verify.Parameters.AddWithValue("scope", scope);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(-1, reader.GetInt64(0));
            Assert.Equal(0, reader.GetInt64(1));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task FailureSettlementIsAtomicAndDoesNotHoldCancelledOrChangedWork()
    {
        var cs = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"goal-drain-{Guid.NewGuid():N}", "Goal Drain User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var message = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "Remember this standalone requested outcome." }, token);
            message.EnsureSuccessStatusCode();
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            Guid scope;
            await using (var query = new NpgsqlCommand("SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection))
            {
                query.Parameters.AddWithValue("conversation", conversation.Id);
                scope = (Guid)(await query.ExecuteScalarAsync(token))!;
            }
            // Admission failures have no persisted attempt; hold only unchanged work.
            var admission = new GoalLedgerPendingWork(owner.Id, conversation.Id, scope,
                await Read("dirty_generation"), await Read("progress_revision"));
            await new GoalLedgerStore(configuration).HoldFailedAdmissionAsync(admission, token);
            Assert.Equal(admission.Generation, await Read("failed_generation"));
            await Mutate("UPDATE goal_ledgers SET failed_generation=-1,progress_revision=progress_revision+1 WHERE scope_id=@scope");
            await new GoalLedgerStore(configuration).HoldFailedAdmissionAsync(admission, token);
            Assert.Equal(-1, await Read("failed_generation"));
            admission = admission with { Progress = await Read("progress_revision") };
            await Mutate("UPDATE goal_ledgers SET dirty_generation=dirty_generation+1 WHERE scope_id=@scope");
            await new GoalLedgerStore(configuration).HoldFailedAdmissionAsync(admission, token);
            Assert.Equal(-1, await Read("failed_generation"));

            var store = new GoalLedgerStore(configuration);
            var source = await Begin();
            await Mutate("UPDATE messages SET content=content WHERE conversation_id=@conversation");
            Assert.Equal(source.DirtyGeneration, await Read("dirty_generation"));
            await store.FailAsync(source, owner.Id, conversation.Id, "invalid submission", token);
            Assert.Equal(source.DirtyGeneration, await Read("failed_generation"));
            Assert.Equal(source.ProgressRevision, await Read("progress_revision"));

            // Explicit observation cannot bypass an unchanged failure hold.
            await Assert.ThrowsAsync<GoalLedgerAdmissionHeldException>(() => Begin());
            await Mutate("UPDATE goal_ledgers SET dirty_generation=dirty_generation+1 WHERE scope_id=@scope");
            var cancelled = await Begin();
            await Mutate("UPDATE goal_ledgers SET failed_generation=-1 WHERE scope_id=@scope");
            await store.FailAsync(cancelled, owner.Id, conversation.Id, "cancelled", token, holdGeneration: false);
            await store.FailAsync(cancelled, owner.Id, conversation.Id, "late duplicate", token);
            Assert.Equal(-1, await Read("failed_generation"));

            foreach (var change in new[]
            {
                "UPDATE goal_ledgers SET dirty_generation=dirty_generation+1 WHERE scope_id=@scope",
                "UPDATE goal_ledgers SET progress_revision=progress_revision+1 WHERE scope_id=@scope",
                "UPDATE execution_scopes SET evidence_epoch=evidence_epoch+1 WHERE id=@scope"
            })
            {
                source = await Begin();
                await Mutate(change);
                await store.FailAsync(source, owner.Id, conversation.Id, "stale failure", token);
                Assert.Equal(-1, await Read("failed_generation"));
            }

            // Reject a hold write to verify its preceding attempt update rolls back too.
            source = await Begin();
            var trigger = "test_goal_hold_" + Guid.NewGuid().ToString("N");
            try
            {
                await Mutate($"""
                    CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN RAISE EXCEPTION 'fixture hold failure'; END $$;
                    CREATE TRIGGER {trigger} BEFORE UPDATE OF failed_generation ON goal_ledgers
                    FOR EACH ROW WHEN (NEW.scope_id='{scope}'::uuid) EXECUTE FUNCTION {trigger}();
                    """);
                await Assert.ThrowsAsync<PostgresException>(() => store.FailAsync(source, owner.Id, conversation.Id, "invalid", token));
                await using var query = new NpgsqlCommand("SELECT status FROM conversation_goal_ledger_updates WHERE id=@id", connection);
                query.Parameters.AddWithValue("id", source.AttemptId);
                Assert.Equal("pending", await query.ExecuteScalarAsync(token));
                Assert.Equal(-1, await Read("failed_generation"));
            }
            finally
            {
                await Mutate($"DROP TRIGGER IF EXISTS {trigger} ON goal_ledgers; DROP FUNCTION IF EXISTS {trigger}()");
            }
            await store.FailAsync(source, owner.Id, conversation.Id, "retry settlement", token);
            Assert.Equal(source.DirtyGeneration, await Read("failed_generation"));

            // Changed evidence admits a retry; late failure cannot overwrite its success.
            await Mutate("UPDATE goal_ledgers SET dirty_generation=dirty_generation+1 WHERE scope_id=@scope");
            source = await Begin();
            await store.ApplyAsync(source, owner.Id, conversation.Id,
                "{\"decision\":\"apply\",\"operations\":[]}", null, token);
            await store.FailAsync(source, owner.Id, conversation.Id, "late failure", token);
            await using (var query = new NpgsqlCommand("SELECT status FROM conversation_goal_ledger_updates WHERE id=@id", connection))
            {
                query.Parameters.AddWithValue("id", source.AttemptId);
                Assert.Equal("succeeded", await query.ExecuteScalarAsync(token));
            }

            // Presentation changes do not justify another provider request; execution changes do.
            await Mutate("UPDATE goal_ledgers SET dirty_generation=dirty_generation+1 WHERE scope_id=@scope");
            await Mutate("UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id IS NULL");
            await PostgresTestSupport.RunProviderMaintenanceAsync(configuration, token);
            await Mutate("UPDATE goal_ledgers SET failed_generation=dirty_generation WHERE scope_id=@scope");
            var held = await Read("failed_generation");
            await Mutate("UPDATE providers SET name=name||' renamed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)");
            await PostgresTestSupport.RunProviderMaintenanceAsync(configuration, token);
            Assert.Equal(held, await Read("dirty_generation"));
            await Assert.ThrowsAsync<GoalLedgerAdmissionHeldException>(() => Begin());
            await Mutate("UPDATE providers SET model=model||'-changed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)");
            await PostgresTestSupport.RunProviderMaintenanceAsync(configuration, token);
            Assert.Equal(held + 1, await Read("dirty_generation"));
            source = await Begin();
            await store.FailAsync(source, owner.Id, conversation.Id, "cancelled after provider change", token, holdGeneration: false);

            Task<GoalLedgerObservationSource> Begin() => store.BeginAsync(owner.Id, conversation.Id,
                Guid.Empty, false, null, token, executionScopeId: scope);
            async Task<long> Read(string field)
            {
                await using var query = new NpgsqlCommand($"SELECT {field} FROM goal_ledgers WHERE scope_id=@scope", connection);
                query.Parameters.AddWithValue("scope", scope);
                return (long)(await query.ExecuteScalarAsync(token))!;
            }
            async Task Mutate(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("scope", scope);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                await command.ExecuteNonQueryAsync(token);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
