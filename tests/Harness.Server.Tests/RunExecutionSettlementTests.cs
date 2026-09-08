using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [Fact]
    public async Task CleanupDiagnosticDeadlineDoesNotEscalateToWorkerFailure()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.False(await RunWorker.TryRecordCleanupFailureAsync(
            "Host=127.0.0.1;Database=unused;Username=unused;Pooling=false", Guid.NewGuid(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cancellation.Token));
    }

    [Fact]
    public async Task CleanupDiagnosticDoesNotHideInvalidConfiguration()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RunWorker.TryRecordCleanupFailureAsync(
            "unsupported_connection_option=value", Guid.NewGuid(),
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
            Assert.True(await RunWorker.TryRecordCleanupFailureAsync(fixture.ConnectionString, fixture.RunId,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            execution.Dispose();
            Assert.Null(await settlement.ClaimAsync(fixture.ConnectionString, () => { }));
            await using var inspect = new NpgsqlCommand(
                "SELECT status, error FROM runs WHERE id = @run", connection);
            inspect.Parameters.AddWithValue("run", fixture.RunId);
            await using var reader = await inspect.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("cancelled", reader.GetString(0));
            Assert.Contains("server restarts", reader.GetString(1), StringComparison.Ordinal);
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
