using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The lead role of a coding conversation's main agent (docs/coding.md#the-main-agent-leads): who has it, and what it reads at
// the start of a turn, with its subagents' reports and while it works alone.
public sealed partial class SubagentStoreTests
{
    [Fact]
    public void ALeadsTeamLineNamesItsSubagentsByState()
    {
        static SubagentStore.RosterMember Member(string handle, string state, bool unmerged = false) => new(handle, state, unmerged);
        Assert.Null(CodingLead.RosterLine([]));
        Assert.Equal("Team now: Working: a-1, b-2, c-3. Ended, not merged: d-4, g-7. Finished: e-5. Failed or cancelled: f-6.",
            CodingLead.RosterLine([Member("a-1", "running"), Member("b-2", "queued"), Member("c-3", "waiting", true), Member("d-4", "finished", true),
                Member("e-5", "finished"), Member("f-6", "failed"), Member("g-7", "cancelled", true)]));
        Assert.Equal("Team now: nobody is working. Finished: e-5.", CodingLead.RosterLine([Member("e-5", "finished")]));
    }

    [PostgreSqlFact]
    public Task OnlyACodingConversationsOwnAgentWithTheSubagentToolLeads() => WithWorktrees(async (f, rig) =>
    {
        async Task<bool> Leads(Guid conversation, Guid? run = null)
        {
            await using var connection = await f.Open();
            var overlay = await CodingOverlay.LoadAsync(connection, null, conversation, run, f.Token);
            Assert.Equal(overlay!.Lead, CodingOverlay.Block(overlay).Contains(CodingLead.Role(ledger: true), StringComparison.Ordinal));
            Assert.Equal(overlay.Lead, (await CodingLead.ReadAsync(connection, null, f.Parent.OwnerUserId, conversation, run, f.Token)).Lead);
            return overlay.Lead;
        }
        Assert.True(await Leads(f.Parent.ConversationId, f.Parent.Id));
        Assert.True(await Leads(f.Parent.ConversationId));
        Assert.False(await Leads((await f.Create("Shared part")).Conversation));
        Assert.False(await Leads((await rig.CreateIsolated("Isolated part")).Child.Conversation));
        // The run's own tool switches decide, as for its catalogue.
        await f.Execute("UPDATE runs SET disabled_tools='{subagent}' WHERE id=@run");
        Assert.False(await Leads(f.Parent.ConversationId, f.Parent.Id));
        await f.Execute("UPDATE runs SET disabled_tools='{exec}' WHERE id=@run");
        Assert.True(await Leads(f.Parent.ConversationId, f.Parent.Id));
    });

