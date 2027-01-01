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
        Assert.Equal("Task ledger: empty. If the next message asks for something you will not finish in this turn, or sets a rule for later, " +
            "write it on the ledger before you reply.", Lines(TaskLedgerStatus.Of(false, null)));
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
            Task ledger: main goal (active); open: hotel, visa; blocked: refund; rules: no-nuts. If the next message asks for something you will not finish in this turn, sets or changes a rule, or settles an item, update the ledger before you reply.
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
        Assert.EndsWith("before you reply. The turn before this one was cut short: if the user still wants what they asked for there, it belongs on the ledger too.",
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
        Assert.EndsWith("update the ledger before you reply.", lines);
        Assert.Null(status.Lines(After(lines), Room)!.Value.Told);
    }

    [Fact]
    public void MessagesOfASummaryWithoutAnItemAreAskedAboutUntilTheLedgerIsCalledAndAtMostThreeTimes()
    {
        var status = TaskLedgerStatus.Of(false, null, unlinked: "m3 to m5, m9");
        var lines = Lines(status)!;
        Assert.EndsWith(TaskLedgerTexts.AfterSummary("m3 to m5, m9"), lines);
        bool Asks(params HarnessMessage[] context) => Lines(status, context)?.Contains(TaskLedgerTexts.AfterSummaryStart, StringComparison.Ordinal) == true;
        HarnessMessage Called(string tool) => HarnessMessage.Assistant(null, [new("call-1", tool, "{}")]);
        Assert.True(Asks(After(lines)));
        Assert.True(Asks([.. After(lines), Called("web_search")]));
        Assert.False(Asks([.. After(lines), Called("ledger")]));
        // A call in the turns that the summary kept settles nothing.
        Assert.True(Asks([Called("ledger"), .. After(lines)]));
        Assert.False(Asks([.. After(lines), .. After(lines), .. After(lines)]));
    }

    [Fact]
    public void TheNumbersWithoutAnItemComeFromTheListOfTheSummary()
    {
        static string Summary(string lines) => "m1 (said before): x\n\n" + TaskLedgerTexts.SummaryHeader + lines;
        Assert.Null(TaskLedgerMessages.Unlinked(null));
        Assert.Null(TaskLedgerMessages.Unlinked("m1 (2027-01-01 10:00): a summary without the list"));
        Assert.Null(TaskLedgerMessages.Unlinked(Summary("\nm2 (2027-01-01 10:00; on the ledger: hotel, open; its turn was cut short): a hotel")));
        Assert.Equal("m1 to m4, m6, m8 to m9", TaskLedgerMessages.Unlinked(Summary("""

            m1 to m3: read them with ledger.
            m4 (2027-01-01 10:00): ok (; on the ledger: no)
            m5 (2027-01-01 10:00; on the ledger: hotel, open): a hotel
            m6 (2027-01-01 10:00; its turn was cut short): the visa
            m7 (2027-01-01 10:00; on the ledger: no-nuts, rule): no nuts
            m8 (2027-01-01 10:00): a letter…
            m9 (2027-01-01 10:00): and the tickets
            """.ReplaceLineEndings("\n"))));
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
            Assert.EndsWith(TaskLedgerTexts.CutShort, lines);
            if (!lead) Assert.Contains("Task ledger: main goal (waits for the user); open: 01-ppp", lines, StringComparison.Ordinal);
            Assert.InRange(status.Native([])!.Value.Lines.Length, 1, 20_000);
        }
        Assert.InRange(TaskLedgerStatus.Of(true, full, goal: (goal, "active", null)).LeadGoal(NewWindow)!.Length, 2_400, 2_700);
    }

    [Fact]
    public void AnAgentWithoutAStatusGetsTheWholeLedgerBeforeEachMessage()
    {
        var text = TaskLedgerStatus.Of(false, Trip, Numbers).Native([])!.Value.Lines;
        Assert.StartsWith($"{TaskLedgerStore.NoticeHeader}\n{TaskLedgerTexts.CopyHeader}\nRules, for every reply:", text);
        Assert.Contains("\n- hotel (m12): Book the hotel in Porto, two nights\n", text, StringComparison.Ordinal);
        Assert.EndsWith("update the ledger before you reply.\n[/Harness task ledger]", text);
        Assert.Null(TaskLedgerStatus.Of(false, Trip, startedByEvent: true).Native([]));
        var lead = TaskLedgerStatus.Of(true, Ledger("""{"goal":"Ship it.","parts":[{"id":"parser","title":"Parser"}]}""", chat: false)).Native([])!.Value.Lines;
        Assert.Contains("\nTask ledger, 0 of 1 parts done. Goal: Ship it.\n- parser [ready] Parser\n", lead, StringComparison.Ordinal);
    }

    [Fact]
    public void AListOfMessagesIsShortenedEvenlyAndThenByItsOldest()
    {
        static (int, string, string, bool)[] Messages(int count, int characters) =>
            [.. Enumerable.Range(1, count).Select(number => (number, $"m{number} (2026-12-30 14:05): ", new string('w', characters), false))];
        Assert.Equal($"{TaskLedgerTexts.SummaryHeader}\nm1 (2026-12-30 14:05): www\nm2 (2026-12-30 14:05): www", TaskLedgerMessages.List(Messages(2, 3), 16_000));
        Assert.Contains("\nm1 (2026-12-30 14:05): " + new string('w', 600) + "…", TaskLedgerMessages.List(Messages(1, 700), 16_000), StringComparison.Ordinal);
        var even = TaskLedgerMessages.List(Messages(60, 700), 16_000)!;
        Assert.InRange(even.Length, 15_000, 16_000);
        Assert.Single(even.Split('\n')[1..].Select(line => line.Length - line.Split(' ')[0].Length).Distinct());
        var many = TaskLedgerMessages.List(Messages(400, 700), 16_000)!;
        Assert.InRange(many.Length, 15_000, 16_000);
        Assert.Matches("^m1 to m[0-9]+: read them with ledger\\.$", many.Split('\n')[1]);
        Assert.Contains("\nm400 (2026-12-30 14:05): " + new string('w', 60) + "…", many, StringComparison.Ordinal);
        Assert.Null(TaskLedgerMessages.List(Messages(3, 700), 100));
    }
}
