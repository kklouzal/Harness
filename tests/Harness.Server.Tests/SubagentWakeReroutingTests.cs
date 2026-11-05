using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task LateCancelledJobDrainRetargetsOnlyUnreservedChildNotice()
    {
        await VerifyLateCancelledJobRoute(reserved: false);
        await VerifyLateCancelledJobRoute(reserved: true);
    }

    [PostgreSqlFact]
    public async Task TerminalReportRoutesPendingJobNoticesAndPreservesReservedDelivery()
    {
        await VerifyLateCancelledJobRoute(reserved: false, reconcile: true);
        await VerifyLateCancelledJobRoute(reserved: true, reconcile: true);
    }

    private static async Task VerifyLateCancelledJobRoute(bool reserved, bool reconcile = false)
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var child = await f.Create();
            var job = Guid.NewGuid();
            await f.Execute("""
                UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child;
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,exit_code,requested_at,started_at,completed_at)
                VALUES(@job,@owner,@agent,@child_conversation,@child,1,1,'detached-job','command','succeeded',0,
                    clock_timestamp(),clock_timestamp(),clock_timestamp());
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,
                    command,steer_on_complete,status,started_at,completed_at,error)
                VALUES(@job,@owner,@agent,@child_conversation,@child,@job,'command',true,'cancelled',
                    clock_timestamp(),clock_timestamp(),'Cancellation requested');
                """, ("child", child.Id), ("child_conversation", child.Conversation), ("job", job));
            using var signal = new ConversationWakeSignal();
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"), signal);
            async Task Enqueue(long stdout)
            {
                await using var connection = await f.Open();
                await using var transaction = await connection.BeginTransactionAsync(f.Token);
                await wakes.EnqueueExecCompletionAsync(connection, transaction, job, f.Parent.OwnerUserId,
                    child.Conversation, "command", "cancelled", DateTime.UtcNow.AddMinutes(-1), null,
                    "Cancellation requested", stdout, 0, f.Token);
                await transaction.CommitAsync(f.Token);
            }
            await Enqueue(0);
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@job", ("job", job)))!;
            Assert.Equal(child.Conversation, await f.Scalar("SELECT conversation_id FROM conversation_wakes WHERE id=@wake", ("wake", wake)));
            if (reserved) Assert.NotNull(await wakes.ReserveSteeringAsync(f.Parent.OwnerUserId, wake, child.Id, f.Token));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
            // The process worker can finish draining after CancelAsync has already
            // created the notification and the child run has returned its report.
            if (reconcile)
            {
                await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
                await f.Store.ReconcileAsync(f.Token);
                var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child.Id)))!;
                if (reserved) Assert.Contains(job.ToString(), report, StringComparison.Ordinal);
                else
                {
                    // Simulate an enqueue using a pre-terminal snapshot, committed
                    // after report publication. Already-reported tasks must reconcile.
                    await f.Execute("""
                        UPDATE conversation_wakes SET conversation_id=@child_conversation,
                            execution_scope_id=(SELECT execution_scope_id FROM runs WHERE id=@child)
                        WHERE id=@wake;
                        """, ("child_conversation", child.Conversation), ("child", child.Id), ("wake", wake));
                    await f.Store.ReconcileAsync(f.Token);
                }
            }
            else await Enqueue(99);
            Assert.Equal(reserved ? child.Conversation : f.Parent.ConversationId,
                await f.Scalar("SELECT conversation_id FROM conversation_wakes WHERE id=@wake", ("wake", wake)));
            Assert.Equal(true, await f.Scalar("""
                SELECT wake.execution_scope_id=target.execution_scope_id
                FROM conversation_wakes wake JOIN runs target ON target.id=@target WHERE wake.id=@wake;
                """, ("wake", wake), ("target", reserved ? child.Id : f.Parent.Id)));
            var content = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE id=@wake", ("wake", wake)))!;
            Assert.Contains(reserved || reconcile ? "stdout 0 bytes" : "stdout 99 bytes", content, StringComparison.Ordinal);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE source_id=@job", ("job", job)));
        });
    }
}
