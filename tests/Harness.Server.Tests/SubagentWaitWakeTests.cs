using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task SuccessfulWaitDefersReportToNextTurnInsteadOfSteeringTerminalParent()
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var child = await f.Create();
            var waitTool = await CreateWaitTool(f);
            await f.Store.WaitAsync(f.Parent, waitTool, new(SubagentTools.Wait), f.Token);
            await f.Finish(child, "succeeded", "Verified child outcome.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            using var signal = new ConversationWakeSignal();
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"), signal);
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!;
            Assert.Null(await wakes.ReserveSteeringAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token));
            Assert.Null(await wakes.TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow, f.Token));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            var queued = Assert.IsType<ConversationWakeQueuedRun>(await wakes.TryQueueDueRunAsync(
                f.Parent.OwnerUserId, f.Parent.ConversationId, f.Parent.ProviderType, null, DateTime.UtcNow, f.Token));
            Assert.NotEqual(f.Parent.Id, queued.RunId);
            Assert.Equal(queued.RunId, await f.Scalar("SELECT delivered_run_id FROM conversation_wakes WHERE id=@wake", ("wake", wake)));
        });
    }

    [PostgreSqlFact]
    public async Task PriorSteeringReservationPreventsWaitAndReportRemainsAvailable()
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Verified result must be processed.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            using var signal = new ConversationWakeSignal();
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"), signal);
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!;
            Assert.NotNull(await wakes.ReserveSteeringAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token));
            var waitTool = await CreateWaitTool(f);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.WaitAsync(f.Parent, waitTool, new(SubagentTools.Wait), f.Token));
            Assert.Contains("steered", error.Message, StringComparison.Ordinal);
            Assert.Equal("running", await f.Scalar("SELECT status FROM tool_executions WHERE id=@tool", ("tool", waitTool)));
            Assert.Equal(true, await f.Scalar("SELECT delivered_at IS NULL FROM conversation_wakes WHERE id=@wake", ("wake", wake)));
            await wakes.MarkSteeredAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token);
            Assert.Contains("Verified result must be processed.", (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@run AND role='user'"))!);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.WaitAsync(f.Parent, waitTool, new(SubagentTools.Wait), f.Token));
        });
    }

    [PostgreSqlFact]
    public async Task SteeringWaiterRechecksWaitReceiptAfterAcquiringParentLock()
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Completed while parent stops.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var waitTool = await CreateWaitTool(f);
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", child.Id)))!;
            var application = "subagent-wait-gate-" + Guid.NewGuid().ToString("N");
            var cs = new NpgsqlConnectionStringBuilder(f.ConnectionString) { ApplicationName = application }.ConnectionString;
            using var signal = new ConversationWakeSignal();
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(cs, "unused", "unused"), signal);
            await using var blocker = await f.Open();
            await using var transaction = await blocker.BeginTransactionAsync(f.Token);
            await using (var take = new NpgsqlCommand("SELECT id FROM runs WHERE id=@run FOR UPDATE", blocker, transaction))
            {
                take.Parameters.AddWithValue("run", f.Parent.Id);
                await take.ExecuteScalarAsync(f.Token);
            }
            var reservation = wakes.ReserveSteeringAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token);
            var committed = false;
            try
            {
                await using var watcher = await f.Open();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                        WHERE application_name=@application AND wait_event_type='Lock');
                    """, watcher);
                waiting.Parameters.AddWithValue("application", application);
                while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
                    await Task.Delay(10, deadline.Token);
                // Equivalent durable commit to WaitAsync while owning its run lock.
                await using var finish = new NpgsqlCommand("""
                    UPDATE tool_executions SET status='succeeded',exit_code=0,completed_at=clock_timestamp(),
                        provider_result_content='{"status":"waiting"}' WHERE id=@tool;
                    INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode)
                        SELECT conversation_id,owner_user_id,run_id,id,'any' FROM tool_executions WHERE id=@tool;
                    """, blocker, transaction);
                finish.Parameters.AddWithValue("tool", waitTool);
                await finish.ExecuteNonQueryAsync(f.Token);
                await transaction.CommitAsync(f.Token);
                committed = true;
                Assert.Null(await reservation);
            }
            finally
            {
                if (!committed) await transaction.RollbackAsync(CancellationToken.None);
                await reservation;
            }
        });
    }

    private static Task AddParentUserMessage(Fixture f) => f.Execute("""
        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
        VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Delegate bounded work.');
        """);

    private static async Task<Guid> CreateWaitTool(Fixture f)
    {
        var tool = await f.Tool(f.Parent);
        await f.Execute("""
            UPDATE tool_executions SET command='team',provider_tool_name='team',
                provider_turn_id=gen_random_uuid(),provider_arguments_json='{"action":"wait"}' WHERE id=@tool;
            """, ("tool", tool));
        return tool;
    }
}
