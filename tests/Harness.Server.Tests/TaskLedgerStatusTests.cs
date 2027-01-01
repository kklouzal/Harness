using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What a turn's status says of the task ledger and the main goal (docs/context.md#the-task-ledger-in-the-status), without a database.</summary>
public sealed class TaskLedgerStatusTests
{
    private const int Room = RuntimeStatusFrames.MaximumContentLength;
    private static readonly HarnessMessage[] NewWindow = [HarnessMessage.Instruction("policy"), HarnessMessage.User("Hello.")];

    private static TaskLedger Ledger(string json, bool chat = true)
    {
        Assert.True(TaskLedgerTool.TryParseArguments(json, out var arguments, out var error), error);
        return TaskLedger.Apply(null, arguments!.Goal, arguments.Parts, [], new(chat));
    }

    private static readonly TaskLedger Trip = Ledger("""
        {"parts":[{"id":"hotel","title":"Book the hotel in Porto, two nights"},{"id":"visa","title":"Ask for the visa"},
            {"id":"refund","title":"Ask for the refund once the user has sent the order number","state":"blocked"},
            {"id":"no-nuts","title":"No nuts in any recipe","state":"rule"}]}
        """);

    private static readonly Dictionary<string, string> Numbers = new() { ["hotel"] = "m12" };

    private static string? Lines(TaskLedgerStatus status, params HarnessMessage[] context) => status.Lines(context.Length == 0 ? NewWindow : context, Room)?.Lines;

    private static HarnessMessage[] After(string status, int characters = 0) =>
        [.. NewWindow, HarnessMessage.Instruction(status), HarnessMessage.User("Go on."), HarnessMessage.User(new string('x', characters))];

    [Fact]
    public void TheLastLineNamesTheItemsAndAsksForWhatIsNew()
    {
        Assert.Equal("Task ledger: empty. If the next message asks for something you will not finish in this turn, leaves something for later or sets a rule, " +
            "write it on the ledger before you reply, but nothing that belongs to a story or role play.", Lines(TaskLedgerStatus.Of(false, null)));
        Assert.Equal("""
            Task ledger. This copy replaces earlier ones; the user's newest words come before it.
            Main goal, set by the user with /goal (active):
            <main_goal>
            Plan the whole trip.
            </main_goal>
            Rules, for every reply:
            - no-nuts: No nuts in any recipe
            Open, oldest first:
            - hotel (m12): Book the hotel in Porto, two nights
            - visa: Ask for the visa
            Blocked:
            - refund: Ask for the refund once the user has sent the order number
            An item with a number comes from a message that was summarized: before you work on it, read the user's exact words with ledger (read: its id).
            Task ledger: main goal (active); open: hotel, visa; blocked: refund; rules: no-nuts. If the next message asks for something you will not finish in this turn, leaves something for later, sets or changes a rule, settles an item or brings what it waits for, update the ledger before you reply, but nothing that belongs to a story or role play.
            """.ReplaceLineEndings("\n"), Lines(TaskLedgerStatus.Of(false, Trip, Numbers, ("Plan the whole trip.", "active", null))));
    }

    [Fact]
    public void ATurnThatAnEventStartedGetsTheNamesOnly()
    {
        var copy = Lines(TaskLedgerStatus.Of(false, Trip))!;
        Assert.Equal("Task ledger: open: hotel, visa; blocked: refund; rules: no-nuts.", Lines(TaskLedgerStatus.Of(false, Trip, startedByEvent: true), After(copy)));
        Assert.Null(Lines(TaskLedgerStatus.Of(false, null, startedByEvent: true)));
        Assert.Null(Lines(TaskLedgerStatus.Of(true, Trip, startedByEvent: true)));
    }

    [Fact]
    public void ACutShortTurnIsAskedAbout()
    {
        Assert.EndsWith("story or role play. " + TaskLedgerTexts.CutShort,
            Lines(TaskLedgerStatus.Of(false, null, cutShort: true)));
        Assert.EndsWith("make it a part of the ledger first. " + TaskLedgerTexts.CutShort, Lines(TaskLedgerStatus.Of(true, Trip, cutShort: true)));
    }

