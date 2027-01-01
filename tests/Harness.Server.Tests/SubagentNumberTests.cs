using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The user's number of subagents (docs/execution.md#the-number-of-subagents): what counts, what a create or a send beyond it
// is told, and that lowering it stops nobody.
public sealed partial class SubagentStoreTests
{
    private static Task SetNumber(Fixture f, int? number) =>
        f.Execute("UPDATE conversations SET subagent_number=NULLIF(@number,-2)::smallint WHERE id=@conversation", ("number", number ?? -2));

    private static async Task<string> RefusedCreate(Fixture f, RunWorker.RunClaim? parent = null)
    {
        var before = await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await SubagentTestSupport.CreateAsync(f.Store, f.ConnectionString,
            parent ?? f.Parent, await f.Tool(parent ?? f.Parent), $"Part {Guid.NewGuid():N}", "Do it.", f.Token));
        Assert.Equal(before, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
        // An isolated create asks first, before its worktree is copied.
        Assert.Equal(refused.Message, (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.CheckRoomAsync(parent ?? f.Parent, f.Token))).Message);
        return refused.Message;
    }

    private static JsonElement Receipt(string content)
    {
        using var document = JsonDocument.Parse(content);
        return document.RootElement.Clone();
    }

    [PostgreSqlFact]
    public Task TheUsersNumberHoldsForCreatesAndForFinishedSubagentsThatWouldGoOn() => WithStore(async f =>
    {
        await SetNumber(f, 2);
        await f.Store.CheckRoomAsync(f.Parent, f.Token);
        var alpha = await f.Create("Alpha part");
        var (betaConversation, beta) = await f.CreateQueued("Beta part");
        Assert.Equal($"The user wants at most 2 subagents at work at the same time, and 2 are at work: {alpha.Handle}, {beta}. Nothing was created. " +
            "Do this part yourself, or give it to one of them with subagent send when it has finished.", await RefusedCreate(f));

        // One has finished: its place is free, for a new subagent or for its own next part.
        await f.Complete(alpha, "Done.");
        var gamma = await f.Create("Gamma part");
        var sent = Receipt(await f.Send(f.Parent, $"{alpha.Handle},{beta}", "One more thing."));
        Assert.Equal(beta, Assert.Single(sent.GetProperty("sent").EnumerateArray()).GetString());
        Assert.Equal("it has finished, and the user wants at most 2 at work at the same time: send again when one of the others has finished",
            sent.GetProperty("not_sent").GetProperty(alpha.Handle).GetString());
        // A message that starts nothing needs no place.
        Assert.False(Receipt(await f.Send(f.Parent, alpha.Handle, "For later.", wake: false)).TryGetProperty("not_sent", out _));

        // Lowering the number stops nobody, and what they were given still starts.
        await SetNumber(f, 1);
        Assert.Contains($"at most one subagent at work at a time, and 2 are at work: {beta}, {gamma.Handle}.", await RefusedCreate(f), StringComparison.Ordinal);
        Assert.Equal("queued", await f.State(beta));
        var started = await f.Activate(betaConversation);
        Assert.NotNull(started);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE cancellation_reason IS NOT NULL"));

        await f.Complete(gamma, "Done.");
        Assert.Contains($"at a time, and {beta} is at work.", await RefusedCreate(f), StringComparison.Ordinal);
        await f.Complete(started!, "Done.");
        Assert.False(Receipt(await f.Send(f.Parent, alpha.Handle, "Now this.")).TryGetProperty("not_sent", out _));
        Assert.Contains($"and {alpha.Handle} is at work.", await RefusedCreate(f), StringComparison.Ordinal);
    });

    [PostgreSqlFact]
    public Task WithNoSubagentsWantedNoneStartsAndThoseAtWorkGoOn() => WithStore(async f =>
    {
        var working = await f.Create("Working part");
        var finished = await f.Create("Finished part");
        await f.Complete(finished, "Done.");
        await SetNumber(f, 0);
        Assert.Equal("The user wants no subagents in this conversation, so nothing was created. Do the work yourself.", await RefusedCreate(f));
        var sent = Receipt(await f.Send(f.Parent, $"{working.Handle},{finished.Handle}", "Go on."));
        Assert.Equal(working.Handle, Assert.Single(sent.GetProperty("sent").EnumerateArray()).GetString());
        Assert.Equal("the user wants no subagents in this conversation: do the work yourself",
            sent.GetProperty("not_sent").GetProperty(finished.Handle).GetString());
        // A reply on the board does not wake its finished author either; it is read when that one works again.
        var author = f.Parent with { Id = finished.Id, ConversationId = finished.Conversation, ParentConversationId = f.Parent.ConversationId };
        await f.Execute("""
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,number,body)
            VALUES(gen_random_uuid(),@owner,@conversation,@author,'post',1,'A finding.')
            """, ("author", author.ConversationId));
        await Board(f, f.Parent, "Thanks.", 1, wake: true);
        Assert.Equal(false, await f.Scalar("SELECT d.wake FROM team_message_deliveries d JOIN team_messages m ON m.id=d.message_id WHERE m.body='Thanks.'"));
        // Its report still arrives.
        await f.Complete(working, "All done.");
        Assert.Equal(1L, await f.WakeCount(working.Id));
    });

    // The user limits what works at once, so a subagent of a subagent takes a place like any other.
    [PostgreSqlFact]
    public Task SubagentsAtEveryDepthCount() => WithSettings("max_depth=2", async f =>
    {
        async Task<bool> Delegates(string handle) => (bool)(await f.Scalar("SELECT delegates FROM team_members WHERE handle=@h", ("h", handle)))!;
        // With one at most a subagent has no room for its own: it is not told that it may create any.
        await SetNumber(f, 1);
        var only = await f.Create("Only part");
        Assert.False(await Delegates(only.Handle));
        await f.Complete(only, "Done.");
        await SetNumber(f, null);

        var alpha = await f.Create("Alpha part");
        Assert.True(await Delegates(alpha.Handle));
        var alphaClaim = Below(f.Parent, alpha, delegates: true);
        await f.Running(alpha);
        await SetNumber(f, 2);
        var leaf = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, alphaClaim, await f.Tool(alphaClaim),
            "Leaf part", "Check one file.", f.Token);
        Assert.Contains($"2 are at work: {alpha.Handle}, {leaf.Handle}.", await RefusedCreate(f), StringComparison.Ordinal);
        Assert.Contains($"2 are at work: {alpha.Handle}, {leaf.Handle}.", await RefusedCreate(f, alphaClaim), StringComparison.Ordinal);
    });

    // Once the work above it was revoked nothing wakes a subagent that waited for a reply or was about to get a message: it takes no place until it is
    // given work again.
    [PostgreSqlFact]
    public Task SubagentsThatARevocationLeftWaitingTakeNoPlace() => WithStore(async f =>
    {
        var asking = await f.Create("Asking part");
        var member = await f.Running(asking);
        await f.Send(member, "parent", "Which one?");
        await f.Wait(member);
        await f.Complete(asking, "Waiting.");
        Assert.Equal("waiting", await f.State(asking.Handle));
        var finished = await f.Create("Finished part");
        await f.Complete(finished, "Done.");
        await SetNumber(f, 2);
        await f.Send(f.Parent, finished.Handle, "One more thing.");
        Assert.Contains($"2 are at work: {asking.Handle}, {finished.Handle}.", await RefusedCreate(f), StringComparison.Ordinal);

        await using (var connection = await f.Open())
        await using (var transaction = await connection.BeginTransactionAsync(f.Token))
        {
            Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.Id,
                f.Token, suppressAutonomousWakes: true));
            await transaction.CommitAsync(f.Token);
        }
        await f.Store.ReconcileAsync(f.Token);
        await f.NextParentRun();
        await f.Store.CheckRoomAsync(f.Parent, f.Token);

        await SetNumber(f, 1);
        Assert.False(Receipt(await f.Send(f.Parent, asking.Handle, "The first one.")).TryGetProperty("not_sent", out _));
        Assert.Contains($"and {asking.Handle} is at work.", await RefusedCreate(f), StringComparison.Ordinal);
        Assert.True(Receipt(await f.Send(f.Parent, finished.Handle, "Go on.")).GetProperty("not_sent").TryGetProperty(finished.Handle, out _));
    });

    [PostgreSqlFact]
    public Task TheConversationsNumberWinsOverItsAgents() => WithStore(async f =>
    {
        async Task<int> Number()
        {
            await using var connection = await f.Open();
            return await SubagentNumber.ReadAsync(connection, null, f.Parent.ConversationId, f.Token);
        }
        Assert.Equal(SubagentNumber.Automatic, await Number());
        await f.Execute("UPDATE agents SET subagent_number=3 WHERE id=@agent");
        Assert.Equal(3, await Number());
        await SetNumber(f, 0);
        Assert.Equal(0, await Number());
        await SetNumber(f, SubagentNumber.Automatic);
        Assert.Equal(SubagentNumber.Automatic, await Number());
        await SetNumber(f, null);
        Assert.Equal(3, await Number());

        // A subagent has none of its own: the main conversation's counts for the whole team.
        var child = await f.Create();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var refused = await SubagentNumber.SaveAsync(child.Conversation, new(2), f.Configuration, new CurrentIdentity(new CurrentUser(f.Parent.OwnerUserId, "Owner")), broadcaster, f.Token);
        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(refused).StatusCode);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner AND subagent_number IS NOT NULL"));
    });

    [PostgreSqlFact]
    public Task TheReminderAndTheReportsSayTheNumberAsItIsNow() => WithWorktrees(async (f, _) =>
    {
        const int first = CodingLeadReminder.FirstAfter;
        var reminder = new CodingLeadReminder(f.ConnectionString, f.Parent, 0);
        await SetNumber(f, 3);
        Assert.Equal(CodingLead.Reminder(first, 3), await reminder.ReadAsync([], first, f.Token));
        await SetNumber(f, 0);
        Assert.Null(await reminder.ReadAsync([], first, f.Token));

        await SetNumber(f, null);
        var child = await f.Create();
        await f.Complete(child, "Audited.");
        await SetNumber(f, 0);
        await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
        var next = (await f.Activate(f.Parent.ConversationId))!;
        var input = (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", next.Id)))!;
        Assert.EndsWith("then do the rest yourself: the user wants no subagents here. Finish only when the whole task is done and checked.", input,
            StringComparison.Ordinal);
        Assert.DoesNotContain(CodingLead.ReportRule, input, StringComparison.Ordinal);
    });

    [Fact]
    public void EveryTextOfTheLeadKeepsToTheNumber()
    {
        foreach (var number in new[] { 1, 2, 32 })
            foreach (var text in new[] { CodingLead.Role(true, number), CodingLead.Role(false, number), CodingLead.TurnRule(number), CodingLead.Reminder(25, number) })
            {
                Assert.DoesNotContain("all at once", text, StringComparison.Ordinal);
                Assert.DoesNotContain("all independent parts", text, StringComparison.Ordinal);
                Assert.Contains(number == 1 ? "at a time" : $"at most {number} at work at the same time", text, StringComparison.Ordinal);
            }
        var coding = new CodingOverlayContext("P", "main", Guid.NewGuid(), false, Lead: true, Ledger: true);
        var alone = CodingOverlay.EffectiveSystemPrompt("Agent.", false, coding, subagents: 0);
        Assert.Contains("\nThe user wants no subagents here: do all the work yourself.\n", alone, StringComparison.Ordinal);
        Assert.DoesNotContain("lead", alone, StringComparison.Ordinal);
        // Without a number the prompts are the ones of before.
        Assert.Equal("Agent.", CodingOverlay.EffectiveSystemPrompt("Agent.", false, null));
        Assert.Equal("Agent.\n\nThe user wants at most 4 subagents at work at the same time.", CodingOverlay.EffectiveSystemPrompt("Agent.", false, null, subagents: 4));
        Assert.Contains("create a subagent for each, all independent parts at once, naming its part. Parts that edit files",
            CodingOverlay.EffectiveSystemPrompt("Agent.", false, coding), StringComparison.Ordinal);
    }
}
