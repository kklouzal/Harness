using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RunCancellationAdmissionPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task RegistrationChecksDurableCancellationBeforeExecution()
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cancellation-admission-{Guid.NewGuid():N}", "Cancellation owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var agentId = Guid.NewGuid();
            var conversationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Cancellation agent', 'Be helpful.');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title,
                                               provider_id, selected_model)
                    SELECT @conversation, @owner, @agent, 'Cancellation test', p.id, p.model
                    FROM provider_defaults defaults
                    JOIN providers p ON p.id=defaults.default_chat_provider_id
                    WHERE defaults.owner_user_id IS NULL;
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, request_id)
                    VALUES (@run, @owner, @conversation, 'queued', 'cancellation-test');
                    """, connection);
                insert.Parameters.AddWithValue("agent", agentId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversationId);
                insert.Parameters.AddWithValue("run", runId);
                await insert.ExecuteNonQueryAsync(token);
            }

            var claim = await RunWorker.ClaimAsync(connectionString, token);
            Assert.NotNull(claim);
            Assert.Equal(runId, claim.Id);
            using var coordinator = new RunCancellationCoordinator();
            using (var registration = coordinator.Register(runId, token))
                await RunWorker.EnsureClaimExecutionEligibleAsync(
                    connectionString, owner.Id, runId, registration.Token);

            // The durable mutation and its signal both precede registration. A transaction that adds a row to the run, which
            // key-shares it, does not hold the Stop up.
            await using (var connection = new NpgsqlConnection(connectionString))
            await using (var adding = new NpgsqlConnection(connectionString))
            {
                await adding.OpenAsync(token);
                await using var addition = await adding.BeginTransactionAsync(token);
                await using var share = new NpgsqlCommand("SELECT id FROM runs WHERE id=@run FOR KEY SHARE", adding, addition);
                share.Parameters.AddWithValue("run", runId);
                Assert.Equal(runId, await share.ExecuteScalarAsync(token));

                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                await using (var limit = new NpgsqlCommand("SET LOCAL lock_timeout='5s'", connection, transaction))
                    await limit.ExecuteNonQueryAsync(token);
                Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(
                    connection, transaction, owner.Id, runId, token));
                await transaction.CommitAsync(token);
            }
            coordinator.Cancel(runId);
            using (var registration = coordinator.Register(runId, token))
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    RunWorker.EnsureClaimExecutionEligibleAsync(
                        connectionString, owner.Id, runId, registration.Token));
            Assert.Equal(0, coordinator.EntryCount);

            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, token);
            Assert.NotNull(provider);
            var cron = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var job = await cron.CreateAsync(owner.Id, agentId,
                new CronJobInput("Scheduled test", 60, 60, true, false,
                    provider, provider.Model, null), now.AddMinutes(-2), token);
            Assert.Equal(CronMutationStatus.Succeeded, job.Status);
            var queued = await cron.ProcessOneAsync(now, token);
            Assert.NotNull(queued.QueuedRunId);
            var scheduledClaim = await RunWorker.ClaimAsync(connectionString, token);
            Assert.NotNull(scheduledClaim);
            Assert.Equal(queued.QueuedRunId, scheduledClaim.Id);
            var cancellation = await cron.CancelActiveAsync(owner.Id, job.Job!.Id, token);
            Assert.NotNull(cancellation);
            Assert.Equal(scheduledClaim.Id, cancellation.CancelledRunId);
            coordinator.Cancel(scheduledClaim.Id);
            using (var registration = coordinator.Register(scheduledClaim.Id, token))
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    RunWorker.EnsureClaimExecutionEligibleAsync(
                        connectionString, owner.Id, scheduledClaim.Id, registration.Token));
            await RunWorker.MarkFailedAsync(connectionString, scheduledClaim.OwnerUserId, scheduledClaim.Id,
                "Cancelled before execution.", token);

            await using var verifyConnection = new NpgsqlConnection(connectionString);
            await verifyConnection.OpenAsync(token);
            await using var verify = new NpgsqlCommand(
                "SELECT status FROM runs WHERE id=@run", verifyConnection);
            verify.Parameters.AddWithValue("run", scheduledClaim.Id);
            Assert.Equal("cancelled", await verify.ExecuteScalarAsync(token));
            Assert.Equal(0, coordinator.EntryCount);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