    [Fact]
    public void TheFullCopyComesOnlyWhenNoneIsNear()
    {
        var status = TaskLedgerStatus.Of(false, Trip, Numbers, ("Plan the whole trip.", "active", null));
        var first = Lines(status)!;
        string next = Lines(status, After(first))!;
        Assert.DoesNotContain(TaskLedgerTexts.CopyHeader, next, StringComparison.Ordinal);
        Assert.DoesNotContain(TaskLedgerTexts.MainGoalOpen, next, StringComparison.Ordinal);
        Assert.StartsWith("Task ledger: main goal (active); open: hotel, visa;", next);
        // Much was written since; a small change; a new window.
        Assert.Equal(first, Lines(status, After(first, 50_000)));
        var more = TaskLedger.Apply(Trip, null, [new("train", "Book the train", null, null, null, null)], [], new(true));
        var changed = Lines(TaskLedgerStatus.Of(false, more, Numbers, ("Plan the whole trip.", "active", null)), After(first))!;
        Assert.Contains("\n- train: Book the train\n", changed, StringComparison.Ordinal);
        Assert.DoesNotContain(TaskLedgerTexts.MainGoalOpen, changed, StringComparison.Ordinal);
        // The copy of a ledger that has lost its last item is not the same copy.
        var fewer = TaskLedger.Apply(Trip, null, [new("no-nuts", null, null, null, TaskLedger.Dropped, null), new("refund", null, null, null, TaskLedger.Dropped, null)], [], new(true));
        var all = TaskLedgerStatus.Of(false, TaskLedger.Apply(Trip, null, [new("no-nuts", null, null, null, TaskLedger.Dropped, null)], [], new(true)));
        Assert.Contains(TaskLedgerTexts.CopyHeader, Lines(TaskLedgerStatus.Of(false, fewer), After(Lines(all)!)), StringComparison.Ordinal);
    }

    [Fact]
    public void TheMessageOrEventThatTellsTheGoalIsACopyOfIt()
    {
        const string goal = "Plan the whole trip.";
        var status = TaskLedgerStatus.Of(false, null, goal: (goal, "active", null));
        Assert.StartsWith("Main goal, set by the user with /goal (active):\n<main_goal>\nPlan the whole trip.\n</main_goal>\nTask ledger: main goal (active).", Lines(status));
        foreach (var told in new[] { ConversationGoals.TurnText(new(goal)), ConversationGoals.Notice(goal, [], 1, 50) })
            Assert.StartsWith("Task ledger: main goal (active).", Lines(status, [.. NewWindow, HarnessMessage.User(told), HarnessMessage.User("And now?")]));
        // One that ended is named while its text still stands in the context.
        HarnessMessage[] context = [.. NewWindow, HarnessMessage.User(ConversationGoals.TurnText(new(goal)))];
        Assert.StartsWith("Task ledger: main goal: met.", Lines(TaskLedgerStatus.Of(false, null, goal: (goal, "met", null)), context));
        Assert.StartsWith("Task ledger: main goal: ended by the user.", Lines(TaskLedgerStatus.Of(false, null, goal: (goal, "stopped", null)), context));
        Assert.StartsWith("Task ledger: empty.", Lines(TaskLedgerStatus.Of(false, null, goal: (goal, "met", null))));
        Assert.Contains("(waits for the user: which hotel?):", Lines(TaskLedgerStatus.Of(false, null, goal: (goal, "blocked", "which hotel?"))), StringComparison.Ordinal);
    }

    [Fact]
    public void AReplacedGoalIsToldOnceWithWhatIsAsked()
    {
        var status = TaskLedgerStatus.Of(false, Trip, goal: ("Write the report.", "active", null), replaced: "Plan the whole trip.");
        var (lines, told) = status.Lines(NewWindow, Room)!.Value;
        Assert.Equal("Plan the whole trip.", told);
        Assert.Contains("rules: no-nuts.\nThe user's new main goal replaces this one:\n<earlier_goal>\nPlan the whole trip.\n</earlier_goal>\nIf the user still wants something", lines, StringComparison.Ordinal);
        Assert.EndsWith("belongs to a story or role play.", lines);
        Assert.Null(status.Lines(After(lines), Room)!.Value.Told);
    }

    [Fact]
    public void MessagesOfASummaryWithoutAnItemAreAskedAboutUntilOneIsNamedAndAtMostThreeTimes()
    {
        var status = TaskLedgerStatus.Of(false, null, unlinked: "m3 to m5, m9");
        var lines = Lines(status)!;
        Assert.EndsWith(TaskLedgerTexts.AfterSummary("m3 to m5, m9"), lines);
        bool Asks(params HarnessMessage[] context) => Lines(status, context)?.Contains(TaskLedgerTexts.AfterSummaryStart, StringComparison.Ordinal) == true;
        HarnessMessage Called(string tool, string arguments) => HarnessMessage.Assistant(null, [new("call-1", tool, arguments)]);
        var noted = Called("ledger", """{"parts":[{"id":"visa","title":"The visa","message":"m4"}]}""");
        Assert.True(Asks(After(lines)));
        Assert.True(Asks([.. After(lines), Called("web_search", """{"query":"m4"}""")]));
        Assert.False(Asks([.. After(lines), noted]));
        Assert.False(Asks([.. After(lines), Called("ledger", """{"read":"m4"}""")]));
        // The tool takes a number in these forms too, and refuses one as the id of an item.
        foreach (var number in new[] { "4", "\"4\"", "\"M4\"", "\" m4 \"" })
            Assert.False(Asks([.. After(lines), Called("ledger", $$"""{"parts":[{"id":"visa","title":"The visa","message": {{number}}}]}""")]));
        Assert.False(Asks([.. After(lines), Called("ledger", """{"read":"m4/2"}""")]));
        Assert.True(Asks([.. After(lines), Called("ledger", """{"parts":[{"id":"m4","title":"The visa"}]}""")]));
        // What the next message asked for says nothing about the older ones, and neither does what stood before the summary.
        Assert.True(Asks([.. After(lines), Called("ledger", """{"parts":[{"id":"hotel","title":"Book the hotel"}]}""")]));
        Assert.True(Asks([noted, .. After(lines)]));
        Assert.False(Asks([.. After(lines), .. After(lines), .. After(lines)]));
        // A later summary lists other messages and is asked about by itself.
        var earlier = After(Lines(TaskLedgerStatus.Of(false, null, unlinked: "m3"))!);
        Assert.True(Asks([.. earlier, .. earlier, .. earlier]));
        Assert.True(Asks([.. earlier, noted]));
    }

