using System.Net.Http.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerPendingWorkerTests
{
    [Fact]
    public async Task RuntimeBarrierWaitsForBothRecoveryOwners()
    {
        var readiness = new RuntimeRecoveryReadiness();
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
        var readiness = new RuntimeRecoveryReadiness();
        var failure = new InvalidOperationException("Recovery failed before evidence was settled.");
        readiness.MarkFailed(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => readiness.WaitAsync(TestContext.Current.CancellationToken)));
        using var cancellation = new CancellationTokenSource();
        var pending = new RuntimeRecoveryReadiness().WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [PostgreSqlFact]
    public async Task FailedGenerationDoesNotConsumeConcurrentEvidenceOrPartialProgress()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"goal-drain-{Guid.NewGuid():N}", "Goal Drain User");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var message = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                new { content = "Remember this standalone requested outcome." });
            message.EnsureSuccessStatusCode();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            GoalLedgerPendingWork work;
            await using (var query = new NpgsqlCommand("""
                SELECT ledger.scope_id,ledger.dirty_generation,ledger.progress_revision
                FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                WHERE scope.conversation_id=@conversation AND scope.kind='ordinary';
                """, connection))
            {
                query.Parameters.AddWithValue("conversation", conversation.Id);
                await using var reader = await query.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                work = new(owner.Id, conversation.Id, reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2));
            }
            await MutateAsync("UPDATE messages SET content=content WHERE conversation_id=@conversation");
            Assert.Equal(work.Generation, await ReadGenerationAsync());
            await GoalLedgerPendingWorker.SuppressUnchangedFailureAsync(connectionString, work,
                TestContext.Current.CancellationToken);
            Assert.Equal(work.Generation, await ReadFailedAsync());
            await MutateAsync("UPDATE goal_ledgers SET failed_generation=-1,dirty_generation=dirty_generation+1 WHERE scope_id=@scope");
            await GoalLedgerPendingWorker.SuppressUnchangedFailureAsync(connectionString, work,
                TestContext.Current.CancellationToken);
            Assert.Equal(-1L, await ReadFailedAsync());
            await MutateAsync("UPDATE goal_ledgers SET dirty_generation=dirty_generation-1,progress_revision=progress_revision+1 WHERE scope_id=@scope");
            await GoalLedgerPendingWorker.SuppressUnchangedFailureAsync(connectionString, work,
                TestContext.Current.CancellationToken);
            Assert.Equal(-1L, await ReadFailedAsync());

            // Presentation changes do not justify another provider request. A
            // change to the selected provider's execution configuration does.
            await MutateAsync("UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id=@owner");
            await MutateAsync("UPDATE goal_ledgers SET failed_generation=dirty_generation WHERE scope_id=@scope");
            var heldGeneration = await ReadFailedAsync();
            await MutateAsync("UPDATE providers SET name=name||' renamed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            Assert.Equal(heldGeneration, await ReadGenerationAsync());
            await MutateAsync("UPDATE providers SET model=model||'-changed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            Assert.Equal(heldGeneration + 1, await ReadGenerationAsync());

            async Task<long> ReadGenerationAsync()
            {
                await using var query = new NpgsqlCommand("SELECT dirty_generation FROM goal_ledgers WHERE scope_id=@scope", connection);
                query.Parameters.AddWithValue("scope", work.Scope);
                return (long)(await query.ExecuteScalarAsync())!;
            }
            async Task<long> ReadFailedAsync()
            {
                await using var query = new NpgsqlCommand("SELECT failed_generation FROM goal_ledgers WHERE scope_id=@scope", connection);
                query.Parameters.AddWithValue("scope", work.Scope);
                return (long)(await query.ExecuteScalarAsync())!;
            }
            async Task MutateAsync(string sql)
            {
                await using var update = new NpgsqlCommand(sql, connection);
                update.Parameters.AddWithValue("scope", work.Scope);
                update.Parameters.AddWithValue("owner", owner.Id);
                update.Parameters.AddWithValue("conversation", conversation.Id);
                await update.ExecuteNonQueryAsync();
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
}
