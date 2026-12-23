using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Learning reads each source once, in the order messages and tool results last changed. Evidence that commits late or
// carries an old timestamp must not fall behind a window that is already frozen.
public sealed class SkillLearningEvidenceOrderTests
{
    [PostgreSqlFact]
    public async Task AWindowWaitsForUncommittedToolEvidence()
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
        var freezing = fixture.NextAsync();
        await WaitUntilBlockedByAsync(fixture.ConnectionString, writer.ProcessID);
        Assert.False(freezing.IsCompleted);
        await transaction.CommitAsync();
        var window = Assert.IsType<SkillLearningJob>(await freezing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(window.State.Sources, source => source.Id == fixture.Tool);
    }

    [PostgreSqlFact]
    public async Task EvidenceAddedWhileAWindowIsReadIsLeftForTheNextWindow()
    {
        await using var fixture = await Fixture.CreateAsync();
        var window = Assert.IsType<SkillLearningJob>(await fixture.NextAsync());
        Assert.Equal(fixture.Message, Assert.Single(window.State.Sources).Id);
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
            VALUES (@answer,@owner,@conversation,@run,2,'assistant','New progress',
                statement_timestamp()-interval '1 day');
            UPDATE tool_executions SET status='succeeded',exit_code=0,
                completed_at=requested_at,provider_result_content='New tool result'
            WHERE id=@tool;
            """);
        await fixture.Store.SaveAsync(window, "done", window.State, TestContext.Current.CancellationToken);
        await fixture.SqlAsync("""
            UPDATE skill_learning_scopes SET last_checked_at='-infinity'
            WHERE scope_id=(SELECT id FROM execution_scopes WHERE conversation_id=@conversation);
            """);
        var next = Assert.IsType<SkillLearningJob>(await fixture.NextAsync());
        // The user message is carried as the request this work belongs to; it is not read again.
        var added = next.State.Sources.Where(source => !source.RelatedContext).ToArray();
        Assert.Equal(new[] { fixture.Tool, fixture.Answer }.Order(), added.Select(source => source.Id).Order());
        Assert.All(added, source => Assert.True(source.At > window.State.Sources[^1].At));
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
        internal Guid Message { get; } = Guid.NewGuid();
        internal Guid Answer { get; } = Guid.NewGuid();
        internal Guid Tool { get; } = Guid.NewGuid();
        internal required SkillLearningStore Store { get; init; }

        internal static async Task<Fixture> CreateAsync()
        {
            var configuration = PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!,
                $"evidence-order-{Guid.NewGuid():N}", "Evidence order owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var catalog = new SkillStore(PostgreSqlFactAttribute.ConnectionString!);
            var fixture = new Fixture { Owner = owner.Id, Store = new(configuration, catalog) };
            try
            {
                // Learning starts before the evidence is written, so its windows follow the live cursor.
                await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, TestContext.Current.CancellationToken);
                await fixture.SqlAsync("""
                    INSERT INTO agents (id,owner_user_id,name,system_prompt)
                    VALUES (@agent,@owner,'Ordering agent','Be precise');
                    INSERT INTO conversations (id,owner_user_id,agent_id,title)
                    VALUES (@conversation,@owner,@agent,'Ordering');
                    INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at,completed_at)
                    VALUES (@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
                    INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES (@message,@owner,@conversation,@run,0,'user','Start the work');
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

        internal Task<SkillLearningJob?> NextAsync() => Store.NextAsync(TestContext.Current.CancellationToken);

        internal async Task SqlAsync(string sql, NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
        {
            await using var owned = connection is null ? new NpgsqlConnection(ConnectionString) : null;
            if (owned is not null) await owned.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection ?? owned!, transaction);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("conversation", Conversation);
            command.Parameters.AddWithValue("run", Run);
            command.Parameters.AddWithValue("message", Message);
            command.Parameters.AddWithValue("answer", Answer);
            command.Parameters.AddWithValue("tool", Tool);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
    }
}