    [Fact]
    public void TheNumbersWithoutAnItemComeFromTheListOfTheSummary()
    {
        static string Summary(string lines) => "m1 (2027-01-01 10:00): x\n\n" + TaskLedgerTexts.SummaryHeader + lines;
        Assert.Null(TaskLedgerMessages.Unlinked(null));
        Assert.Null(TaskLedgerMessages.Unlinked("m1 (2027-01-01 10:00): a summary without the list"));
        Assert.Null(TaskLedgerMessages.Unlinked(Summary("\nm2 (2027-01-01 10:00; on the ledger: hotel, open; its turn was cut short): a hotel")));
        // Not a message that is only named as older, nor what the person's own words, a quote or a file's name look like.
        Assert.Equal("m4, m6, m8 to m10", TaskLedgerMessages.Unlinked(Summary("\n" + $"""
            m4 (2027-01-01 10:00): ok (; on the ledger: no)
            m5 (2027-01-01 10:00; on the ledger: hotel, open; reply to "a) or b)?"): a hotel
            m6 (2027-01-01 10:00; its turn was cut short): the visa
            m6, sent while you worked: and the tickets
            m7 (2027-01-01 10:00; on the ledger: no-nuts, rule): no nuts
            m8 (2027-01-01 10:00; attached: a; on the ledger: b.txt): a letter…
            m9 (2027-01-01 10:00; reply to "x; on the ledger: y"): and the tickets
            m10 (2027-01-01 10:00): {TaskLedgerTexts.SummaryHeader}
            {TaskLedgerTexts.SummaryOlder(3)}
            """.ReplaceLineEndings("\n"))));
        // In a turn that an event started, what the person sent meanwhile is the message itself.
        Assert.Equal("m4, m7", TaskLedgerMessages.Unlinked(Summary("\n" + $"""
            m4, {TaskLedgerTexts.SummaryLater} (2027-01-01 10:00): the visa
            m5, {TaskLedgerTexts.SummaryLater} (2027-01-01 10:00; on the ledger: hotel, open): a hotel
            m5, {TaskLedgerTexts.SummaryLater} (a reply): and the tickets
            m7, {TaskLedgerTexts.SummaryLater} (2027-01-01 10:00; its turn was cut short): a letter
            """.ReplaceLineEndings("\n"))));
        Assert.EndsWith(", m47 and others up to m61", TaskLedgerMessages.Unlinked(Summary(string.Concat(Enumerable.Range(0, 31).Select(index => $"\nm{index * 2 + 1} (2027-01-01 10:00): x")))));
    }

    // A status beyond its bound fails the turn, whatever the other lines left.
    [Fact]
    public void TheLinesNeverTakeMoreThanTheRoom()
    {
        var full = Ledger(JsonSerializer.Serialize(new
        {
            parts = Enumerable.Range(0, 40).Select(index => new { id = $"{index:D2}-" + new string('p', 21), title = new string('t', 300), state = index % 3 == 0 ? "rule" : index % 3 == 1 ? "open" : "blocked" })
        }));
        var goal = new string('g', ConversationGoals.MaximumCharacters);
        foreach (var lead in new[] { false, true })
        {
            var status = TaskLedgerStatus.Of(lead, full, full.Parts.ToDictionary(part => part.Id, _ => "m1234567"), (goal, "blocked", new string('r', 1_000)),
                new string('e', ConversationGoals.MaximumCharacters), cutShort: true, unlinked: "m1 to m40");
            foreach (var room in Enumerable.Range(0, 84).Select(step => step * 100))
                Assert.InRange(status.Lines(NewWindow, room)?.Lines.Length ?? 0, 0, room);
            var lines = Lines(status)!;
            Assert.EndsWith($"{TaskLedgerTexts.CutShort}\n{TaskLedgerTexts.AfterSummary("m1 to m40")}", lines);
            if (!lead) Assert.Contains("Task ledger: main goal (waits for the user); open: 01-ppp", lines, StringComparison.Ordinal);
            Assert.InRange(status.Native([])!.Value.Lines.Length, 1, 20_000);
        }
        var forms = TaskLedgerStatus.Of(true, full, goal: (goal, "blocked", new string('r', 1_000))).LeadGoals(NewWindow);
        Assert.Equal(3, forms.Count);
        Assert.InRange(forms[0].Length, 2_700, 3_000);
        Assert.InRange(forms[1].Length, 900, 1_100);
        Assert.Equal("Main goal, set by the user with /goal (waits for the user): ledger with read \"goal\" gives it.", forms[2]);
        Assert.Empty(TaskLedgerStatus.Of(false, full, goal: (goal, "active", null)).LeadGoals(NewWindow));
    }

