using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The web's Stop subagent (POST /api/runs/{id}/cancel on a member's run): the parent is told the user stopped it.
public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task AMemberTheUserStoppedReportsItToTheParentAndCanBeContinued()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            await using (var connection = await f.Open())
            await using (var transaction = await connection.BeginTransactionAsync(f.Token))
            {
                Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(
                    connection, transaction, f.Parent.OwnerUserId, child.Id, f.Token, suppressAutonomousWakes: true));
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, child.Id, f.Token);
                // A run that is no activation (the parent's own) is left alone.
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.Id, f.Token);
                await transaction.CommitAsync(f.Token);
            }
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);

            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r", ("r", child.Id)))!;
            Assert.StartsWith($"[Harness subagent result]\nSubagent: {child.Handle}\nStatus: cancelled\nError: Stopped by the user.\n", report);
            // Unlike a cancellation by the parent, which reports nothing, this one wakes the parent.
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
            Assert.Equal("cancelled", await f.State(child.Handle));

            // The member keeps its context: the parent can continue it.
            await f.NextParentRun();
            using (var sent = JsonDocument.Parse(await f.Send(f.Parent, child.Handle, "The user stopped you; continue with the smaller scope.")))
                Assert.Equal(child.Handle, Assert.Single(sent.RootElement.GetProperty("sent").EnumerateArray()).GetString());
            Assert.NotNull(await f.Activate(child.Conversation));
        });
    }

    [PostgreSqlFact]
    public async Task AUserStopDoesNotReplaceTheParentsOwnCancellationReason()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            await f.Execute("UPDATE subagent_tasks SET cancellation_reason=@reason WHERE id=@child",
                ("reason", SubagentStore.ParentCancelledReason), ("child", child.Id));
            await using (var connection = await f.Open())
            await using (var transaction = await connection.BeginTransactionAsync(f.Token))
            {
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, child.Id, f.Token);
                await transaction.CommitAsync(f.Token);
            }
            Assert.Equal(SubagentStore.ParentCancelledReason, await f.Scalar("SELECT cancellation_reason FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
        });
    }
}
