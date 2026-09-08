using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerEvidenceOrderingTests
{
    [PostgreSqlFact]
    public async Task ObservationWaitsForUncommittedToolEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var writer = new NpgsqlConnection(fixture.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await fixture.SqlAsync("""
            UPDATE tool_executions SET status='succeeded',exit_code=0,
                completed_at=clock_timestamp(),provider_result_content='Finished work'
            WHERE id=@tool;
            """, writer, transaction);
        var observation = fixture.BeginAsync();
        await WaitUntilBlockedByAsync(fixture.ConnectionString, writer.ProcessID);
        Assert.False(observation.IsCompleted);
        await transaction.CommitAsync();
        var snapshot = await observation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(snapshot.Events, item => item.Id == fixture.Tool);
    }

    [PostgreSqlFact]
    public async Task EvidenceAddedDuringGenerationRemainsBeyondPendingCursor()
    {
        await using var fixture = await Fixture.CreateAsync();
        var pending = await fixture.BeginAsync();
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,2,'assistant','New progress',
                statement_timestamp()-interval '1 day');
            UPDATE tool_executions SET status='succeeded',exit_code=0,
                completed_at=requested_at,provider_result_content='New tool result'
            WHERE id=@tool;
            """);
        await fixture.CompleteAsync(pending);
        var next = await fixture.BeginAsync();
        Assert.Equal(2, next.Events.Count);
        Assert.Contains(next.Events, item => item.Id == fixture.Tool);
        Assert.Contains(next.Events, item => item.Role == "assistant");
        Assert.All(next.Events, item => Assert.True(item.CreatedAt > pending.Events[^1].CreatedAt));
    }

    [PostgreSqlFact]
    public async Task EvidenceWriterDoesNotBlockOrdinaryConversationUpdate()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var writer = new NpgsqlConnection(fixture.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await fixture.SqlAsync("""
            UPDATE tool_executions SET status='succeeded',exit_code=0,completed_at=clock_timestamp()
            WHERE id=@tool;
            """, writer, transaction);
        // Cancellation clears this non-key field before updating tool rows. A new
        // exclusive evidence lock would invert that existing lock order.
        await fixture.SqlAsync("""
            SET statement_timeout='5s';
            UPDATE conversations SET provider_continuation_id=NULL WHERE id=@conversation;
            """);
        await transaction.CommitAsync();
    }

    private static async Task WaitUntilBlockedByAsync(string connectionString, int blockingPid)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var monitor = new NpgsqlConnection(connectionString);
        await monitor.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE @blocker=ANY(pg_blocking_pids(pid)));
            """, monitor);
        command.Parameters.AddWithValue("blocker", blockingPid);
        while (await command.ExecuteScalarAsync(deadline.Token) is not true)
            await Task.Delay(10, deadline.Token);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;
        internal required Guid Owner { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid Conversation { get; } = Guid.NewGuid();
        internal Guid Run { get; } = Guid.NewGuid();
        internal Guid Tool { get; } = Guid.NewGuid();
        internal required GoalLedgerStore Store { get; init; }

        internal static async Task<Fixture> CreateAsync()
        {
            var configuration = PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!,
                $"ledger-order-{Guid.NewGuid():N}", "Ledger ordering owner");
            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            var fixture = new Fixture { Owner = owner.Id, Store = new(configuration) };
            try
            {
                await fixture.SqlAsync("""
                    INSERT INTO agents (id,owner_user_id,name,system_prompt)
                    VALUES (@agent,@owner,'Ordering agent','Be precise');
                    INSERT INTO conversations (id,owner_user_id,agent_id,title)
                    VALUES (@conversation,@owner,@agent,'Ordering');
                    INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at)
                    VALUES (@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Start the work');
                    INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
                        run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                        command,status,requested_at,started_at)
                    VALUES (@tool,@owner,@agent,@conversation,@run,1,1,'ordering-tool',gen_random_uuid(),'exec','{}','test','running',
                        statement_timestamp()-interval '2 days',statement_timestamp()-interval '2 days');
                    """);
                return fixture;
            }
            catch (Exception setupFailure)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Ordering fixture setup and cleanup both failed.",
                        setupFailure, cleanupFailure);
                }
                throw;
            }
        }

        internal Task<GoalLedgerObservationSource> BeginAsync() => Store.BeginAsync(
            Owner, Conversation, Run, false, null, TestContext.Current.CancellationToken);

        internal Task CompleteAsync(GoalLedgerObservationSource source) => Store.ApplyAsync(
            source, Owner, Conversation,
            GoalLedgerTestDelta.ForLedger(source, new("Continue", [new("Finish", "active", [])])), null, TestContext.Current.CancellationToken);

        internal async Task SqlAsync(string sql, NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
        {
            await using var owned = connection is null ? new NpgsqlConnection(ConnectionString) : null;
            if (owned is not null) await owned.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection ?? owned!, transaction);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("conversation", Conversation);
            command.Parameters.AddWithValue("run", Run);
            command.Parameters.AddWithValue("tool", Tool);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
    }
}