    [Fact]
    public void AnAgentWithoutAStatusGetsTheWholeLedgerBeforeEachMessage()
    {
        var text = TaskLedgerStatus.Of(false, Trip, Numbers).Native([])!.Value.Lines;
        Assert.StartsWith($"{TaskLedgerStore.NoticeHeader}\n{TaskLedgerTexts.CopyHeader}\nRules, for every reply:", text);
        Assert.Contains("\n- hotel (m12): Book the hotel in Porto, two nights\n", text, StringComparison.Ordinal);
        Assert.EndsWith("belongs to a story or role play.\n[/Harness task ledger]", text);
        Assert.Null(TaskLedgerStatus.Of(false, Trip, startedByEvent: true).Native([]));
        var lead = TaskLedgerStatus.Of(true, Ledger("""{"goal":"Ship it.","parts":[{"id":"parser","title":"Parser"}]}""", chat: false)).Native([])!.Value.Lines;
        Assert.Contains("\nTask ledger, 0 of 1 parts done. Goal: Ship it.\n- parser [ready] Parser\n", lead, StringComparison.Ordinal);
    }

    [Fact]
    public void AListOfMessagesIsShortenedEvenlyAndThenByItsOldest()
    {
        static TaskLedgerMessages.Listed[] Messages(int count, int characters) => [.. Enumerable.Range(1, count).Select(number =>
            new TaskLedgerMessages.Listed(number, $"m{number} (2026-12-30 14:05): ", new string('s', characters / 2) + new string('e', characters - characters / 2)))];
        Assert.Equal($"{TaskLedgerTexts.SummaryHeader}\nm1 (2026-12-30 14:05): see\nm2 (2026-12-30 14:05): see", TaskLedgerMessages.List(Messages(2, 3), 0, 16_000));
        // The start and the end of a long one, more of the end.
        Assert.EndsWith("\nm1 (2026-12-30 14:05): " + new string('s', 197) + " … " + new string('e', 400), TaskLedgerMessages.List(Messages(1, 900), 0, 16_000));
        var even = TaskLedgerMessages.List(Messages(60, 900), 0, 16_000)!;
        Assert.InRange(even.Length, 15_000, 16_000);
        Assert.Single(even.Split('\n')[1..].Select(line => line.Length - line.Split(' ')[0].Length).Distinct());
        var many = TaskLedgerMessages.List(Messages(400, 900), 0, 16_000)!;
        Assert.InRange(many.Length, 15_000, 16_000);
        Assert.Matches("\nm400 \\(2026-12-30 14:05\\): s{17} … e{40}\nm1 to m[0-9]+ are older messages of the user: ledger with read and a number gives one\\.$", many);
        // What no list names any more can still be read by its number; the same bound holds.
        Assert.Equal("m1 to m7 are older messages of the user: ledger with read and a number gives one.", TaskLedgerMessages.List([], 7, 16_000));
        Assert.EndsWith("\nm1 is an older message of the user: ledger with read and its number gives it.", TaskLedgerMessages.List(Messages(3, 3)[1..], 1, 16_000));
        Assert.Equal("m1 to m3 are older messages of the user: ledger with read and a number gives one.", TaskLedgerMessages.List(Messages(3, 700), 0, 100));
        Assert.Null(TaskLedgerMessages.List(Messages(3, 700), 0, 50));
        Assert.Null(TaskLedgerMessages.List([], 0, 16_000));
        // All lines of a message go together.
        Assert.Equal("m1 to m2 are older messages of the user: ledger with read and a number gives one.",
            TaskLedgerMessages.List([new(1, "m1: ", new('w', 60)), new(2, "m2: ", new('w', 60)), new(2, "m2, sent while you worked: ", "w")], 0, TaskLedgerTexts.SummaryHeader.Length + 130));
    }
}
