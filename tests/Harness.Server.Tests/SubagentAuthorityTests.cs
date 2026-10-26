using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task NewChildWorkRejectsCommittedParentRevocationBeforeReconciliation()
    {
        foreach (var change in new[]
        {
            "UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run",
            "UPDATE runs SET status='failed',completed_at=clock_timestamp() WHERE id=@run",
            "UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run)",
            "UPDATE subagent_tasks SET created_at=clock_timestamp()-interval '61 minutes' WHERE id=@child"
        })
        {
            await WithStore(async f =>
            {
                var child = await f.Create();
                await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
                var claim = f.Parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = f.Parent.ConversationId };
                var tool = await f.Tool(claim);
                await f.Execute("UPDATE tool_executions SET status='pending',started_at=NULL WHERE id=@tool", ("tool", tool));
                await RunWorker.EnsureClaimExecutionEligibleAsync(f.ConnectionString, claim.OwnerUserId, claim.Id, f.Token);

                await f.Execute(change, ("child", child.Id));
                // The child row remains running: neither check depends on the reconciliation timer.
                Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", child.Id)));
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    RunWorker.EnsureClaimExecutionEligibleAsync(f.ConnectionString, claim.OwnerUserId, claim.Id, f.Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RunWorker.PersistToolStartedAsync(f.ConnectionString, claim, tool, f.Token));
                Assert.Equal("pending", await f.Scalar("SELECT status FROM tool_executions WHERE id=@tool", ("tool", tool)));
            });
        }
    }

    [PostgreSqlFact]
    public async Task SuccessfulWaitingParentDoesNotRevokeItsUnfinishedChild()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
            var claim = f.Parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = f.Parent.ConversationId };
            var tool = await f.Tool(claim);
            await f.Execute("UPDATE tool_executions SET status='pending',started_at=NULL WHERE id=@tool", ("tool", tool));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");

            await RunWorker.EnsureClaimExecutionEligibleAsync(f.ConnectionString, claim.OwnerUserId, claim.Id, f.Token);
            await RunWorker.PersistToolStartedAsync(f.ConnectionString, claim, tool, f.Token);
            Assert.Equal("running", await f.Scalar("SELECT status FROM tool_executions WHERE id=@tool", ("tool", tool)));
        });
    }
}
