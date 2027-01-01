using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Releases 2 and 3 of subagent teams: siblings,
// the board and its digests, budgets, nesting, recursive cancellation, the team cap, the root's Stop and the token budget.
public sealed partial class SubagentStoreTests
{
    // Tests that change the instance-wide settings run in a private schema, so parallel tests keep the defaults.
    private static async Task WithSettings(string assignments, Func<Fixture, Task> test)
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        await WithStore(async f =>
        {
            await f.Execute($"UPDATE subagent_settings SET {assignments}");
            await test(f);
        }, schema.ConnectionString);
    }

    private static RunWorker.RunClaim Below(RunWorker.RunClaim parent, Child child, bool delegates = false) =>
        parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = parent.ConversationId, MemberDelegates = delegates };

    private static async Task<string> Board(Fixture f, RunWorker.RunClaim caller, string? message = null, int? replyTo = null, bool? wake = null) =>
        await f.Store.BoardAsync(caller, await f.Tool(caller, "team"), new(SubagentTools.Board, Message: message, Wake: wake, ReplyTo: replyTo), f.Token);

    private static async Task<string?> TeamLines(Fixture f, RunWorker.RunClaim claim) =>
        (await SubagentStore.TeamStatusAsync(f.ConnectionString, claim, false, false, f.Token))?.Lines;

    [PostgreSqlFact]
    public async Task SiblingsMessageEachOtherUnderTheirSharedParentsAuthority()
    {
        await WithStore(async f =>
        {
            var alpha = await f.Create("Alpha part");
            var beta = await f.Create("Beta part");
            var sender = await f.Running(alpha);
            using (var sent = JsonDocument.Parse(await f.Send(sender, beta.Handle + ",ghost-9", "The schema moved to v2.")))
            {
                Assert.Equal(beta.Handle, Assert.Single(sent.RootElement.GetProperty("sent").EnumerateArray()).GetString());
                Assert.Equal("unknown", sent.RootElement.GetProperty("not_sent").GetProperty("ghost-9").GetString());
            }
            Assert.Equal($"[Harness agent message] From: {alpha.Handle} (your sibling)\nThe schema moved to v2.", await f.Scalar(
                "SELECT content FROM conversation_wakes WHERE conversation_id=@c AND kind='agent_message' AND delivered_at IS NULL",
                ("c", beta.Conversation)));
            // The run that authorized the sender's activation (in the shared parent's conversation) is the authority.
            Assert.Equal(f.Parent.Id, await f.Scalar("""
                SELECT d.authority_run_id FROM team_message_deliveries d JOIN team_messages m ON m.id=d.message_id
                WHERE m.kind='message' AND d.recipient_conversation_id=@c
                """, ("c", beta.Conversation)));
        });
    }

    [PostgreSqlFact]
    public async Task SeveralPendingMessagesReachAMemberInOneActivation()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            await f.NextParentRun();
            await f.Send(f.Parent, child.Handle, "First follow-up.");
            await f.Send(f.Parent, child.Handle, "Second follow-up.");
            var resumed = (await f.Activate(child.Conversation))!;
            var input = (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", resumed.Id)))!;
            Assert.Contains("First follow-up.", input, StringComparison.Ordinal);
            Assert.Contains("Second follow-up.", input, StringComparison.Ordinal);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE child_conversation_id=@c AND id<>@first",
                ("c", child.Conversation), ("first", child.Id)));
        });
    }

    [PostgreSqlFact]
    public async Task BoardPostsAreNumberedRepliesArePushedToTheirAuthorAndOthersReadADigestOnce()
    {
        await WithStore(async f =>
        {
            var alpha = await f.Create("Alpha part");
            var beta = await f.Create("Beta part");
            var (alphaClaim, betaClaim) = (await f.Running(alpha), await f.Running(beta));
            using (var posted = JsonDocument.Parse(await Board(f, alphaClaim, "Found the race in the cache layer.")))
                Assert.Equal(1, posted.RootElement.GetProperty("posted").GetInt32());
            // A post has no recipients: it wakes nobody and is pushed to nobody.
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_message_deliveries d JOIN team_messages m ON m.id=d.message_id WHERE m.kind='post'"));
            using (var reply = JsonDocument.Parse(await Board(f, betaClaim, "Confirmed; it also hits the writer.", replyTo: 1)))
            {
                Assert.Equal(2, reply.RootElement.GetProperty("posted").GetInt32());
                Assert.Equal(alpha.Handle, reply.RootElement.GetProperty("pushed_to").GetString());
            }
            // The reply reaches its author inline, without waking it (wake was not set).
            Assert.Equal($"[Harness agent message] From: {beta.Handle} (board reply to #1)\nConfirmed; it also hits the writer.",
                await f.Scalar("SELECT content FROM conversation_wakes WHERE conversation_id=@c AND kind='agent_message' AND delivered_at IS NULL",
                    ("c", alpha.Conversation)));
            Assert.False((bool)(await f.Scalar("""
                SELECT d.wake FROM team_message_deliveries d JOIN team_messages m ON m.id=d.message_id
                WHERE d.recipient_conversation_id=@c AND m.kind='post'
                """, ("c", alpha.Conversation)))!);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Board(f, betaClaim, "Dangling.", replyTo: 9));

            // The root reads both as one digest line each, once.
            var lines = (await TeamLines(f, f.Parent))!;
            Assert.Contains($"Board #1 {alpha.Handle}: Found the race in the cache layer.", lines, StringComparison.Ordinal);
            Assert.Contains($"Board #2 {beta.Handle} (re #1): Confirmed; it also hits the writer.", lines, StringComparison.Ordinal);
            await SubagentStore.RecordDigestAsync(f.ConnectionString, f.Parent,
                (await SubagentStore.TeamStatusAsync(f.ConnectionString, f.Parent, false, false, f.Token))!, f.Token);
            Assert.Null(await TeamLines(f, f.Parent));
            // The author's own post and the reply pushed to it are not digested again.
            Assert.Equal($"You are {alpha.Handle}. Your siblings: {beta.Handle}: Beta part (working).", await TeamLines(f, alphaClaim));

            // Reading: new posts once (not one's own), then the latest; a thread by its first post.
            using (var read = JsonDocument.Parse(await Board(f, betaClaim)))
                Assert.Equal(1, Assert.Single(read.RootElement.GetProperty("posts").EnumerateArray()).GetProperty("n").GetInt32());
            using (var again = JsonDocument.Parse(await Board(f, betaClaim)))
                Assert.Equal("No new posts; these are the latest.", again.RootElement.GetProperty("note").GetString());
            using (var thread = JsonDocument.Parse(await Board(f, f.Parent, replyTo: 1)))
            {
                Assert.Equal([1, 2], thread.RootElement.GetProperty("posts").EnumerateArray().Select(post => post.GetProperty("n").GetInt32()));
                Assert.False(thread.RootElement.TryGetProperty("more_in_thread", out _));
            }
            // A thread one read cannot hold says how much of it is missing.
            for (var reply = 0; reply < SubagentStore.MaximumBoardCharacters / SubagentSchema.MaximumPostCharacters; reply++)
                await Board(f, f.Parent, new string('x', SubagentSchema.MaximumPostCharacters), replyTo: 1);
            using (var thread = JsonDocument.Parse(await Board(f, f.Parent, replyTo: 1)))
                Assert.Equal((5, 1), (thread.RootElement.GetProperty("posts").GetArrayLength(), thread.RootElement.GetProperty("more_in_thread").GetInt32()));
        });
    }

    [PostgreSqlFact]
    public async Task TheTeamTabReadsTasksMessagesAndPostsOldestFirst()
    {
        await WithStore(async f =>
        {
            var alpha = await f.Create("Alpha part");
            var alphaClaim = await f.Running(alpha);
            await f.Send(alphaClaim, "parent", "Question?");
            await Board(f, alphaClaim, "A finding.");
            await Board(f, f.Parent, "Noted.", replyTo: 1);
            var page = (await f.Store.ReadTeamMessagesAsync(f.Parent.OwnerUserId, alpha.Conversation, null, f.Token))!;
            Assert.False(page.HasMore);
            Assert.Equal(["task", "message", "post", "post"], page.Items.Select(item => item.Kind));
            Assert.Equal(("main", $"[{alpha.Handle}]"), (page.Items[0].Sender, $"[{string.Join(',', page.Items[0].Recipients)}]"));
            Assert.Equal((alpha.Handle, "[main]"), (page.Items[1].Sender, $"[{string.Join(',', page.Items[1].Recipients)}]"));
            Assert.Equal((2, 1, $"[{alpha.Handle}]"), (page.Items[3].Number!.Value, page.Items[3].ReplyTo!.Value,
                $"[{string.Join(',', page.Items[3].Recipients)}]"));
            var older = (await f.Store.ReadTeamMessagesAsync(f.Parent.OwnerUserId, f.Parent.ConversationId,
                new(page.Items[2].CreatedAt, page.Items[2].Id), f.Token))!;
            Assert.Equal(["task", "message"], older.Items.Select(item => item.Kind));
            // Messages created at the same instant are ordered by id: a page before one of them still reads the others
            // before it, and never the ones after it.
            await f.Execute("UPDATE team_messages SET created_at=(SELECT created_at FROM team_messages WHERE id=@first) WHERE team_conversation_id=@conversation",
                ("first", page.Items[0].Id));
            var tied = (await f.Store.ReadTeamMessagesAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, null, f.Token))!.Items;
            // PostgreSQL orders uuids byte by byte: the ordinal order of their text.
            Assert.Equal(tied.Select(item => item.Id.ToString("D")).Order(StringComparer.Ordinal), tied.Select(item => item.Id.ToString("D")));
            var beforeThird = (await f.Store.ReadTeamMessagesAsync(f.Parent.OwnerUserId, f.Parent.ConversationId,
                new(tied[2].CreatedAt, tied[2].Id), f.Token))!;
            Assert.Equal([tied[0].Id, tied[1].Id], beforeThird.Items.Select(item => item.Id));
            Assert.Null(await f.Store.ReadTeamMessagesAsync(Guid.NewGuid(), f.Parent.ConversationId, null, f.Token));
        });
    }

    [PostgreSqlFact]
    public async Task TheListsTeamMessagesVersionChangesWithEveryChangeTheTeamTabCanShow()
    {
        await WithStore(async f =>
        {
            var alpha = await f.Create("Alpha part");
            await f.Create("Beta part"); // Keeps the list (and so the version) after alpha retires.
            var alphaClaim = await f.Running(alpha);
            var tasks = (await f.List())!.TeamMessagesVersion;
            // A change the tab does not show (a member's title) keeps the version.
            await f.Execute("UPDATE team_members SET title='Alpha part, renamed' WHERE conversation_id=@member", ("member", alpha.Conversation));
            Assert.Equal(tasks, (await f.List())!.TeamMessagesVersion);
            // A message, a board post and a reply each change it.
            await f.Send(alphaClaim, "parent", "Question?");
            var asked = (await f.List())!.TeamMessagesVersion;
            Assert.NotEqual(tasks, asked);
            await Board(f, alphaClaim, "A finding.");
            var posted = (await f.List())!.TeamMessagesVersion;
            Assert.NotEqual(asked, posted);
            await Board(f, f.Parent, "Noted.", replyTo: 1);
            var replied = (await f.List())!.TeamMessagesVersion;
            Assert.NotEqual(posted, replied);
            Assert.Equal(replied, (await f.List())!.TeamMessagesVersion);
            // Its sender retiring ("(retired)" on its messages) changes it.
            await f.Execute("UPDATE team_members SET retired_at=clock_timestamp() WHERE conversation_id=@member", ("member", alpha.Conversation));
            Assert.NotEqual(replied, (await f.List())!.TeamMessagesVersion);
        });
    }

    [PostgreSqlFact]
    public async Task TheParentsStatusListsChildrenWaitingForItsReply()
    {
        await WithStore(async f =>
        {
            Assert.Null(await TeamLines(f, f.Parent)); // No team: nothing is added to the status.
            var child = await f.Create();
            var member = await f.Running(child);
            await f.Send(member, "parent", "Which branch?");
            await f.Wait(member);
            Assert.Equal($"Team: waiting for your reply: {child.Handle} (answer with subagent send).", await TeamLines(f, f.Parent));
        });
    }

    [PostgreSqlFact]
    public async Task MessageBudgetsRefuseBeforeAnythingIsWritten()
    {
        await WithSettings("messages_per_activation=1,messages_per_turn=10", async f =>
        {
            var child = await f.Create();
            var member = await f.Running(child);
            await f.Send(member, "parent", "One.");
            var perRun = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Send(member, "parent", "Two."));
            Assert.StartsWith("Message budget reached: 1 messages", perRun.Message, StringComparison.Ordinal);
            for (var index = 0; index < 9; index++) await f.Send(f.Parent, child.Handle, $"FYI {index}.", wake: false);
            var perTurn = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Send(f.Parent, child.Handle, "One too many."));
            Assert.StartsWith("Team message budget reached: 10", perTurn.Message, StringComparison.Ordinal);
            Assert.Equal(10L, await f.Scalar("SELECT count(*) FROM team_messages WHERE kind='message'"));
        });
    }

    [PostgreSqlFact]
    public async Task AMemberBelowTheDepthLimitDelegatesAndReportsOnlyAfterItsChildren()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var lead = await f.Create("Lead part");
            Assert.True((bool)(await f.Scalar("SELECT delegates FROM team_members WHERE conversation_id=@c", ("c", lead.Conversation)))!);
            var leadClaim = Below(f.Parent, lead, delegates: true);
            await f.Running(lead);
            var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, leadClaim,
                await f.Tool(leadClaim), "Leaf part", "Check one file.", f.Token);
            var leaf = new Child(started.RunId, started.ConversationId, started.Handle);
            Assert.Equal((2, false, f.Parent.ConversationId), await ReadMember(f, leaf.Conversation));
            var claimed = await RunWorker.ClaimAsync(f.ConnectionString, f.Token);
            Assert.Equal((leaf.Id, lead.Conversation, f.Parent.ConversationId),
                (claimed?.Id, claimed?.ParentConversationId, claimed?.TeamConversationId));
            // A run that pauses for its provider and ends without a worker is announced to both as well.
            Assert.True(await RunProviderPauseStore.PauseAsync(f.ConnectionString, claimed!, DateTime.UtcNow, new RunResumeState(), f.Token));
            var paused = Assert.Single(await RunProviderPauseStore.ListAsync(f.ConnectionString, f.Parent.OwnerUserId, null, f.Token));
            Assert.Equal((leaf.Id, lead.Conversation, f.Parent.ConversationId),
                (paused.Id, paused.ParentConversationId, paused.TeamConversationId));
            await RunProviderPauseStore.ResumeNowAsync(f.ConnectionString, f.Parent.OwnerUserId, [leaf.Id], f.Token);
            Assert.Equal(leaf.Id, (await RunWorker.ClaimAsync(f.ConnectionString, f.Token))?.Id);
            // At the limit: no further level, and the leaf is no sibling or child of the lead's sibling.
            var leafClaim = Below(leadClaim, leaf);
            await f.Running(leaf);
            var deepTool = await f.Tool(leafClaim);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.CreateAsync(leafClaim, deepTool,
                SubagentTestSupport.CreateArguments("Too deep", "No."), null, f.Token));
            var uncle = await f.Create("Other part");
            using (var refused = JsonDocument.Parse(await f.Send(leafClaim, uncle.Handle, "Hi.")))
                Assert.StartsWith("not your parent, child or sibling", refused.RootElement.GetProperty("not_sent").GetProperty(uncle.Handle).GetString(),
                    StringComparison.Ordinal);

            // The lead's run ends while its leaf works: it reports nothing yet and waits for it.
            await f.Complete(lead, "Delegated the file check.");
            Assert.Equal(0L, await f.WakeCount(lead.Id));
            Assert.True((bool)(await f.Scalar("SELECT on_children AND tool_execution_id IS NULL FROM team_waits WHERE conversation_id=@c",
                ("c", lead.Conversation)))!);
            Assert.Equal("waiting", await f.State(lead.Handle));
            // ...and stays outstanding for its own parent.
            Assert.True((bool)(await f.Scalar($"SELECT {SubagentStore.OutstandingSql("m")} FROM team_members m WHERE m.conversation_id=@c",
                ("c", lead.Conversation)))!);

            // The leaf's report wakes the lead, whose next activation reports to the root.
            await f.Complete(leaf, "File checked: clean.");
            Assert.Equal(1L, await f.AutonomousWakes(lead.Conversation));
            var again = (await f.Activate(lead.Conversation))!;
            Assert.Contains("File checked: clean.", (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", again.Id)))!);
            await f.Complete(again, "Everything checked.");
            Assert.Contains("Everything checked.", (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r",
                ("r", again.Id)))!);
        });
    }

    private static async Task<(int Depth, bool Delegates, Guid Team)> ReadMember(Fixture f, Guid conversation)
    {
        await using var connection = await f.Open();
        await using var command = new Npgsql.NpgsqlCommand("SELECT depth,delegates,team_conversation_id FROM team_members WHERE conversation_id=@c", connection);
        command.Parameters.AddWithValue("c", conversation);
        await using var reader = await command.ExecuteReaderAsync(f.Token);
        Assert.True(await reader.ReadAsync(f.Token));
        return (reader.GetInt16(0), reader.GetBoolean(1), reader.GetGuid(2));
    }

    // A two-level team with the lead idle (waiting for its leaf) and the leaf running.
    private static async Task<(Child Lead, Child Leaf)> TwoLevels(Fixture f)
    {
        var lead = await f.Create("Lead part");
        var leadClaim = Below(f.Parent, lead, delegates: true);
        await f.Running(lead);
        var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, leadClaim,
            await f.Tool(leadClaim), "Leaf part", "Check one file.", f.Token);
        var leaf = new Child(started.RunId, started.ConversationId, started.Handle);
        await f.Running(leaf);
        await f.Complete(lead, "Delegated.");
        return (lead, leaf);
    }

    // The root may meet a nested member's handle (a report, the board, the web): status names it with its parent, not
    // "unknown". A listing stays the caller's own members, and a sibling's or stranger's handle stays unknown.
    [PostgreSqlFact]
    public async Task StatusAnswersForANamedNestedMemberWithItsParent()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leaf) = await TwoLevels(f);
            var named = await f.Status(leaf.Handle, "ghost-9");
            Assert.Equal(2, named.GetArrayLength());
            Assert.Equal((leaf.Handle, lead.Handle, "running"), (named[0].GetProperty("handle").GetString(),
                named[0].GetProperty("parent").GetString(), named[0].GetProperty("state").GetString()));
            Assert.Equal("unknown", named[1].GetProperty("state").GetString());
            var listed = await f.Status();
            Assert.Equal(lead.Handle, Assert.Single(listed.EnumerateArray()).GetProperty("handle").GetString());
            Assert.False(listed[0].TryGetProperty("parent", out _));
        });
    }

    // A member that asked nobody is refused at once instead of sitting out the default timeout; one that asked, or that
    // names its own timeout, waits.
    [PostgreSqlFact]
    public async Task AMemberWaitsOnlyAfterAskingSomeoneOrWithSomethingOutstanding()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var member = await f.Running(child);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Wait(member));
            Assert.StartsWith("Nothing to wait for: you have sent no message in this run", refused.Message, StringComparison.Ordinal);
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_waits WHERE conversation_id=@c", ("c", child.Conversation)));
            // A wait with its own timeout is deliberate (for a sibling's board post, which is never pushed).
            using (var timed = JsonDocument.Parse(await f.Wait(member, timeout: 2)))
                Assert.Equal(2, timed.RootElement.GetProperty("timeout_min").GetInt32());
            await Board(f, member, "Found the parser entry point.");
            using var waiting = JsonDocument.Parse(await f.Wait(member));
            Assert.Equal("waiting", waiting.RootElement.GetProperty("status").GetString());
        });
    }

    [PostgreSqlFact]
    public async Task CancellingAMemberCancelsItsWholeSubtreeSilently()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leaf) = await TwoLevels(f);
            // An open page of either member learns that its run ended: no run worker reports it here.
            using var leadPage = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, lead.Conversation)!;
            using var leafPage = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, leaf.Conversation)!;
            using (var cancelled = JsonDocument.Parse(await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), [lead.Handle], f.Token)))
                Assert.Equal("cancelled, with 1 of its subagents", cancelled.RootElement.GetProperty(lead.Handle).GetString());
            Assert.True(leadPage.DurableStateChanges.TryRead(out _));
            Assert.True(leafPage.DurableStateChanges.TryRead(out _));
            Assert.Equal(("cancelled", SubagentStore.ParentCancelledReason), await RunAndReason(f, leaf.Id));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, leaf.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(0L, await f.WakeCount(leaf.Id)); // Its parent asked for the end: no report.
        });
    }

    // The root's page lists the whole tree, so a change of a nested member that no run worker reports reaches its stream too,
    // and the member's own.
    [PostgreSqlFact]
    public async Task ANestedMembersChangesNotifyTheTeamRootsStream()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (_, leaf) = await TwoLevels(f);
            using var root = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, f.Parent.ConversationId)!;
            using var member = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, leaf.Conversation)!;
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp()-interval '1 day' WHERE id=@leaf", ("leaf", leaf.Id));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", (await RunAndReason(f, leaf.Id)).Status);
            Assert.True(root.DurableStateChanges.TryRead(out _));
            Assert.True(member.DurableStateChanges.TryRead(out _));
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, leaf.Id, f.Token);
            Assert.True(root.DurableStateChanges.TryRead(out _));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, leaf.Id, f.Token);
            Assert.True(root.DurableStateChanges.TryRead(out _));
        });
    }

    [PostgreSqlFact]
    public async Task RevokingTheRootsWorkEndsTheWholeTeamThroughAnIdleMiddle()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leaf) = await TwoLevels(f);
            // A rewind of the root, say, advances its scope's epoch; the lead between them is idle, waiting for the leaf.
            await f.Execute("UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run)");
            Assert.False((bool)(await f.Scalar("SELECT harness_activation_live(@r)", ("r", leaf.Id)))!);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", (await RunAndReason(f, leaf.Id)).Status);
            // No report can reach the lead any more, so it does not wait for one either.
            Assert.Equal(("finished", null), await ListedStateAsync(f, lead));
        });
    }

    private static async Task<(string Status, string? Reason)> RunAndReason(Fixture f, Guid run)
    {
        await using var connection = await f.Open();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT r.status,t.cancellation_reason FROM runs r JOIN subagent_tasks t ON t.id=r.id WHERE r.id=@r", connection);
        command.Parameters.AddWithValue("r", run);
        await using var reader = await command.ExecuteReaderAsync(f.Token);
        Assert.True(await reader.ReadAsync(f.Token));
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    [PostgreSqlFact]
    public async Task TheTeamWideActiveLimitQueuesMembersAtEveryDepth()
    {
        await WithSettings("active_members_per_team=1", async f =>
        {
            var first = await f.Create("First part");
            await f.Running(first);
            using (var created = JsonDocument.Parse(await f.Store.CreateAsync(f.Parent, await f.Tool(f.Parent),
                SubagentTestSupport.CreateArguments("Second part", "Wait for a slot."), null, f.Token)))
                Assert.Equal("queued", created.RootElement.GetProperty("state").GetString());
            var second = (Guid)(await f.Scalar("SELECT conversation_id FROM team_members WHERE handle='second-part-2'"))!;
            Assert.Null(await f.Activate(second));
            Assert.Equal(0L, await f.AutonomousWakes(second));
            await f.Complete(first, "Done.");
            Assert.NotNull(await f.Activate(second));
        });
    }

    [PostgreSqlFact]
    public async Task TheTeamTokenBudgetStopsRunningMembersWithAReportAndRefusesNewWork()
    {
        await WithSettings("team_token_budget=50000", async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            await f.Execute("UPDATE runs SET prompt_tokens=45000,completion_tokens=4000,total_tokens=49000 WHERE id=@r", ("r", child.Id));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("running", (await RunAndReason(f, child.Id)).Status); // Below the budget.
            Assert.Contains("Team tokens this turn: 49k of the 50k budget.", (await TeamLines(f, f.Parent))!, StringComparison.Ordinal);
            // The team list (the conversation snapshot) carries the same figures for the web.
            Assert.Equal(new SubagentStore.TeamTokenUse(49_000, 50_000), (await f.List())!.TeamTokens);
            await f.Execute("UPDATE runs SET completion_tokens=6000,total_tokens=51000 WHERE id=@r", ("r", child.Id));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(new SubagentStore.TeamTokenUse(51_000, 50_000), (await f.List())!.TeamTokens);
            Assert.Equal(("cancelled", SubagentStore.BudgetReason), await RunAndReason(f, child.Id));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            // Reported, so the parent learns why the work stopped.
            Assert.Contains(SubagentStore.BudgetReason, (string)(await f.Scalar(
                "SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r", ("r", child.Id)))!, StringComparison.Ordinal);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Create("More work"));
            Assert.Contains("token budget for this turn is used up (51k of 50k tokens)", refused.Message, StringComparison.Ordinal);
            // Harness opening a turn (here a scheduled job's result notice) continues the turn; only a new one resets the budget.
            foreach (var (request, used) in new[] { ($"wake:cron-result:{Guid.NewGuid():N}", 51_000L), ("web-turn", 0L) })
            {
                await f.Execute("INSERT INTO runs(id,owner_user_id,conversation_id,status,request_id,completed_at) SELECT gen_random_uuid(),owner_user_id,id,'succeeded',@request,clock_timestamp() FROM conversations WHERE id=@conversation",
                    ("request", request));
                Assert.Equal(used, await f.Scalar("SELECT harness_team_turn_tokens(@conversation)"));
            }
        });
    }

    // Before: the send was accepted, the scheduler queued an activation, the sweep cancelled it for the budget and its
    // report woke the sender's parent (one parent activation to learn what the receipt can say at once).
    [PostgreSqlFact]
    public async Task ASendToAMemberOverTheTeamTokenBudgetIsRefusedInItsReceiptAndStartsNothing()
    {
        await WithSettings("team_token_budget=50000", async f =>
        {
            var finished = await f.Create("Finished part");
            var asking = await f.Create("Asking part");
            await f.Running(finished);
            await f.Complete(finished, "Done.");
            var member = await f.Running(asking);
            // The budget is passed by the last call's usage; the sweep has not looked yet.
            await f.Execute("UPDATE runs SET prompt_tokens=45000,completion_tokens=6000,total_tokens=51000 WHERE id=@r", ("r", finished.Id));
            // The root to a finished member, by handle: nothing is written, the receipt says why.
            using (var receipt = JsonDocument.Parse(await f.Send(f.Parent, finished.Handle, "One more thing.")))
            {
                Assert.Empty(receipt.RootElement.GetProperty("sent").EnumerateArray());
                Assert.Equal(SubagentStore.BudgetNotSent, receipt.RootElement.GetProperty("not_sent").GetProperty(finished.Handle).GetString());
            }
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_messages WHERE kind='message' AND team_conversation_id=@conversation"));
            Assert.Null(await f.Activate(finished.Conversation));
            // A broadcast has nobody it may reach.
            var broadcast = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Send(f.Parent, "children", "Status?"));
            Assert.Contains("token budget for this turn is used up", broadcast.Message, StringComparison.Ordinal);
            // A member to its sibling is refused the same way; to its parent it still goes (the budget does not stop the root).
            using (var receipt = JsonDocument.Parse(await f.Send(member, finished.Handle, "Seen this?")))
                Assert.Equal(SubagentStore.BudgetNotSent, receipt.RootElement.GetProperty("not_sent").GetProperty(finished.Handle).GetString());
            using (var receipt = JsonDocument.Parse(await f.Send(member, "parent", "The budget stopped me before the last file.")))
                Assert.Equal("parent", Assert.Single(receipt.RootElement.GetProperty("sent").EnumerateArray()).GetString());
        });
    }

    [Fact]
    public void AMemberBelowTheLimitKeepsTheSubagentToolAndALeafDoesNot()
    {
        var delegating = HarnessToolCatalog.ForConversation(true, false, delegates: true).Select(tool => tool.Name).ToArray();
        var leaf = HarnessToolCatalog.ForConversation(true, false).Select(tool => tool.Name).ToArray();
        Assert.Contains(SubagentTools.SubagentName, delegating);
        Assert.Contains(SubagentTools.TeamName, delegating);
        Assert.DoesNotContain(SubagentTools.SubagentName, leaf);
        foreach (var names in new[] { delegating, leaf })
        {
            Assert.DoesNotContain(AskUserTool.Name, names);
            Assert.DoesNotContain(YieldUntilTool.Name, names);
        }
        // The flag means nothing for a root.
        Assert.Same(HarnessToolCatalog.ForConversation(false, false), HarnessToolCatalog.ForConversation(false, false, delegates: true));
        Assert.NotEqual(SubagentTools.MemberSystemPrompt(true), SubagentTools.MemberSystemPrompt(false));
    }

    [Theory]
    [InlineData("{\"action\":\"board\",\"message\":\"Found it.\"}", "Found it.", null, null)]
    [InlineData("{\"action\":\"board\",\"message\":\"Agreed.\",\"reply_to\":\"#7\",\"wake\":true}", "Agreed.", 7, true)]
    [InlineData("{\"action\":\"board\",\"reply_to\":3}", null, 3, null)]
    [InlineData("{\"action\":\"board\"}", null, null, null)]
    [InlineData("{\"reply_to\":3}", null, 3, null)]
    [InlineData("{\"action\":\"board\",\"to\":\"#3\"}", null, 3, null)]
    [InlineData("{\"to\":\"#3\",\"message\":\"Same here.\"}", "Same here.", 3, null)]
    public void BoardPostsRepliesAndReadsParse(string json, string? message, int? replyTo, bool? wake)
    {
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.TeamName, json, out var arguments, out var error), error);
        Assert.Equal(new SubagentTools.Arguments(SubagentTools.Board, Message: message, Wake: wake, ReplyTo: replyTo), arguments);
    }

    [Theory]
    [InlineData("{\"action\":\"board\",\"wake\":true}")]
    [InlineData("{\"action\":\"board\",\"reply_to\":0}")]
    [InlineData("{\"action\":\"board\",\"reply_to\":\"seven\"}")]
    [InlineData("{\"action\":\"board\",\"to\":\"parent\",\"message\":\"x\"}")]
    [InlineData("{\"action\":\"board\",\"to\":\"#2\",\"for\":\"all\"}")]
    [InlineData("{\"action\":\"send\",\"to\":\"parent\",\"message\":\"x\",\"reply_to\":2}")]
    public void MalformedBoardCallsAreRefused(string json) =>
        Assert.False(SubagentTools.TryParseArguments(SubagentTools.TeamName, json, out _, out _));
}