    [PostgreSqlFact]
    public Task ALeadsTurnStartsWithItsRuleAndItsTeamAndReportsEndWithBoth() => WithWorktrees(async (f, rig) =>
    {
        async Task<string?> Lines(bool lead = true) => (await SubagentStore.TeamStatusAsync(f.ConnectionString, f.Parent, lead, false, f.Token))?.Lines;
        Assert.Equal(CodingLead.TurnRule(), await Lines());
        Assert.Null(await Lines(lead: false));

        var shared = await f.Create("Survey");
        var (isolated, _) = await rig.CreateIsolated("Parser fix");
        Assert.Equal($"{CodingLead.TurnRule()}\nTeam now: Working: {shared.Handle}, {isolated.Handle}.", await Lines());

        // One reports while the other works: the report starts the lead's next run, whose input ends with the team and the rule.
        await rig.Work(isolated, "The parser is fixed.", ("parser.txt", "fixed\n"));
        await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
        var next = (await f.Activate(f.Parent.ConversationId))!;
        var input = (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", next.Id)))!;
        Assert.Contains("The parser is fixed.", input, StringComparison.Ordinal);
        Assert.EndsWith($"Handle relevant events together; do not merely acknowledge them.\nTeam now: Working: {shared.Handle}. " +
            $"Ended, not merged: {isolated.Handle}.\n{CodingLead.ReportRule}", input, StringComparison.Ordinal);
        // That run's status has the team too: a compaction during the run writes it anew, when the input's line is out of date.
        f.Parent = f.Parent with { Id = next.Id };
        await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@run");
        Assert.Equal($"{CodingLead.TurnRule()}\nTeam now: Working: {shared.Handle}. Ended, not merged: {isolated.Handle}.", await Lines());

        // A report that arrives while the lead works says the same.
        await f.Complete(shared, "Surveyed.");
        using (var signal = new ConversationWakeSignal())
        {
            var delivered = await new ConversationWakeStore(f.Configuration, signal).TryDeliverAtProviderBoundaryAsync(f.Parent, DateTime.UtcNow.AddSeconds(1), f.Token);
            Assert.NotNull(delivered);
        }
        var boundary = (string)(await f.Scalar(
            "SELECT content FROM messages WHERE run_id=@run AND content LIKE '%Surveyed.%' ORDER BY run_sequence DESC LIMIT 1"))!;
        Assert.EndsWith($"\nTeam now: nobody is working. Ended, not merged: {isolated.Handle}. Finished: {shared.Handle}.\n{CodingLead.ReportRule}",
            boundary, StringComparison.Ordinal);

        // The user's next turn starts with the rule again.
        await f.NextParentRun();
        Assert.StartsWith($"{CodingLead.TurnRule()}\nTeam now: nobody is working.", await Lines(), StringComparison.Ordinal);
    });

    // A subagent's status names its siblings, and reading the board or missing a handle lists them as they are then: siblings
    // are created one after the other, so the first one's status is written before the others exist.
    [PostgreSqlFact]
    public Task ASubagentKnowsItsSiblings() => WithSettings("max_depth=2", async f =>
    {
        static string[]? Siblings(string receipt)
        {
            using var document = JsonDocument.Parse(receipt);
            return document.RootElement.TryGetProperty("siblings", out var siblings) ? [.. siblings.EnumerateArray().Select(item => item.GetString()!)] : null;
        }
        var alpha = await f.Create("Alpha part");
        var alphaClaim = await f.Running(alpha);
        Assert.Null(await TeamLines(f, alphaClaim));
        Assert.Null(Siblings(await Board(f, alphaClaim)));

        var beta = await f.Create("Beta part");
        var gamma = await f.Create("Gamma part");
        await f.Complete(beta, "Done.");
        // Those at work first; the parent, and a sibling's own subagents, are not siblings.
        await f.Running(gamma);
        var gammaClaim = Below(f.Parent, gamma, delegates: true);
        var leaf = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, gammaClaim, await f.Tool(gammaClaim),
            "Leaf part", "Check one file.", f.Token);
        string[] expected = [$"{gamma.Handle}: Gamma part (working)", $"{beta.Handle}: Beta part (finished)"];
        Assert.Equal($"You are {alpha.Handle}. Your siblings: {string.Join("; ", expected)}.", await TeamLines(f, alphaClaim));
        Assert.Equal(expected, Siblings(await Board(f, alphaClaim)));
        Assert.Equal(expected, Siblings(await f.Send(alphaClaim, "gamma", "The schema moved.")));
        Assert.Null(Siblings(await f.Send(alphaClaim, gamma.Handle, "The schema moved.")));
        // The parent has its own list; a member without siblings has none.
        Assert.Null(Siblings(await Board(f, f.Parent)));
        Assert.Null(await TeamLines(f, Below(gammaClaim, new(leaf.RunId, leaf.ConversationId, leaf.Handle))));

        await f.Execute("UPDATE team_members SET retired_at=clock_timestamp() WHERE handle=@h", ("h", beta.Handle));
        Assert.Equal(expected[..1], Siblings(await Board(f, alphaClaim)));
    });

    // A title may hold line breaks and characters of two code units, and a status that exceeds its frame fails the run.
    [PostgreSqlFact]
    public Task ManySiblingsWithLongTitlesStayOneLineWithinTheStatusFrame() => WithStore(async f =>
    {
        var alpha = await f.Create("Alpha part");
        var alphaClaim = await f.Running(alpha);
        for (var index = 1; index < SubagentStore.MaximumListed; index++)
            await SubagentTestSupport.CreateAsync(f.Store, f.ConnectionString, f.Parent, await f.Tool(f.Parent),
                $"Part {index:D2}\n" + string.Concat(Enumerable.Repeat("\U0001F9E9", SubagentTools.MaxTitleCharacters - 8)), "Do it.", f.Token);
        for (var index = 0; index < SubagentStore.MaximumDigestPosts; index++) await Board(f, f.Parent, new string('x', 400));
        var lines = (await TeamLines(f, alphaClaim))!;
        Assert.Equal(1 + SubagentStore.MaximumDigestPosts, lines.Split('\n').Length);
        Assert.Contains(": Part 31 \U0001F9E9", lines, StringComparison.Ordinal);
        var status = RuntimeContextStatusService.WithTeam(new RuntimeContextStatusService().Create(1_000_000, 2_000_000,
            tools: HarnessToolCatalog.All), lines);
        Assert.InRange(status.Length, 1, RuntimeStatusFrames.MaximumContentLength);
    });

