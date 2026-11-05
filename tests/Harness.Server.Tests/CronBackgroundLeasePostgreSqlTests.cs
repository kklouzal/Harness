using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CronJobStorePostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("queued", false, false)]
    [InlineData("running", true, false)]
    [InlineData("interrupted", true, false)]
    [InlineData("cancelled", true, false)]
    [InlineData("succeeded", true, false)]
    [InlineData("succeeded", true, true)]
    public async Task ScheduledHistoryDeletionRetainsEveryOccupiedBackgroundLease(string status, bool started, bool settled)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"cron-bg-lease-{Guid.NewGuid():N}", "Cron lease fixture");
        var owner = await TestDatabase.InitializeAsync(config);
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, default));
            var agent = Guid.NewGuid();
            await InsertAgent(cs, owner.Id, agent);
            var store = new CronJobStore(config, new ConversationDeletionSettlement(config, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(owner.Id, agent,
                new("Synthetic scheduled fixture; never executed", 60, 60, false, false, provider, provider.Model, null), now, default);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            var cron = created.Job!.Id;
            await ForceDue(cs, cron, now.AddMinutes(-1));
            var queued = await store.ProcessOneAsync(now, default);
            var run = Assert.IsType<Guid>(queued.QueuedRunId);
            await SetRunTerminal(cs, run);
            var background = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await SeedScheduledBackgroundAsync(connection, null, cron, run, background, status, started, settled);
            Assert.Equal(settled ? CronMutationStatus.Succeeded : CronMutationStatus.Active,
                await store.DeleteAsync(owner.Id, cron, default));
            await using var retained = new NpgsqlCommand("SELECT count(*) FROM exec_jobs WHERE id=@id", connection);
            retained.Parameters.AddWithValue("id", background);
            Assert.Equal(settled ? 0L : 1L, await retained.ExecuteScalarAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task SeedScheduledBackgroundAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid cron, Guid run, Guid background, string status, bool started, bool settled)
    {
        await using var command = new NpgsqlCommand("""
            WITH synthetic_tool AS (
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                    sequence,run_sequence,provider_call_id,command,status,stdout,stderr,exit_code,
                    requested_at,completed_at)
                SELECT @tool,j.owner_user_id,j.agent_id,j.conversation_id,@run,1,1,
                    'synthetic_background_admission','Synthetic fixture; never executed','succeeded','','',0,
                    clock_timestamp(),clock_timestamp()
                FROM cron_jobs j WHERE j.id=@cron RETURNING id,owner_user_id,agent_id,conversation_id,run_id
            )
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,
                tool_execution_id,command,status,started_at,completed_at,exit_code,process_settled_at)
            SELECT @background,owner_user_id,agent_id,conversation_id,run_id,id,'Synthetic fixture; never executed',
                @status,CASE WHEN @started THEN clock_timestamp() END,
                CASE WHEN @status NOT IN ('queued','running') THEN clock_timestamp() END,
                CASE WHEN @status='succeeded' THEN 0 END,CASE WHEN @settled THEN clock_timestamp() END
            FROM synthetic_tool;
            """, connection, transaction);
        command.Parameters.AddWithValue("tool", Guid.NewGuid());
        command.Parameters.AddWithValue("cron", cron);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("background", background);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("started", started);
        command.Parameters.AddWithValue("settled", settled);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [PostgreSqlFact]
    public async Task ScheduledDeletionRechecksBackgroundAdmissionAfterItsConversationLockWait()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"cron-bg-race-{Guid.NewGuid():N}", "Cron deletion race fixture");
        var owner = await TestDatabase.InitializeAsync(config);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        Task<CronMutationStatus>? deletion = null;
        try
        {
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, deadline.Token));
            var agent = Guid.NewGuid();
            await InsertAgent(cs, owner.Id, agent);
            var store = new CronJobStore(config, new ConversationDeletionSettlement(config, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            var now = DateTime.UtcNow;
            var created = await store.CreateAsync(owner.Id, agent,
                new("Synthetic scheduled race; never executed", 60, 60, false, false, provider, provider.Model, null), now, deadline.Token);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            var cron = created.Job!.Id;
            await ForceDue(cs, cron, now.AddMinutes(-1));
            var run = Assert.IsType<Guid>((await store.ProcessOneAsync(now, deadline.Token)).QueuedRunId);
            await SetRunTerminal(cs, run);
            await using var admission = new NpgsqlConnection(cs);
            await admission.OpenAsync(deadline.Token);
            await using var transaction = await admission.BeginTransactionAsync(deadline.Token);
            await using (var locked = new NpgsqlCommand("""
                SELECT c.id FROM conversations c JOIN cron_jobs j ON j.conversation_id=c.id
                    WHERE j.id=@cron FOR UPDATE OF c;
                """, admission, transaction))
            {
                locked.Parameters.AddWithValue("cron", cron);
                Assert.IsType<Guid>(await locked.ExecuteScalarAsync(deadline.Token));
            }
            var application = $"cron-deletion-wait-{Guid.NewGuid():N}";
            var deleteCs = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = application }.ConnectionString;
            var deleteStore = new CronJobStore(PostgresTestSupport.Configuration(deleteCs, application, "Deletion waiter"), new ConversationDeletionSettlement(PostgresTestSupport.Configuration(deleteCs, application, "Deletion waiter"), new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
            deletion = deleteStore.DeleteAsync(owner.Id, cron, deadline.Token);
            await using var monitor = new NpgsqlConnection(cs);
            await monitor.OpenAsync(deadline.Token);
            await using (var waiting = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name=@application
                    AND wait_event_type='Lock' AND @blocker=ANY(pg_blocking_pids(pid)));
                """, monitor))
            {
                waiting.Parameters.AddWithValue("application", application);
                waiting.Parameters.AddWithValue("blocker", admission.ProcessID);
                while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
                    await Task.Delay(10, deadline.Token);
            }
            Assert.False(deletion.IsCompleted);
            var background = Guid.NewGuid();
            await SeedScheduledBackgroundAsync(admission, transaction, cron, run, background, "queued", false, false);
            await transaction.CommitAsync(deadline.Token);
            Assert.Equal(CronMutationStatus.Active, await deletion);
            await using var retained = new NpgsqlCommand("SELECT count(*) FROM exec_jobs WHERE id=@id", monitor);
            retained.Parameters.AddWithValue("id", background);
            Assert.Equal(1L, await retained.ExecuteScalarAsync(deadline.Token));
        }
        finally
        {
            await deadline.CancelAsync();
            if (deletion is not null)
            {
                try { await deletion; }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }
}
