using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The task ledger in a coding conversation (docs/coding.md#the-task-ledger): what its lead writes, what Harness adds about
// its subagents, where the lead reads it, and when it is sent on.
public sealed partial class SubagentStoreTests
{
    private const string TwoParts = """
        {"goal":"Fix the importer.","parts":[{"id":"parser","title":"Parser fix"},{"id":"report","title":"Report","after":["parser"]}]}
        """;

    private static async Task<string> Ledger(Fixture f, string json)
    {
        Assert.True(TaskLedgerTool.TryParseArguments(json, out var arguments, out var error), error);
        using var result = JsonDocument.Parse(await f.Store.LedgerAsync(f.Parent, await f.Tool(f.Parent, TaskLedgerTool.Name), arguments!, f.Token));
        return result.RootElement.GetProperty("ledger").GetString()!;
    }

    private static async Task<TaskLedgerStore.View?> LedgerView(Fixture f)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        return await TaskLedgerStore.ReadViewAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token);
    }

    private static async Task<string?> LeadStatus(Fixture f) =>
        (await SubagentStore.TeamStatusAsync(f.ConnectionString, f.Parent, true, true, f.Token))?.Lines;

    // The lead ends its turn with a final reply; the content of the follow-up that sends it on, or null.
    private static async Task<string?> EndTurn(Fixture f)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        await using (var complete = new Npgsql.NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run", connection, transaction))
        {
            complete.Parameters.AddWithValue("run", f.Parent.Id);
            await complete.ExecuteNonQueryAsync(f.Token);
        }
        var sent = await TaskLedgerStore.ContinueAsync(connection, transaction, f.Parent, f.Token);
        await transaction.CommitAsync(f.Token);
        var content = (string?)await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='ledger' AND source_id=@run");
        Assert.Equal(sent, content is not null);
        // A turn that goes on is not announced as complete.
        Assert.Equal(sent ? 0L : 1L, await f.Scalar("SELECT count(*) FROM user_notification_events WHERE run_id=@run AND kind='turn_completed'"));
        return content;
    }

    // The follow-up starts the lead's next turn, whose input it is.
    private static async Task<string> SendOn(Fixture f)
    {
        var next = (await f.Activate(f.Parent.ConversationId))!;
        f.Parent = f.Parent with { Id = next.Id };
        await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@run");
        return (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@run AND role='user'"))!;
    }

    [PostgreSqlFact]
    public Task ALedgerFollowsTheSubagentsOfItsParts() => WithWorktrees(async (f, rig) =>
    {
        Assert.Equal($"{CodingLead.TurnRule()} {CodingLead.StartLedgerRule}", await LeadStatus(f));
        Assert.Null(await LedgerView(f));
        Assert.StartsWith("No ledger yet", await Ledger(f, "{}"));
        await using (var connection = await f.Open())
        await using (var transaction = await connection.BeginTransactionAsync(f.Token))
        {
            // Without a goal the parts are noted all the same. Undone, for the case goes on from no ledger.
            Assert.True(TaskLedgerTool.TryParseArguments("""{"parts":[{"id":"docs","title":"Docs"}]}""", out var beside, out _));
            var noted = await TaskLedgerStore.ApplyAsync(connection, transaction, f.Parent, await f.Tool(f.Parent, TaskLedgerTool.Name), beside!, TaskLedgerStore.Form.Lead, f.Token);
            Assert.Contains("Ready to start: docs." + TaskLedgerTexts.NoGoalYet, noted, StringComparison.Ordinal);
        }
        Assert.Equal("Ledger: 0 of 2 parts done. Ready to start: parser. Waiting for others: report.", await Ledger(f, TwoParts));
        Assert.Equal($"{CodingLead.TurnRule()}\nTask ledger, 0 of 2 parts done. Goal: Fix the importer.\n- parser [ready] Parser fix\n- report [waits for parser] Report",
            await LeadStatus(f));

        // The new subagent's title names its part; the receipt says so.
        var (parser, receipt) = await rig.CreateIsolated("Parser fix");
        Assert.Equal("parser", receipt.GetProperty("part").GetString());
        Assert.Contains($"\n- parser [working: {parser.Handle}] Parser fix\n", await LeadStatus(f), StringComparison.Ordinal);
        Assert.StartsWith($"parser is not done: {parser.Handle} is still working on it.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(f, """{"parts":[{"id":"parser","state":"done"}]}"""))).Message);

        // Its report comes with where the task stands; done needs the merge.
        await rig.Work(parser, "The parser is fixed.", ("parser.txt", "fixed\n"));
        await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
        var input = await SendOn(f);
        Assert.EndsWith("do not merely acknowledge them.\nLedger: 0 of 2 parts done. Ended, not merged: parser. Waiting for others: report.\n" +
            $"Team now: nobody is working. Ended, not merged: {parser.Handle}.\n{CodingLead.ReportRule} {CodingLead.ReportLedgerRule}", input, StringComparison.Ordinal);
        Assert.StartsWith($"parser is not done: the work of {parser.Handle} is not merged.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(f, """{"parts":[{"id":"parser","state":"done"}]}"""))).Message);
        Assert.Equal("completed", (await rig.Merge(parser.Handle!)).Status);
        Assert.Equal("Ledger: 1 of 2 parts done. Ready to start: report.", await Ledger(f, """{"parts":[{"id":"parser","state":"done"}]}"""));

        // The finished subagent gets the next part by name.
        using (var sent = JsonDocument.Parse(await f.Store.SendAsync(f.Parent, await f.Tool(f.Parent),
            new(SubagentTools.Send, Handles: [parser.Handle!], Message: "Now the report.", Part: "report"), f.Token)))
            Assert.Equal("report", sent.RootElement.GetProperty("part").GetString());
        var view = (await LedgerView(f))!;
        Assert.Equal(("Fix the importer.", 0L, 3), (view.Goal, view.Continuations, view.MaximumContinuations));
        Assert.Equal(["report:working", "parser:done"], view.Parts.Select(part => $"{part.Id}:{part.State}"));
        Assert.Equal([parser.Handle!], view.Parts[0].Agents);
        Assert.Equal(["parser"], view.Parts[0].After);
    });

    [PostgreSqlFact]
    public Task ASubagentOutsideTheLedgerIsSaidToBe() => WithWorktrees(async (f, rig) =>
    {
        async Task<JsonElement> Create(string title, string? part)
        {
            using var receipt = JsonDocument.Parse(await f.Store.CreateAsync(f.Parent, await f.Tool(f.Parent),
                new(SubagentTools.Create, title, "Do it.", Part: part), null, f.Token));
            return receipt.RootElement.Clone();
        }
        Assert.StartsWith("There is no ledger yet, so no part \"parser\"",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Create("Parser", "parser"))).Message);
        Assert.False((await Create("Survey", null)).TryGetProperty("note", out _));
        await Ledger(f, TwoParts);
        Assert.StartsWith("There is no part \"tests\"", (await Assert.ThrowsAsync<InvalidOperationException>(() => Create("Tests", "tests"))).Message);
        var untracked = await Create("Review everything", null);
        Assert.Equal(TaskLedgerStore.UntrackedNote, untracked.GetProperty("note").GetString());
        Assert.False(untracked.TryGetProperty("part", out _));
        // The refused ones made nothing.
        Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM team_members WHERE parent_conversation_id=@conversation"));
    });

    // Without the ledger tool a part means nothing: not in an ordinary chat, and not while the ledger is off.
    [PostgreSqlFact]
    public Task APartWithoutALedgerToolIsIgnored() => WithSettings("max_depth=1", async f =>
    {
        using var receipt = JsonDocument.Parse(await f.Store.CreateAsync(f.Parent, await f.Tool(f.Parent),
            new(SubagentTools.Create, "Parser", "Do it.", Part: "parser"), null, f.Token));
        Assert.False(receipt.RootElement.TryGetProperty("part", out _));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM team_members WHERE parent_conversation_id=@conversation"));
    });

    // Its branch is parked for the user, and its part does not look like one with nothing left to merge.
    [PostgreSqlFact]
    public Task TheLedgerKeepsARetiredSubagentsUnmergedWorkInSight() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        var (parser, _) = await rig.CreateIsolated("Parser fix");
        await rig.Work(parser, "The parser is fixed.", ("parser.txt", "fixed\n"));
        await rig.Age(parser.Conversation, 61);
        await f.Store.ReconcileAsync(f.Token);
        Assert.Equal("parked", await rig.Status(parser.Conversation));
        Assert.Equal($"{CodingLead.TurnRule()}\nTask ledger, 0 of 2 parts done. Goal: Fix the importer.\n- parser [ended, not merged: {parser.Handle}] Parser fix\n" +
            "- report [waits for parser] Report", (await LeadStatus(f))!);
        Assert.Equal("completed", (await rig.Merge(parser.Handle!)).Status);
        Assert.Equal("ended", (await LedgerView(f))!.Parts[0].State);
    });

    [PostgreSqlFact]
    public Task ALeadThatStopsWithPartsToGoOnWithIsSentOn() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        var content = (await EndTurn(f))!;
        Assert.Equal(TaskLedgerStore.Notice(["parser (ready to start)"], 1, 3), content);
        Assert.Contains(content, await SendOn(f), StringComparison.Ordinal);
        // In a row without progress, at most three times.
        for (var number = 2; number <= 3; number++)
        {
            Assert.EndsWith($"Sent {number} of at most 3 times in a row without progress.", await EndTurn(f));
            await SendOn(f);
        }
        Assert.Equal(3, (await LedgerView(f))!.Continuations);
        Assert.Null(await EndTurn(f));
        Assert.Equal(0, await f.AutonomousWakes(f.Parent.ConversationId));

        // The user's next message starts afresh; a turn that does not touch the ledger is a question beside the task.
        await f.NextParentRun();
        Assert.Null(await EndTurn(f));
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"report","note":"As CSV"}]}""");
        Assert.EndsWith("Sent 1 of at most 3 times in a row without progress.", await EndTurn(f));
        await SendOn(f);
        // A closed part is progress.
        await Ledger(f, """{"parts":[{"id":"parser","state":"done"}]}""");
        Assert.EndsWith("Sent 1 of at most 3 times in a row without progress.", await EndTurn(f));
        await SendOn(f);
        // Nothing left but the user's part, or nothing at all.
        await Ledger(f, """{"parts":[{"id":"report","state":"blocked","note":"Which columns?"}]}""");
        Assert.Null(await EndTurn(f));
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"report","state":"done"}]}""");
        Assert.Null(await EndTurn(f));
    });

    [PostgreSqlFact]
    public Task ATurnThatWritesALedgerAndEndsIsSentOn() => VerifyLedgerTurn(inline: false);

    [PostgreSqlFact]
    public Task ANativeTurnThatWritesALedgerAndEndsIsSentOn() => VerifyLedgerTurn(inline: true);

    // Through the run loop: the tool is offered, its call is kept, and the turn's completion records the follow-up.
    private static Task VerifyLedgerTurn(bool inline) => WithWorktrees(async (f, rig) =>
    {
        var claim = inline ? f.Parent with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null } : f.Parent;
        var calls = new[] { new HarnessToolCall("write", TaskLedgerTool.Name, TwoParts), new HarnessToolCall("wrong", TaskLedgerTool.Name, """{"parts":[{"id":"parser","state":"finished"}]}""") };
        const string next = "Ledger: 0 of 2 parts done. Ready to start: parser. Waiting for others: report.", wrong = "The state of parser must be open, done, blocked or dropped";
        var turns = 0;
        var executor = new ChildExecutor(claim.ProviderType, async request =>
        {
            Assert.Contains(request.Tools!, tool => tool.Name == TaskLedgerTool.Name);
            Assert.Contains(CodingLead.Role(ledger: true).ReplaceLineEndings("\n"), request.Messages[0].Content, StringComparison.Ordinal);
            if (inline)
            {
                Assert.Contains(next, (await request.OrderedToolCallback!(new(calls[0], []), f.Token)).Content, StringComparison.Ordinal);
                var refused = await request.OrderedToolCallback!(new(calls[1], []), f.Token);
                Assert.False(refused.Success);
                Assert.Contains(wrong, refused.Content, StringComparison.Ordinal);
            }
            else if (++turns == 1) return new(null, null, null, null, calls, new(null, null, null), HarnessFinishReason.ToolCalls);
            else
            {
                var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).Select(message => message.Content!).ToArray();
                Assert.Contains(results, content => content.Contains(next, StringComparison.Ordinal));
                Assert.Contains(results, content => content.Contains(wrong, StringComparison.Ordinal));
            }
            return new(inline ? "lead-thread" : null, inline ? "lead-turn" : null, "I will start with the parser.", null, [], new(null, null, null), HarnessFinishReason.Completed);
        });
        await f.Execute("INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Fix the importer.')");
        await RunWorker.ExecuteClaimedRunAsync(f.ConnectionString, rig.Workspaces, claim, executor, inline ? null : new ChildMetrics(requireScoped: false),
            inline ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution : ProviderCapabilities.DeferredToolExecution,
            cancellationToken: f.Token, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
            providerNativeContinuation: inline ? new ChildNativeScope() : null, contextStatusService: new(new()), subagents: f.Store,
            executionRoots: new ExecutionRootResolver(rig.Workspaces, rig.Service.Store), coding: rig.Hooks);
        Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM task_ledger_revisions WHERE conversation_id=@conversation"));
        Assert.Equal(TaskLedgerStore.Notice(["parser (ready to start)"], 1, 3),
            await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='ledger' AND source_id=@run"));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM user_notification_events WHERE run_id=@run AND kind='turn_completed'"));
    });

    [PostgreSqlFact]
    public Task WhateverElseResumesALeadComesFirst() => WithWorktrees(async (f, rig) =>
    {
        async Task<bool> SentOn(string arrange, string undo)
        {
            await f.NextParentRun();
            await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
            await f.Execute(arrange);
            var sent = await EndTurn(f) is not null;
            await f.Execute("DELETE FROM conversation_wakes WHERE kind='ledger';" + undo);
            return sent;
        }
        await Ledger(f, TwoParts);
        Assert.True(await SentOn("SELECT 1", ""));
        Assert.False(await SentOn("UPDATE coding_conversations SET mode='plan' WHERE conversation_id=@conversation", "UPDATE coding_conversations SET mode='build' WHERE conversation_id=@conversation"));
        Assert.False(await SentOn("UPDATE runs SET disabled_tools='{ledger}' WHERE id=@run", "UPDATE runs SET disabled_tools=NULL WHERE conversation_id=@conversation"));
        Assert.False(await SentOn("UPDATE runtime_settings SET task_ledger_maximum_continuations=0", "UPDATE runtime_settings SET task_ledger_maximum_continuations=3"));
        Assert.False(await SentOn("UPDATE runtime_settings SET task_ledger_enabled=FALSE", "UPDATE runtime_settings SET task_ledger_enabled=TRUE"));

        // A message of the user that waits for this turn's end.
        const string message = """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            SELECT gen_random_uuid(),owner_user_id,conversation_id,id,gen_random_uuid()::text,'And the tests?','{0}','pending' FROM runs WHERE id=@run
            """;
        foreach (var disposition in new[] { "queued", "boundary" })
        {
            Assert.False(await SentOn(message.Replace("{0}", disposition, StringComparison.Ordinal), ""));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status='queued'"));
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE conversation_id=@conversation AND status='queued'");
        }

        // A subagent at work, on any part or none; its report not yet made; its report undelivered.
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
        var other = await f.Create("Survey");
        Assert.Null(await EndTurn(f));
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
        await f.Finish(other, "succeeded", "Surveyed.");
        await f.Store.SettleAsync(f.Parent.OwnerUserId, other.Id, f.Token);
        Assert.Contains($"Finished: {other.Handle}.", (await LeadStatus(f))!, StringComparison.Ordinal);
        Assert.Null(await EndTurn(f));
        await f.Store.ReconcileAsync(f.Token);
        Assert.Equal(1, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
        Assert.Null(await EndTurn(f));
    });

    [PostgreSqlFact]
    public Task AStopALaterTurnOrClearContextRevokesTheFollowUp() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        Assert.NotNull(await EndTurn(f));
        Assert.Equal(1, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.NextParentRun();
        Assert.Equal(0, await f.AutonomousWakes(f.Parent.ConversationId));

        await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
        Assert.NotNull(await EndTurn(f));
        Assert.Equal(1, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.Execute("UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@conversation");
        Assert.Equal(0, await f.AutonomousWakes(f.Parent.ConversationId));

        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","note":"Go on"}]}""");
        Assert.NotNull(await EndTurn(f));
        Assert.Equal(1, await f.AutonomousWakes(f.Parent.ConversationId));
        await f.Execute("UPDATE execution_scopes SET context_reset_at=clock_timestamp() WHERE conversation_id=@conversation");
        Assert.Equal(0, await f.AutonomousWakes(f.Parent.ConversationId));
    });

    // A status that exceeds its frame fails the run: everything a lead's can hold, at its longest.
    [PostgreSqlFact]
    public Task TheLargestLedgerAndTeamFitTheStatusFrame() => WithSettings("active_children_per_agent=64,active_members_per_team=64,team_token_budget=50000000", async f =>
    {
        for (var index = 0; index < SubagentStore.MaximumListed; index++)
        {
            var child = await f.Create(new string((char)('a' + index % 26), SubagentTools.MaxTitleCharacters));
            Assert.Equal(SubagentSchema.MaximumHandleCharacters, child.Handle!.Length);
            var claim = await f.Running(child);
            if (index <= SubagentStore.MaximumDigestPosts) await Board(f, claim, "word" + string.Concat(Enumerable.Repeat(" word", 199)));
            await f.Send(claim, "parent", "Which one?");
            await f.Wait(claim);
            await f.Complete(child, "Waiting."); // One that waits holds no slot, so all may wait for the lead at once.
        }
        await using var connection = await f.Open();
        var roster = await SubagentStore.RosterAsync(connection, null, f.Parent.ConversationId, f.Token);
        Assert.Equal(SubagentStore.MaximumListed, roster.Count);
        // The most details that a ledger alone still shows in full, then the most parts.
        TaskLedger Largest(int parts, int characters)
        {
            var text = characters == 0 ? null : new string('x', characters);
            static string Id(int index) => $"{index:D2}-" + new string('p', TaskLedger.MaximumIdCharacters - 3);
            var ledger = TaskLedger.Apply(null, new string('g', TaskLedger.MaximumGoalCharacters), [.. Enumerable.Range(0, parts).Select(index =>
                new TaskLedger.Change(Id(index), new string('t', TaskLedger.MaximumTitleCharacters), text, null, null, text))], []);
            for (var index = 0; index < roster.Count; index++) ledger = ledger.Assign(Id(index % parts), null, [roster[index].Handle], index + 2)!.Value.Ledger;
            return ledger;
        }
        var full = Enumerable.Range(0, TaskLedger.MaximumTextCharacters + 1).Select(characters => Largest(8, characters))
            .Last(ledger => ledger.Describe(roster, int.MaxValue).Length <= TaskLedger.MaximumDescribedCharacters);
        Assert.InRange(full.Describe(roster).Length, TaskLedger.MaximumDescribedCharacters - 16, TaskLedger.MaximumDescribedCharacters);
        // Nothing that is open is ever refused, so there is no most: hundreds of parts and rules, also when all parts are done.
        TaskLedger Endless(string state) => new(new string('g', TaskLedger.MaximumGoalCharacters), [.. Enumerable.Range(0, 400).Select(index =>
                new TaskLedger.Part($"{index:D3}-" + new string('p', TaskLedger.MaximumIdCharacters - 4), new string('t', 300), null, [], state, null, [])),
            .. Enumerable.Range(0, 100).Select(index => new TaskLedger.Part($"{index:D3}-" + new string('r', TaskLedger.MaximumIdCharacters - 4), new string('t', 300), null, [], TaskLedger.Rule, null, []))]);
        foreach (var (ledger, revision) in new[] { (full, 1), (Largest(TaskLedger.MaximumParts, TaskLedger.MaximumTextCharacters), 2), (Endless(TaskLedger.Open), 3), (Endless(TaskLedger.Done), 4) })
        {
            await f.Execute("INSERT INTO task_ledger_revisions(tool_execution_id,owner_user_id,conversation_id,revision,closed_parts,ledger) VALUES(@tool,@owner,@conversation,@revision,0,@ledger::jsonb)",
                ("tool", await f.Tool(f.Parent, TaskLedgerTool.Name)), ("revision", (long)revision), ("ledger", ledger.Serialize()));
            var empty = new RuntimeContextStatusService().Create(1_000_000, 2_000_000,
                new("128.25 vCPU", "1023.99 GiB", "4194304 pids", new(Guid.NewGuid(), DateTimeOffset.UtcNow)), HarnessToolCatalog.All);
            var lines = (await SubagentStore.TeamStatusAsync(f.ConnectionString, f.Parent, true, true, f.Token, room: RuntimeStatusFrames.MaximumContentLength - empty.Length - 1))!.Lines;
            Assert.Equal(SubagentStore.MaximumDigestPosts, lines.Split("\nBoard #").Length - 1);
            Assert.Contains("\nTask ledger", lines, StringComparison.Ordinal);
            Assert.Contains("\nBoard: 1 more new posts ", lines, StringComparison.Ordinal);
            Assert.Contains("\nTeam: waiting for your reply: ", lines, StringComparison.Ordinal);
            var status = RuntimeContextStatusService.WithTeam(empty, lines);
            Assert.True(status.Length <= RuntimeStatusFrames.MaximumContentLength, $"The status has {status.Length} characters, {lines.Length} of them the team's.");

            // With the longest main goal before it, a goal that it replaced, everything else a status can say, and the last lines.
            HarnessMessage[] context = [HarnessMessage.User("Go on.")];
            async Task<string> Compose(TaskLedgerStatus own, params string?[] others) => (await new RuntimeStatusSink(f.Parent.OwnerUserId, Guid.NewGuid(), false,
                (_, _, _) => Task.FromResult(true), (goals, room, token) => SubagentStore.TeamStatusAsync(f.ConnectionString, f.Parent, true, true, token, shown: own.Shown, goals: goals, room: room),
                scheduleLine: others.ElementAtOrDefault(0), mcpLine: others.ElementAtOrDefault(1), questionLine: others.ElementAtOrDefault(2), branchLine: others.ElementAtOrDefault(3),
                ledger: own).ComposeAsync(empty, context, f.Token)).Status;
            var tools = new McpToolNotice();
            string[] Tools(char first) => [.. Enumerable.Range(0, 30).Select(index => first + new string('t', McpToolNaming.MaxHarnessNameLength - 3) + index.ToString("D2"))];
            tools.Switched(Tools('a'), Tools('b'));
            tools.NoRoomFor(Tools('c'));
            string[] others = [$"Time limit: {new string('l', 200)}", tools.StatusLine!, PendingUserQuestionStore.Notice([.. Enumerable.Repeat(new string('q', 400), 3)], 93)!, ConversationBranchNote.Text];
            foreach (var status2 in new[] { "active", "paused", "blocked" })
            {
                status = await Compose(TaskLedgerStatus.Of(true, ledger, goal: (new string('m', ConversationGoals.MaximumCharacters), status2, new string('w', 1_000)),
                    replaced: new string('r', ConversationGoals.MaximumCharacters), cutShort: true, listed: true), others);
                Assert.True(status.Length <= RuntimeStatusFrames.MaximumContentLength, $"The status with a main goal has {status.Length} characters.");
                Assert.Contains("\nMain goal", status, StringComparison.Ordinal);
                Assert.Contains("\nTask ledger", status, StringComparison.Ordinal);
                Assert.Contains("\nTeam: waiting for your reply: ", status, StringComparison.Ordinal);
                Assert.Contains(TaskLedgerTexts.AfterSummary, status, StringComparison.Ordinal);
                Assert.EndsWith($"{TaskLedgerTexts.LeadNudge} {TaskLedgerTexts.CutShort}\n[/Harness context status]", status);
                Assert.All(others, line => Assert.Contains(line, status, StringComparison.Ordinal));
            }

            // The sentence that asks for what is new has its room beside the largest team.
            Assert.EndsWith($"\n{TaskLedgerTexts.LeadNudge}\n[/Harness context status]", await Compose(TaskLedgerStatus.Of(true, ledger)));
        }
    });

    [PostgreSqlFact]
    public Task ThePartsNoLongerListedAreCountedByWhatBecameOfThem() => WithWorktrees(async (f, rig) =>
    {
        static string Closed(char name, string state) => JsonSerializer.Serialize(new { parts = Enumerable.Range(0, 20).Select(index => new { id = $"{name}{index}", title = "A part", state }) });
        await Ledger(f, TwoParts);
        foreach (var call in new[] { Closed('a', "done"), Closed('b', "dropped"), Closed('c', "done"), Closed('d', "done") })
        {
            await f.NextParentRun();
            await Ledger(f, call);
        }
        var view = (await LedgerView(f))!;
        Assert.Equal((42, 40, 20), (view.Parts.Count, view.Earlier, view.EarlierDone));
        Assert.Equal(40, view.Parts.Count(part => part.State == "done"));
    });

    // Every upgrade runs all schema steps again, over the events there are.
    [PostgreSqlFact]
    public Task AnUpgradeAcceptsTheEventsThatExist() => WithSettings("max_depth=1", async f =>
    {
        foreach (var kind in new[] { TaskLedgerStore.WakeKind, "team_notice" })
            await f.Execute("""
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,delivered_at,delivery_kind,delivered_run_id)
                SELECT gen_random_uuid(),@owner,@conversation,execution_scope_id,@kind,gen_random_uuid(),'Go on.',clock_timestamp(),clock_timestamp()+interval '1 second','turn',id
                FROM runs WHERE id=@run
                """, ("kind", kind));
        await DatabaseInitializer.MigrateAsync(f.Configuration, f.Token);
        Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation"));
    });

    [PostgreSqlFact]
    public Task ARewindTakesTheLedgerBack() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","state":"done"},{"id":"cli","title":"Command line"}]}""");
        Assert.Equal((2L, 3), ((await LedgerView(f))!.Revision, (await LedgerView(f))!.Parts.Count));
        await f.Execute("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run");
        Assert.Equal((1L, 2), ((await LedgerView(f))!.Revision, (await LedgerView(f))!.Parts.Count));
        await f.NextParentRun();
        await Ledger(f, """{"parts":[{"id":"parser","state":"dropped"}]}""");
        Assert.Equal((3L, "ready", "dropped"), ((await LedgerView(f))!.Revision, (await LedgerView(f))!.Parts[0].State, (await LedgerView(f))!.Parts[1].State));
    });

    [PostgreSqlFact]
    public Task ClearContextEndsTheLedger() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, TwoParts);
        Assert.Contains("Task ledger", await LeadStatus(f), StringComparison.Ordinal);
        const string clear = "UPDATE execution_scopes SET context_reset_at={0} WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run)";
        await f.Execute(string.Format(clear, "clock_timestamp()"));
        Assert.Null(await LedgerView(f));
        Assert.DoesNotContain("Task ledger", await LeadStatus(f) ?? "", StringComparison.Ordinal);
        // A rewind to before it takes the reset back, and the ledger with it.
        await f.Execute(string.Format(clear, "NULL"));
        Assert.Equal(2, (await LedgerView(f))!.Parts.Count);

        await f.Execute(string.Format(clear, "clock_timestamp()"));
        await Ledger(f, """{"goal":"Something else.","parts":[{"id":"parser","title":"Another parser"}]}""");
        var view = (await LedgerView(f))!;
        Assert.Equal((2L, "Something else.", "Another parser"), (view.Revision, view.Goal, Assert.Single(view.Parts).Title));
    });

    [PostgreSqlFact]
    public Task OnlyALeadHasALedgerAndOnlyWhileItIsOn() => WithWorktrees(async (f, rig) =>
    {
        async Task<string[]> Excluded(Guid conversation) => (string[])(await f.Scalar("SELECT harness_run_tool_exclusions(@owner,@c)", ("c", conversation)))!;
        async Task<string> Prompt()
        {
            await using var connection = await f.Open();
            return CodingOverlay.Block((await CodingOverlay.LoadAsync(connection, null, f.Parent.ConversationId, f.Parent.Id, f.Token))!);
        }
        Assert.Contains(CodingLead.Role(ledger: true).ReplaceLineEndings("\n"), await Prompt(), StringComparison.Ordinal);
        Assert.Empty(await Excluded(f.Parent.ConversationId));
        await Ledger(f, TwoParts);

        await f.Execute("UPDATE runtime_settings SET task_ledger_enabled=FALSE");
        try
        {
            Assert.Equal([TaskLedgerTool.Name], await Excluded(f.Parent.ConversationId));
            Assert.Null(await LedgerView(f));
        }
        finally { await f.Execute("UPDATE runtime_settings SET task_ledger_enabled=TRUE"); }

        // As a claim takes it: no ledger lines, no tool, and nothing follows a subagent.
        await f.Execute("UPDATE runs SET disabled_tools='{ledger}' WHERE id=@run");
        Assert.Contains(CodingLead.Role(ledger: false).ReplaceLineEndings("\n"), await Prompt(), StringComparison.Ordinal);
        Assert.StartsWith("This conversation has no task ledger.", (await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(f, "{}"))).Message);
        await f.Create("Parser fix");
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM task_ledger_revisions WHERE conversation_id=@conversation"));
        var tools = ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(false, false, coding: true), ChannelToolSwitches.Set([TaskLedgerTool.Name]));
        Assert.DoesNotContain(tools, tool => tool.Name == TaskLedgerTool.Name);
        Assert.Same(SubagentTools.CodingSubagentDefinition, tools.Single(tool => tool.Name == SubagentTools.SubagentName));
        Assert.Same(TaskLedgerTool.ChatToolDefinition, HarnessToolCatalog.ForConversation(false, false).Single(tool => tool.Name == TaskLedgerTool.Name));
        Assert.DoesNotContain(HarnessToolCatalog.ForConversation(true, false, coding: true, delegates: true, ownWorktree: true), tool => tool.Name == TaskLedgerTool.Name);
    });
}