    [PostgreSqlFact]
    public Task ReportsOutsideCodingCarryNoLeadLines() => WithStore(async f =>
    {
        var child = await f.Create();
        await f.Complete(child, "Audited.");
        await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
        var next = (await f.Activate(f.Parent.ConversationId))!;
        Assert.EndsWith("Handle relevant events together; do not merely acknowledge them.",
            (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", next.Id)))!, StringComparison.Ordinal);
    });

    [PostgreSqlFact]
    public Task ALeadWorkingAloneIsRemindedAtGrowingIntervalsAndNotWhileASubagentWorks() => WithStore(async f =>
    {
        const int first = CodingLeadReminder.FirstAfter;
        var reminder = new CodingLeadReminder(f.ConnectionString, f.Parent, 0);
        // The run's notes in its window, as its context holds them.
        var notes = new List<ToolResultNoteKind> { ToolResultNoteKind.CpuPressure };
        void Deliver(int sequence)
        {
            reminder.Delivered(sequence);
            notes.Add(ToolResultNoteKind.LeadReminder);
        }
        Assert.Null(await reminder.ReadAsync(notes, first - 1, f.Token));
        Assert.Equal(CodingLead.Reminder(first), await reminder.ReadAsync(notes, first, f.Token));
        // Due until it was delivered; then after twice as many calls, then four times, then no more in this run.
        Assert.NotNull(await reminder.ReadAsync(notes, first + 1, f.Token));
        Deliver(first);
        Assert.Null(await reminder.ReadAsync(notes, 3 * first - 1, f.Token));
        Assert.NotNull(await reminder.ReadAsync(notes, 3 * first, f.Token));
        Deliver(3 * first);
        Assert.NotNull(await reminder.ReadAsync(notes, 7 * first, f.Token));
        Deliver(7 * first);
        Assert.Null(await reminder.ReadAsync(notes, 1000 * first, f.Token));

        notes.Clear();
        // Using the subagent tool, or a subagent at work when it falls due, starts the count again.
        reminder = new(f.ConnectionString, f.Parent, 0);
        reminder.Observe(ExecTool.Name, 5);
        reminder.Observe(SubagentTools.SubagentName, 10);
        Assert.Null(await reminder.ReadAsync(notes, first + 9, f.Token));
        var child = await f.Create();
        Assert.Null(await reminder.ReadAsync(notes, first + 10, f.Token));
        await f.Complete(child, "Done.");
        Assert.Null(await reminder.ReadAsync(notes, 2 * first + 9, f.Token));
        Assert.NotNull(await reminder.ReadAsync(notes, 2 * first + 10, f.Token));

        // The calls made beside a subagent that has ended by then do not count either.
        async Task<int> Calls(int count)
        {
            for (var index = 0; index < count; index++) await f.Tool(f.Parent, ExecTool.Name);
            return (int)(await f.Scalar("SELECT max(sequence) FROM tool_executions WHERE run_id=@run"))!;
        }
        child = await f.Create("Second part");
        reminder = new(f.ConnectionString, f.Parent, await Calls(0));
        await Calls(10);
        await f.Complete(child, "Done.");
        Assert.Null(await reminder.ReadAsync(notes, await Calls(first - 1), f.Token));
        Assert.Equal(CodingLead.Reminder(first), await reminder.ReadAsync(notes, await Calls(1), f.Token));
    });

    [PostgreSqlFact]
    public Task ReportsNameASubagentThatWaitsForTheLeadsReply() => WithWorktrees(async (f, rig) =>
    {
        var asking = await f.Create("Schema");
        var member = await f.Running(asking);
        await f.Send(member, "parent", "Which schema?");
        await f.Wait(member);
        await f.Complete(asking, "Waiting.");
        var other = await f.Create("Survey");
        await f.Complete(other, "Surveyed.");
        await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
        var next = (await f.Activate(f.Parent.ConversationId))!;
        Assert.EndsWith($"\nTeam now: Working: {asking.Handle}. Finished: {other.Handle}.\n" +
            $"Team: waiting for your reply: {asking.Handle} (answer with subagent send).\n{CodingLead.ReportRule}",
            (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", next.Id)))!, StringComparison.Ordinal);
    });

    [PostgreSqlFact]
    public Task ALongTeamLineKeepsTheSubagentsAtWork() => WithStore(async f =>
    {
        var ended = new List<string>();
        for (var index = 0; index < SubagentStore.MaximumListed; index++)
        {
            var child = await f.Create($"Part {index}");
            await f.Complete(child, "Done.");
            ended.Add(child.Handle);
        }
        await f.NextParentRun(); // A run creates at most 32.
        var working = await f.Create("Last part");
        await using var connection = await f.Open();
        var roster = await SubagentStore.RosterAsync(connection, null, f.Parent.ConversationId, f.Token);
        Assert.Equal([.. ended.Skip(1), working.Handle], roster.Select(member => member.Handle));
        Assert.True(roster[^1].Working);
    });
}
