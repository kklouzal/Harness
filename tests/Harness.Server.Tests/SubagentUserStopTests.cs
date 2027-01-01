using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A person's Stop (ConversationStop): it ends one conversation's work, its subagents go on, and what they report waits for that
// conversation's next turn. The web's Stop is POST /api/runs/{id}/cancel, on a main agent's or a subagent's run.
public sealed partial class SubagentStoreTests
{
    private static async Task<T> InTransaction<T>(Fixture f, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> act)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        var result = await act(connection, transaction);
        await transaction.CommitAsync(f.Token);
        return result;
    }

    private static Task<RunCancellationMutation?> Stop(Fixture f, Guid run) => InTransaction(f, (connection, transaction) =>
        ConversationStop.StopRunAsync(connection, transaction, f.Parent.OwnerUserId, run, f.Token));

    private static Task<bool> StopIdle(Fixture f, Guid conversation, bool subagent) => InTransaction(f, async (connection, transaction) =>
    {
        if (subagent) await SubagentStore.LockTeamOfAsync(connection, transaction, f.Parent.OwnerUserId, conversation, f.Token);
        await ConversationStop.StopIdleAsync(connection, transaction, f.Parent.OwnerUserId, conversation, subagent, f.Token);
        return true;
    });

    private static async Task<bool> Live(Fixture f, Child child) => (bool)(await f.Scalar("SELECT harness_activation_live(@r)", ("r", child.Id)))!;

    private static async Task<string> Report(Fixture f, Child child) =>
        (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r", ("r", child.Id)))!;

    // What the parent's running turn takes at its next step.
    private static async Task<string?> Boundary(Fixture f, RunWorker.RunClaim? claim = null) =>
        (await Wakes(f).TryDeliverAtProviderBoundaryAsync(claim ?? f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token))?.Content;

    // A lead and its leaf, both running (max_depth=2).
    private static async Task<(Child Lead, RunWorker.RunClaim LeadClaim, Child Leaf)> WorkingLevels(Fixture f)
    {
        var lead = await f.Create("Lead part");
        var leadClaim = Below(f.Parent, lead, delegates: true);
        await f.Running(lead);
        var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, leadClaim,
            await f.Tool(leadClaim), "Leaf part", "Check one file.", f.Token);
        var leaf = new Child(started.RunId, started.ConversationId, started.Handle);
        await f.Running(leaf);
        return (lead, leadClaim, leaf);
    }

    [PostgreSqlFact]
    public async Task AStoppedMainAgentLeavesItsSubagentsWorkingAndReadsTheirReportsInItsNextTurn()
    {
        await WithSettings("max_depth=2", async f =>
        {
            await AddParentUserMessage(f);
            var (lead, leadClaim, leaf) = await WorkingLevels(f);
            var other = await f.Create("Other part");
            await f.Running(other);
            await f.Wait(f.Parent, all: true);
            Assert.NotNull(await Stop(f, f.Parent.Id));
            // A second Stop finds nothing to end, and one of the idle conversation changes nothing below it either.
            Assert.Null(await Stop(f, f.Parent.Id));
            await StopIdle(f, f.Parent.ConversationId, subagent: false);
            await f.Store.ReconcileAsync(f.Token);
            foreach (var child in new[] { lead, leaf, other })
            {
                Assert.True(await Live(f, child));
                Assert.Equal(("running", null), await RunAndReason(f, child.Id));
            }

            // The nested report reaches the subagent that asked for it as always.
            await f.Complete(leaf, "Leaf checked.");
            Assert.Contains("Leaf checked.", await Boundary(f, leadClaim), StringComparison.Ordinal);
            // The main agent's own reports wait, the wait it ended with included, and a scheduled job's result notice is no turn.
            await f.Complete(lead, "Lead checked.");
            Assert.Equal(1L, await f.WakeCount(lead.Id));
            var notice = ("notice", (object)CronDelivery.NoticeRequestId(Guid.NewGuid()));
            await f.Execute("""
                INSERT INTO runs(id,owner_user_id,conversation_id,request_id,status,execution_scope_id)
                    SELECT gen_random_uuid(),@owner,@conversation,@notice,'queued',id FROM execution_scopes WHERE conversation_id=@conversation;
                UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE request_id=@notice;
                """, notice);
            Assert.Null(await NextWakeTurn(f));

            // Someone writes to it: that turn takes the report once, and later ones reach it as before the Stop.
            await f.NextParentRun();
            await AddParentUserMessage(f);
            var next = await Boundary(f);
            Assert.Equal(1, next!.Split("Lead checked.").Length - 1);
            Assert.Null(await Boundary(f));
            Assert.Equal("finished", await f.State(lead.Handle));
            await EndParentRun(f);
            Assert.Null(await NextWakeTurn(f));
            await f.Complete(other, "Other checked.");
            Assert.NotNull(await NextWakeTurn(f));
            Assert.Contains("Other checked.", await Input(f), StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task AReportWrittenInTheSameMomentAsTheStopWaitsWhicheverCommitsFirst()
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var (before, during) = (await f.Create("Before part"), await f.Create("During part"));
            await f.Complete(before, "Ready before the Stop.");
            // The stopped run had it reserved for a follow-up that it never took.
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", before.Id)))!;
            Assert.NotNull(await Wakes(f).ReserveSteeringAsync(f.Parent.OwnerUserId, wake, f.Parent.Id, f.Token));
            await f.Finish(during, "succeeded", "Ready during the Stop.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, during.Id, f.Token);
            var reporting = Task.CompletedTask;
            await InTransaction(f, async (connection, transaction) =>
            {
                var stopped = await ConversationStop.StopRunAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.Id, f.Token);
                reporting = f.Store.ReconcileAsync(f.Token);
                await Task.WhenAny(reporting, Task.Delay(200, f.Token));
                return stopped;
            });
            await reporting;
            Assert.Equal((1L, 1L), (await f.WakeCount(before.Id), await f.WakeCount(during.Id)));
            Assert.Null(await NextWakeTurn(f));

            await f.NextParentRun();
            await AddParentUserMessage(f);
            var next = await Boundary(f);
            Assert.Contains("Ready before the Stop.", next, StringComparison.Ordinal);
            Assert.Contains("Ready during the Stop.", next, StringComparison.Ordinal);
            await EndParentRun(f);
            Assert.Null(await NextWakeTurn(f));
        });
    }

    // What was held goes to the next turn, whoever starts it; what comes during that turn joins it by the usual rules.
    [PostgreSqlFact]
    public async Task ReportsThatComeInAroundTheNextMessageAreEachReadOnce()
    {
        await WithStore(async f =>
        {
            await AddParentUserMessage(f);
            var (held, late) = (await f.Create("Held part"), await f.Create("Late part"));
            await f.Running(late);
            await Stop(f, f.Parent.Id);
            await f.Complete(held, LongReport(100_000));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@child", ("child", held.Id)))!;
            Assert.Contains("[Harness event part 1 of 3]", (await Part(f, wake, 40_000))!.Content, StringComparison.Ordinal);
            await f.Complete(late, "Late, but in time.");
            Assert.Contains("Late, but in time.", (await Wakes(f).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token,
                room: WakeRoom.None))!.Content, StringComparison.Ordinal);

            // A Stop between two parts holds the rest too: the next turn goes on where that one ended.
            await Stop(f, f.Parent.Id);
            Assert.Null(await NextWakeTurn(f));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            Assert.Contains("[Harness event part 2 of 3]", (await Part(f, wake, 40_000))!.Content, StringComparison.Ordinal);
            await EndParentRun(f);
            Assert.NotNull(await NextWakeTurn(f));
            Assert.Contains("[Harness event part 3 of 3]", (await Part(f, wake, 40_000))!.Content, StringComparison.Ordinal);
            await EndParentRun(f);
            Assert.Null(await NextWakeTurn(f));
        });
    }

    // Whatever else revokes a conversation's work raises the epoch alone: that ends the team, after a Stop as before one.
    [PostgreSqlFact]
    public async Task OnlyAStopLeavesTheSubagentsWorking()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, _, leaf) = await WorkingLevels(f);
            // A message that interrupts a run stops nobody else and holds nothing.
            await InTransaction(f, (connection, transaction) => RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                f.Parent.OwnerUserId, f.Parent.Id, f.Token, teamGoesOn: true));
            Assert.True(await Live(f, lead));
            Assert.Equal(DBNull.Value, await f.Scalar("SELECT max(stopped_at) FROM execution_scopes WHERE conversation_id=@conversation"));
            await f.NextParentRun();
            await Stop(f, f.Parent.Id);
            Assert.True(await Live(f, leaf));

            await f.Execute("UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@conversation");
            Assert.False(await Live(f, lead));
            Assert.False(await Live(f, leaf));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", (await RunAndReason(f, leaf.Id)).Status);
            Assert.Equal("cancelled", (await RunAndReason(f, lead.Id)).Status);
        });
    }

    [PostgreSqlFact]
    public async Task AMemberTheUserStoppedReportsItToTheParentAndCanBeContinued()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            Assert.NotNull(await Stop(f, child.Id));
            // A run that is no activation (the parent's own) is left alone.
            await InTransaction(f, async (connection, transaction) =>
            {
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.Id, f.Token);
                return true;
            });
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);

            Assert.StartsWith($"[Harness subagent result]\nSubagent: {child.Handle}\nStatus: cancelled\nError: Stopped by the user.\n",
                await Report(f, child), StringComparison.Ordinal);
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
            await InTransaction(f, async (connection, transaction) =>
            {
                await SubagentStore.MarkUserStoppedAsync(connection, transaction, f.Parent.OwnerUserId, child.Id, f.Token);
                return true;
            });
            Assert.Equal(SubagentStore.ParentCancelledReason, await f.Scalar("SELECT cancellation_reason FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
        });
    }

    // A subagent the user stopped stays stopped while its own go on: their reports wait until its parent writes to it.
    [PostgreSqlFact]
    public async Task AStoppedSubagentIsQuietUntilItsParentWritesAndItsOwnSubagentsGoOn()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leadClaim, leaf) = await WorkingLevels(f);
            var peer = await f.Create("Peer part");
            var peerClaim = await f.Running(peer);
            await Stop(f, lead.Id);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, lead.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(("running", null), await RunAndReason(f, leaf.Id));
            // Its parent is told once, with what is still at work below it, and has nothing left to wait for there.
            Assert.Contains($"Status: cancelled\nError: Stopped by the user.\nIts own subagents are still working: {leaf.Handle}.", await Report(f, lead),
                StringComparison.Ordinal);
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
            Assert.False((bool)(await f.Scalar($"SELECT {SubagentStore.OutstandingSql("m")} FROM team_members m WHERE m.conversation_id=@c", ("c", lead.Conversation)))!);
            Assert.Equal("cancelled", await f.State(lead.Handle));

            // Neither its own subagent's report nor a sibling's message starts it; the sibling is told that it is held.
            await f.Complete(leaf, "Leaf checked.");
            using (var sent = JsonDocument.Parse(await f.Send(peerClaim, lead.Handle, "The names changed.")))
                Assert.Equal(lead.Handle, Assert.Single(sent.RootElement.GetProperty("held").EnumerateArray()).GetString());
            Assert.Equal(1L, await f.WakeCount(leaf.Id));
            Assert.Equal(0L, await f.AutonomousWakes(lead.Conversation));
            Assert.Null(await f.Activate(lead.Conversation));
            Assert.False((bool)(await f.Scalar($"SELECT {SubagentStore.OutstandingSql("m")} FROM team_members m WHERE m.conversation_id=@c", ("c", lead.Conversation)))!);

            // What it holds takes no place among the subagents at work: the peer works, so there is room for one more.
            await SetNumber(f, 2);
            await f.Store.CheckRoomAsync(f.Parent, f.Token);
            await SetNumber(f, null);

            // The parent's message starts it, and that turn has all of it, once.
            await f.Send(f.Parent, lead.Handle, "Go on with the smaller scope.");
            var again = (await f.Activate(lead.Conversation))!;
            await f.Running(again);
            var read = (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", again.Id)))!
                + await Boundary(f, leadClaim with { Id = again.Id });
            foreach (var part in new[] { "Go on with the smaller scope.", "Leaf checked.", "The names changed." })
                Assert.Equal(1, read.Split(part).Length - 1);
            Assert.Null(await Boundary(f, leadClaim with { Id = again.Id }));
            await f.Complete(again, "Everything checked.");
            Assert.Contains("Everything checked.", await Report(f, again), StringComparison.Ordinal);
        });
    }

    // Without a run there is still something to stop: a wait for its own subagents, or a task that has no place yet.
    [PostgreSqlFact]
    public async Task AWaitingOrQueuedSubagentTheUserStopsIsReportedOnce()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leaf) = await TwoLevels(f);
            var queued = await f.CreateQueued();
            await StopIdle(f, lead.Conversation, subagent: true);
            await StopIdle(f, queued.Conversation, subagent: true);
            await StopIdle(f, queued.Conversation, subagent: true);
            var never = new Child((Guid)(await f.Scalar("SELECT id FROM runs WHERE conversation_id=@c", ("c", queued.Conversation)))!, queued.Conversation, queued.Handle);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, never.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            foreach (var child in new[] { lead, never })
            {
                Assert.Contains("Status: cancelled\nError: Stopped by the user.\n", await Report(f, child), StringComparison.Ordinal);
                Assert.Equal(1L, await f.WakeCount(child.Id));
                Assert.Equal("cancelled", await f.State(child.Handle));
                Assert.Null(await f.Activate(child.Conversation));
            }
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_waits WHERE conversation_id=@c", ("c", lead.Conversation)));
            await f.Complete(leaf, "Leaf checked.");
            Assert.Null(await f.Activate(lead.Conversation));
            // Nothing holds the stopped subagent back from retiring; what it never read goes with it.
            await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [lead.Handle], f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("retired", await f.State(lead.Handle));
        });
    }

    [PostgreSqlFact]
    public async Task StopAllStopsEverySubagentBelowAtAnyDepth()
    {
        await WithSettings("max_depth=2", async f =>
        {
            await AddParentUserMessage(f);
            var (lead, leaf) = await TwoLevels(f);
            var idle = await f.Create("Finished part");
            await f.Complete(idle, "Done.");
            var stopped = await InTransaction(f, async (connection, transaction) =>
            {
                await SubagentStore.LockTeamOfAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token);
                await ConversationStop.StopRunAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.Id, f.Token);
                return await ConversationStop.StopBelowAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token);
            });
            Assert.Equal(new[] { lead.Conversation, leaf.Conversation }.Order(), stopped.Conversations.Order());
            Assert.Equal([leaf.Id], stopped.Runs);
            // The reports do not wait for each other, and none names a stopped subagent as still working.
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, leaf.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(("cancelled", SubagentStore.UserStoppedReason), await RunAndReason(f, leaf.Id));
            // Nobody is started by what the others report; the main agent reads it with the person's next message.
            Assert.Null(await f.Activate(lead.Conversation));
            Assert.Null(await NextWakeTurn(f));
            await f.NextParentRun();
            await AddParentUserMessage(f);
            var next = await Boundary(f);
            Assert.Equal(1, next!.Split($"Subagent: {lead.Handle}\nStatus: cancelled").Length - 1);
            Assert.DoesNotContain(leaf.Handle, next, StringComparison.Ordinal);
        });
    }
}
