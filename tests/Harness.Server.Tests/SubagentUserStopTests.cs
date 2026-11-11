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

    // A member the user stopped stays stopped: its running subagents end with it, and their reports wake nobody.
    [PostgreSqlFact]
    public async Task AStoppedMemberIsNotWokenByTheSubagentsThatEndWithIt()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var lead = await f.Create("Lead part");
            var leadClaim = Below(f.Parent, lead, delegates: true);
            await f.Running(lead);
            var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, leadClaim,
                await f.Tool(leadClaim), "Leaf part", "Check one file.", f.Token);
            var leaf = new Child(started.RunId, started.ConversationId, started.Handle);
            await f.Running(leaf);

            await using (var connection = await f.Open())
            await using (var transaction = await connection.BeginTransactionAsync(f.Token))
            {
                Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(
                    connection, transaction, f.Parent.OwnerUserId, lead.Id, f.Token, suppressAutonomousWakes: true));
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, lead.Id, f.Token);
                await transaction.CommitAsync(f.Token);
            }
            await f.Store.SettleAsync(f.Parent.OwnerUserId, lead.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            // The leaf ends with the member above it.
            Assert.Equal("cancelled", (await RunAndReason(f, leaf.Id)).Status);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, leaf.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);

            // Whatever the leaf reported, nothing may start or steer the stopped member, now or once it is due.
            Assert.Equal(0L, await f.AutonomousWakes(lead.Conversation));
            Assert.Null(await f.Activate(lead.Conversation));
            Assert.Equal("cancelled", (await RunAndReason(f, lead.Id)).Status);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM runs WHERE conversation_id=@c", ("c", lead.Conversation)));
            // The root is told once, by the stopped member's own report.
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r", ("r", lead.Id)))!;
            Assert.Contains("Status: cancelled\nError: Stopped by the user.", report, StringComparison.Ordinal);
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
        });
    }
}
