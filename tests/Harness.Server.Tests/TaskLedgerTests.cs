using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>The task ledger's rules without a database (docs/coding.md#the-task-ledger); with one: SubagentStoreTests.</summary>
public sealed class TaskLedgerTests
{
    private static readonly IReadOnlyList<SubagentStore.RosterMember> Nobody = [];

    private static SubagentStore.RosterMember Member(string handle, string state, bool unmerged = false) => new(handle, state, unmerged);

    private static TaskLedgerTool.Arguments Parse(string json)
    {
        Assert.True(TaskLedgerTool.TryParseArguments(json, out var arguments, out var error), error);
        return arguments!;
    }

    private static TaskLedger Apply(TaskLedger? ledger, string json, IReadOnlyList<SubagentStore.RosterMember>? team = null)
    {
        var arguments = Parse(json);
        return TaskLedger.Parse(TaskLedger.Apply(ledger, arguments.Goal, arguments.Parts, team ?? Nobody).Serialize());
    }

    private static string Refusal(TaskLedger? ledger, string json, IReadOnlyList<SubagentStore.RosterMember>? team = null)
    {
        var message = Assert.Throws<InvalidOperationException>(() => Apply(ledger, json, team)).Message;
        Assert.EndsWith(" Nothing was changed.", message);
        return message;
    }

    private static TaskLedger Three() => Apply(null, """
        {"goal":"Ship the importer; all tests pass.","parts":[
            {"id":"parser","title":"Read the file format","done_when":"every sample parses"},
            {"id":"store","title":"Save the entries"},
            {"id":"report","title":"Monthly report","after":["parser","store"]}]}
        """);

    private static string States(TaskLedger ledger, params SubagentStore.RosterMember[] team) =>
        string.Join(' ', ledger.Parts.Select(part => $"{part.Id}:{ledger.StateOf(part, team)}"));

    [Fact]
    public void AChangeTouchesOnlyWhatItNames()
    {
        var ledger = Three();
        Assert.Equal("parser:ready store:ready report:waiting", States(ledger));
        ledger = Apply(ledger, """{"parts":[{"id":" Parser ","state":"done"},{"id":"cli","title":"Command\n\u0000\u001b line"},{"id":"store","note":"SQLite"}]}""");
        Assert.Equal("Ship the importer; all tests pass.", ledger.Goal);
        Assert.Equal("parser:done store:ready report:waiting cli:ready", States(ledger));
        Assert.Equal(("every sample parses", "SQLite", "Command line"), (ledger.Parts[0].DoneWhen, ledger.Parts[1].Note, ledger.Parts[3].Title));
        // An empty text or list clears; a dropped part no longer holds up others.
        ledger = Apply(ledger, """{"goal":"Ship it.","parts":[{"id":"parser","done_when":""},{"id":"store","state":"dropped","note":null}]}""");
        Assert.Equal(("Ship it.", null, "SQLite"), (ledger.Goal, ledger.Parts[0].DoneWhen, ledger.Parts[1].Note));
        Assert.Equal("parser:done store:dropped report:ready cli:ready", States(ledger));
        Assert.Equal("parser:done store:dropped report:ready cli:ready", States(Apply(ledger, """{"parts":[{"id":"report","after":[]}]}""")));
    }

    [Fact]
    public void ANewGoalStartsAnewOnlyWhenNothingIsLeft()
    {
        const string next = """{"goal":"Add a web page.","parts":[{"id":"page","title":"The page"}]}""";
        Assert.Equal("parser:ready store:ready report:waiting page:ready", States(Apply(Three(), next)));
        var finished = Apply(Three(), """{"parts":[{"id":"parser","state":"done"},{"id":"store","state":"done"},{"id":"report","state":"dropped"}]}""");
        Assert.Equal("page:ready", States(Apply(finished, next)));
        // The same goal, no goal, or only known parts change the ledger at hand.
        Assert.Equal(4, Apply(finished, """{"parts":[{"id":"page","title":"The page"}]}""").Parts.Count);
        Assert.Equal(4, Apply(finished, """{"goal":"Ship the importer; all tests pass.","parts":[{"id":"page","title":"The page"}]}""").Parts.Count);
        Assert.Equal(3, Apply(finished, """{"goal":"Ship the importer.","parts":[{"id":"report","state":"open"}]}""").Parts.Count);
        Assert.StartsWith("Task ledger: finished, 2 of 2 parts done. The goal was: Ship the importer; all tests pass.", finished.Describe(Nobody));
        Assert.InRange((finished with { Goal = new string('g', TaskLedger.MaximumGoalCharacters) }).Describe(Nobody).Length, 1, 260);
    }

    // What a user asks for beside the task, or before there is one, must not fail for want of a goal.
    [Fact]
    public void ALedgerCanStartWithoutAGoalAndGetOneLater()
    {
        var ledger = Apply(null, """{"parts":[{"id":"docs","title":"Rewrite the docs","state":"blocked","note":"later, when they say so"}]}""");
        Assert.Equal(("", "docs:blocked"), (ledger.Goal, States(ledger)));
        Assert.StartsWith("Task ledger, 0 of 1 parts done.\n- docs [blocked] Rewrite the docs", ledger.Describe(Nobody), StringComparison.Ordinal);
        ledger = Apply(ledger, """{"goal":"Ship it.","parts":[{"id":"parser","title":"Parser"}]}""");
        Assert.Equal(("Ship it.", "docs:blocked parser:ready"), (ledger.Goal, States(ledger)));
    }

    [Fact]
    public void AnImpossibleOrUntrueChangeIsRefusedWithItsReason()
    {
        Assert.StartsWith("A ledger needs parts", Refusal(null, """{"goal":"Ship it."}"""));
        var ledger = Three();
        Assert.StartsWith("There is no part \"pages\"; a new one needs a title. The parts are parser, store, report.",
            Refusal(ledger, """{"parts":[{"id":"pages","state":"done"}]}"""));
        Assert.StartsWith("report comes after \"cli\", which is not a part.", Refusal(ledger, """{"parts":[{"id":"report","after":["cli"]}]}"""));
        Assert.StartsWith("parser cannot come after itself.", Refusal(ledger, """{"parts":[{"id":"parser","after":["parser"]}]}"""));
        Assert.StartsWith("These parts wait for each other: parser after report after parser.", Refusal(ledger, """{"parts":[{"id":"parser","after":["report"]}]}"""));
        Assert.StartsWith("store is blocked: say in its note", Refusal(ledger, """{"parts":[{"id":"store","state":"blocked"}]}"""));

        // Done is refused while the part's own subagent works or its branch is not merged.
        ledger = ledger.Assign("parser", null, ["parser-1"], 2)!.Value.Ledger;
        const string done = """{"parts":[{"id":"parser","state":"done"}]}""";
        Assert.StartsWith("parser is not done: parser-1 is still working on it.", Refusal(ledger, done, [Member("parser-1", "running")]));
        Assert.StartsWith("parser is not done: the work of parser-1 is not merged.", Refusal(ledger, done, [Member("parser-1", "finished", unmerged: true)]));
        Assert.Equal(TaskLedger.Done, Apply(ledger, done, [Member("parser-1", "finished")]).Parts[0].State);
        Assert.Equal(TaskLedger.Done, Apply(ledger, done).Parts[0].State);
        // Retired with its branch parked: only the user can delete that, so it holds up nothing.
        Assert.Equal(TaskLedger.Done, Apply(ledger, done, [Member("parser-1", "retired", unmerged: true)]).Parts[0].State);
    }

    [Fact]
    public void ADonePartStaysDoneWhateverItsSubagentDoesNext()
    {
        var ledger = Apply(Three().Assign("parser", null, ["parser-1"], 2)!.Value.Ledger, """{"parts":[{"id":"parser","state":"done"}]}""");
        SubagentStore.RosterMember[] team = [Member("parser-1", "running", unmerged: true)];
        // A lead that writes the whole list again, or adds a note.
        ledger = Apply(ledger, """{"parts":[{"id":"parser","state":"done"},{"id":"store","state":"done"}]}""", team);
        Assert.Equal("As planned", Apply(ledger, """{"parts":[{"id":"parser","note":"As planned"}]}""", team).Parts[0].Note);
        // Opened again it must be true again.
        ledger = Apply(ledger, """{"parts":[{"id":"parser","state":"open"}]}""", team);
        Assert.StartsWith("parser is not done: parser-1 is still working on it.", Refusal(ledger, """{"parts":[{"id":"parser","state":"done"}]}""", team));
    }

    [Fact]
    public void AnOpenPartsStateFollowsItsSubagents()
    {
        var ledger = Three().Assign("parser", null, ["parser-1"], 2)!.Value.Ledger;
        Assert.Equal("parser:working store:ready report:waiting", States(ledger, Member("parser-1", "waiting")));
        Assert.Equal("parser:unmerged store:ready report:waiting", States(ledger, Member("parser-1", "finished", unmerged: true)));
        Assert.Equal("parser:ended store:ready report:waiting", States(ledger, Member("parser-1", "failed")));
        Assert.Equal("parser:unmerged store:ready report:waiting", States(ledger, Member("parser-1", "retired", unmerged: true)));
        // Retired with nothing to merge: no longer in the roster.
        Assert.Equal("parser:ended store:ready report:waiting", States(ledger));
        // A subagent given the next part works on that one; the first waits for the lead's judgement.
        ledger = ledger.Assign("store", null, ["parser-1"], 3)!.Value.Ledger;
        Assert.Equal("parser:ended store:working report:waiting", States(ledger, Member("parser-1", "running")));
        Assert.Equal(TaskLedger.Done, Apply(ledger, """{"parts":[{"id":"parser","state":"done"}]}""", [Member("parser-1", "running")]).Parts[0].State);
        // Given back, and a done part given to somebody is open again.
        ledger = Apply(ledger, """{"parts":[{"id":"parser","state":"done"}]}""");
        ledger = ledger.Assign("parser", null, ["parser-1"], 5)!.Value.Ledger;
        Assert.Equal("parser:working store:ended report:waiting", States(ledger, Member("parser-1", "running")));
        Assert.Single(ledger.Parts[0].Agents);
        Assert.Equal(["store (ended, to check)"], ledger.Actionable([Member("parser-1", "running")]));
        Assert.Equal(["parser (ended, not merged)", "store (ended, not merged)"], ledger.Actionable([Member("parser-1", "finished", unmerged: true)]));
    }

    [Fact]
    public void ANewSubagentsTitleFindsItsPart()
    {
        var ledger = Three();
        Assert.Equal("store", ledger.Assign(null, "save the entries", ["a-1"], 2)!.Value.Part);
        Assert.Equal("parser", ledger.Assign(null, "Parser", ["a-1"], 2)!.Value.Part);
        Assert.Null(ledger.Assign(null, "Review everything", ["a-1"], 2));
        // Only a part nobody has yet: a second subagent for it is named.
        Assert.Null(ledger.Assign("parser", null, ["a-1"], 2)!.Value.Ledger.Assign(null, "Parser", ["b-2"], 3));
        Assert.StartsWith("There is no part \"tests\" in the ledger. Its open parts are parser, store, report.",
            Assert.Throws<InvalidOperationException>(() => ledger.Assign("tests", "Parser", ["a-1"], 2)).Message);
    }

    [Fact]
    public void ItReadsAsLinesWithWhatMattersNow()
    {
        var ledger = Three().Assign("parser", null, ["parser-1"], 2)!.Value.Ledger;
        ledger = Apply(ledger, """{"parts":[{"id":"host","title":"Choose a host","state":"blocked","note":"Which server may it use?"},{"id":"old","title":"Old","state":"dropped"}]}""");
        SubagentStore.RosterMember[] team = [Member("parser-1", "finished", unmerged: true)];
        Assert.Equal("""
            Task ledger, 0 of 4 parts done. Goal: Ship the importer; all tests pass.
            Dropped: old.
            - parser [ended, not merged: parser-1] Read the file format; done when: every sample parses
            - store [ready] Save the entries
            - report [waits for parser, store] Monthly report
            - host [blocked] Choose a host; note: Which server may it use?
            """.ReplaceLineEndings("\n"), ledger.Describe(team));
        Assert.Equal("Ledger: 0 of 4 parts done. Ready to start: store. Ended, not merged: parser. Waiting for others: report. Blocked: host.", ledger.Summary(team));
        Assert.Equal(1, Apply(ledger, """{"parts":[{"id":"old","state":"open"}]}""").ClosedParts);
        Assert.Equal(2, ledger.ClosedParts);
        // A subagent that failed is not at work beside the one that replaced it, nor is one that went on to another part.
        ledger = ledger.Assign("parser", null, ["parser-2", "parser-3"], 4)!.Value.Ledger.Assign("store", null, ["parser-3"], 5)!.Value.Ledger;
        team = [Member("parser-1", "failed"), Member("parser-2", "running"), Member("parser-3", "running")];
        Assert.Contains("\n- parser [working: parser-2] Read", ledger.Describe(team), StringComparison.Ordinal);
        Assert.Contains("\n- parser [ended, not merged: parser-2] Read",
            ledger.Describe([team[0], Member("parser-2", "finished", unmerged: true), team[2]]), StringComparison.Ordinal);
    }

    [Fact]
    public void ALargeLedgerIsShortenedToFitTheStatus()
    {
        var text = new string('x', TaskLedger.MaximumTextCharacters);
        TaskLedger Full(int idCharacters) => Apply(null, JsonSerializer.Serialize(new
        {
            goal = new string('g', TaskLedger.MaximumGoalCharacters),
            parts = Enumerable.Range(0, TaskLedger.MaximumParts).Select(index => new
            {
                id = $"{index:D2}-" + new string('p', idCharacters - 3),
                title = new string('t', TaskLedger.MaximumTitleCharacters),
                done_when = text,
                note = text,
                after = index < 2 ? [] : new[] { "00-" + new string('p', idCharacters - 3) }
            })
        }));
        // Details of the waiting parts go first.
        var ledger = Full(8);
        var shown = ledger.Describe(Nobody);
        Assert.InRange(shown.Length, 1, TaskLedger.MaximumDescribedCharacters);
        Assert.Contains("[ready] ttt", shown, StringComparison.Ordinal);
        Assert.EndsWith("]\n(Shortened: ledger without arguments shows everything.)", shown);
        Assert.True(ledger.Describe(Nobody, int.MaxValue).Length > 20_000);
        // All forty at work, each with a subagent of the longest handle: ids and handles only, and still within the bound.
        ledger = Full(TaskLedger.MaximumIdCharacters);
        var team = new List<SubagentStore.RosterMember>();
        for (var index = 0; index < TaskLedger.MaximumParts; index++)
        {
            team.Add(Member($"h{new string('a', SubagentSchema.MaximumHandleCharacters - 3)}{index:D2}", "running"));
            ledger = ledger.Assign(ledger.Parts[index].Id, null, [team[^1].Handle], index + 2)!.Value.Ledger;
        }
        shown = ledger.Describe(team);
        Assert.InRange(shown.Length, 1, TaskLedger.MaximumDescribedCharacters);
        Assert.DoesNotContain("ttt", shown, StringComparison.Ordinal);
        Assert.Equal(TaskLedger.MaximumParts, shown.Split("[working: ").Length - 1);
        Assert.InRange(TaskLedgerStore.Notice(ledger.Actionable(Nobody), 3, 20).Length, 1, ConversationWakeStore.MaximumContentCharacters);
        // Each part after all before it: the lists alone are too long, so the ids are left.
        ledger = Apply(Full(TaskLedger.MaximumIdCharacters), JsonSerializer.Serialize(new
        {
            parts = ledger.Parts.Select((part, index) => new { id = part.Id, after = ledger.Parts.Take(index).Select(other => other.Id) })
        }));
        shown = ledger.Describe(Nobody);
        Assert.InRange(shown.Length, 1, TaskLedger.MaximumDescribedCharacters);
        Assert.StartsWith("Task ledger. Goal: ggg", shown);
        Assert.Contains($"\nLedger: 0 of 40 parts done. Ready to start: {ledger.Parts[0].Id}. Waiting for others: {ledger.Parts[1].Id}, ", shown, StringComparison.Ordinal);
        Assert.EndsWith($"{ledger.Parts[^1].Id}.\n(Shortened: ledger without arguments shows everything.)", shown);
    }

    [Fact]
    public void ALedgerFromBeforeReadsAndIsWrittenAsItWas()
    {
        const string stored = """{"goal":"Ship it.","parts":[{"id":"parser","title":"Parser","doneWhen":null,"after":[],"state":"done","note":null,"agents":[{"handle":"a-1","revision":2}]},{"id":"store","title":"Store","doneWhen":"it saves","after":["parser"],"state":"open","note":null,"agents":[]}]}""";
        var ledger = TaskLedger.Parse(stored);
        Assert.Equal(stored, ledger.Serialize());
        Assert.Equal(1, ledger.ClosedParts);
        ledger = Apply(ledger, """{"parts":[{"id":"store","state":"done"}]}""");
        // What was closed before the order was kept is the oldest.
        Assert.Equal(["parser", "store"], ledger.ClosedList.Select(part => part.Id));
    }

    private static readonly TaskLedger.Origin Chat = new(Chat: true);

    private static TaskLedger InChat(TaskLedger? ledger, string json, Guid? message = null)
    {
        var arguments = Parse(json);
        return TaskLedger.Parse(TaskLedger.Apply(ledger, null, arguments.Parts, Nobody, Chat with { Message = message }).Serialize());
    }

    private static string Items(int first, int count, string? state = null) => JsonSerializer.Serialize(new
    {
        parts = Enumerable.Range(first, count).Select(index => new { id = $"wish-{index:D3}", title = $"Wish {index} for the garden", state })
    });

    [Fact]
    public void AnOpenRequestIsNeverRefusedOrPushedOut()
    {
        var ledger = InChat(InChat(null, Items(0, 30)), Items(30, 30));
        Assert.Equal(60, ledger.NotClosed);
        // The newest forty of what is closed stay in the list; the others stay counted, so that progress does not go back.
        for (var index = 100; index < 160; index++)
        {
            ledger = InChat(ledger, Items(index, 1, "done"));
            Assert.Equal(index - 99, ledger.ClosedParts);
        }
        Assert.Equal((60, 100, 20), (ledger.NotClosed, ledger.Parts.Count, ledger.Earlier));
        Assert.Equal("wish-120", ledger.ClosedList.First().Id);
        // All are visible: in full where they fit, else by name, else counted.
        var whole = ledger.DescribeChat(TaskLedgerStatus.NoNumbers);
        for (var index = 0; index < 60; index++) Assert.Contains($"\n- wish-{index:D3}: Wish {index} for the garden\n", whole, StringComparison.Ordinal);
        Assert.Contains("\nDone, newest last:\n- wish-120: Wish 120 for the garden\n", whole, StringComparison.Ordinal);
        Assert.EndsWith("\nClosed before these: 20.", whole);
        var shortened = ledger.Items(TaskLedgerStatus.NoNumbers, 1_800)!;
        Assert.InRange(shortened.Length, 700, 1_800);
        Assert.StartsWith("Open, oldest first:\n- wish-000: Wish 0 for the garden\n", shortened);
        Assert.Contains("\n- only by name here: wish-", shortened, StringComparison.Ordinal);
        Assert.Contains(", wish-059", shortened, StringComparison.Ordinal);
        for (var index = 200; index < 400; index++) ledger = InChat(ledger, Items(index, 1));
        Assert.Matches(" and [0-9]+ more\\.$", ledger.ChatSummary());
        Assert.InRange(ledger.ChatSummary().Length, 1_000, 1_200);
        Assert.InRange(ledger.Describe(Nobody).Length, 1, TaskLedger.MaximumDescribedCharacters);
    }

    [Fact]
    public void ARuleIsNoWorkAndIsNeverDone()
    {
        var ledger = Apply(Three(), """{"parts":[{"id":"style","title":"British spelling","state":"rule"},{"id":"report","after":["style"]}]}""");
        Assert.Equal("parser:ready store:ready report:ready style:rule", States(ledger));
        Assert.StartsWith("style is a rule, so it is never done: leave it, or drop it", Refusal(ledger, """{"parts":[{"id":"style","state":"done"}]}"""));
        Assert.DoesNotContain(ledger.Actionable(Nobody), part => part.StartsWith("style", StringComparison.Ordinal));
        Assert.StartsWith("style is a rule of the user, not work", Assert.Throws<InvalidOperationException>(() => ledger.Assign("style", null, ["a-1"], 2)).Message);
        Assert.Equal("Ledger: 0 of 3 parts done. Ready to start: parser, store, report. Rules: style.", ledger.Summary(Nobody));
        Assert.Contains("\nRules of the user, for the whole task:\n- style: British spelling", ledger.Describe(Nobody), StringComparison.Ordinal);
        // Setting or dropping one is no progress.
        Assert.Equal(0, ledger.ClosedParts);
        Assert.Equal(0, Apply(ledger, """{"parts":[{"id":"style","state":"dropped"}]}""").ClosedParts);
        // A new task starts anew, and the rules hold on.
        ledger = Apply(ledger, """{"parts":[{"id":"parser","state":"done"},{"id":"store","state":"done"},{"id":"report","state":"done"}]}""");
        Assert.Equal("style:rule page:ready", States(Apply(ledger, """{"goal":"Add a web page.","parts":[{"id":"page","title":"The page"}]}""")));
    }

    [Fact]
    public void AChatNeedsNoGoalAndMayWriteAClosedItemAgain()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var ledger = InChat(null, """{"parts":[{"id":"hotel","title":"Book the hotel"},{"id":"refund","title":"Ask for the refund","state":"blocked"}]}""", first);
        Assert.Equal("Ledger: open: hotel. Blocked: refund.", ledger.ChatSummary());
        ledger = InChat(ledger, """{"parts":[{"id":"hotel","state":"done"},{"id":"refund","state":"dropped"}]}""", second);
        Assert.Equal("Ledger: nothing is open.", ledger.ChatSummary());
        Assert.Equal([first], ledger.Parts[0].Messages);
        ledger = InChat(ledger, """{"parts":[{"id":"hotel","title":"Book the hotel"}]}""", second);
        Assert.Equal((TaskLedger.Open, 2), (ledger.Parts[0].State, ledger.Parts[0].Messages!.Count));
        // The first message and the newest ones stay linked.
        for (var index = 0; index < 20; index++) ledger = InChat(ledger, JsonSerializer.Serialize(new { parts = new[] { new { id = "hotel", title = $"Book hotel {index}" } } }), Guid.NewGuid());
        Assert.Equal((TaskLedger.MaximumMessages, first), (ledger.Parts[0].Messages!.Count, ledger.Parts[0].Messages![0]));
        Assert.Equal("m31 is the number of a message: give the item a short name. Nothing was changed.",
            Assert.Throws<InvalidOperationException>(() => InChat(ledger, """{"parts":[{"id":"m31","title":"The visa"}]}""")).Message);
    }

    [Theory]
    [InlineData("m31", 31)]
    [InlineData(" M7 ", 7)]
    [InlineData("31", 31)]
    [InlineData("m", null)]
    [InlineData("m123456789", null)]
    [InlineData("message-3", null)]
    public void AMessageIsNamedByItsNumber(string text, int? number)
    {
        Assert.Equal(number, TaskLedgerTool.MessageNumber(text));
        // What is no number is no error: it links no message, and the result says so.
        Assert.Equal(number ?? 0, Parse(JsonSerializer.Serialize(new { parts = new[] { new { id = "visa", title = "The visa", message = text } } })).Parts[0].Message);
    }

    [Theory]
    [InlineData("31", 31)]
    [InlineData("null", null)]
    [InlineData("\" \"", null)]
    [InlineData("3.5", 0)]
    public void AMessageMayBeGivenAsANumberOrNotAtAll(string json, int? number) =>
        Assert.Equal(number, Parse($$"""{"parts":[{"id":"visa","title":"The visa","message":{{json}}}]}""").Parts[0].Message);

    [Fact]
    public void ALedgerOfAnySizeKeepsToItsRoom()
    {
        static TaskLedger.Part Part(string id, string state) => new(id.PadRight(TaskLedger.MaximumIdCharacters, 'p'), new string('t', 300), null, [], state, null, []);
        foreach (var state in new[] { TaskLedger.Open, TaskLedger.Blocked, TaskLedger.Done })
        {
            var ledger = new TaskLedger(new string('g', TaskLedger.MaximumGoalCharacters),
                [.. Enumerable.Range(0, 400).Select(index => Part($"{index:D3}-", state)), .. Enumerable.Range(0, 100).Select(index => Part($"{index:D3}-r", TaskLedger.Rule))]);
            foreach (var room in Enumerable.Range(0, 40).Select(step => TaskLedger.ShortestDescription + step * 100))
            {
                var text = ledger.Describe(Nobody, room);
                Assert.InRange(text.Length, 1, room);
                Assert.Matches(room < 500 ? "Task ledger" : " and [0-9]+ more", text);
            }
        }
    }

    [Fact]
    public void LongerTextsThanAskedForAreTaken()
    {
        var text = new string('x', TaskLedger.MaximumAcceptedCharacters);
        Assert.Equal(text, Parse(JsonSerializer.Serialize(new { parts = new[] { new { id = "visa", title = text, note = text } } })).Parts[0].Note);
        Assert.False(TaskLedgerTool.TryParseArguments(JsonSerializer.Serialize(new { parts = new[] { new { id = "visa", title = text + "x" } } }), out _, out var error));
        Assert.Equal("The title of visa must be at most 300 characters.", error);
    }

    [Theory]
    [InlineData("""{"parts":{}}""", "parts must be an array of at most 40 objects")]
    [InlineData("""{"parts":["parser"]}""", "Each of parts must be an object with an id.")]
    [InlineData("""{"parts":[{"title":"Parser"}]}""", "Each part needs an id")]
    [InlineData("""{"parts":[{"id":"the parser"}]}""", "Each part needs an id")]
    [InlineData("""{"parts":[{"id":"parser"},{"id":"PARSER"}]}""", "parts has parser twice.")]
    [InlineData("""{"parts":[{"id":"parser","status":"done"}]}""", "A part has no \"status\"; use id, title, done_when, after, state, note and message.")]
    [InlineData("""{"parts":[{"id":"parser","state":"working"}]}""", "The state of parser must be open, done, blocked or dropped")]
    [InlineData("""{"parts":[{"id":"parser","after":"store"}]}""", "after of parser must be an array of part ids.")]
    [InlineData("""{"parts":[{"id":"parser","title":7}]}""", "The title of parser must be text.")]
    [InlineData("""{"items":[]}""", "ledger has no \"items\"; use goal and parts.")]
    [InlineData("[]", "ledger arguments must be one JSON object")]
    [InlineData("{", "ledger arguments are not valid JSON")]
    [InlineData("""{"goal":"\ud83d"}""", "ledger arguments are not valid JSON")]
    [InlineData("""{"parts":[{"id":"parser","\ud83d":1}]}""", "ledger arguments are not valid JSON")]
    public void WrongArgumentsSayWhatToWrite(string json, string expected)
    {
        Assert.False(TaskLedgerTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.StartsWith(expected, error);
    }

    // A refusal names the fields of the form that the agent has.
    [Theory]
    [InlineData("""{"items":[]}""", "ledger has no \"items\"; use parts. To read the user's exact words for an item, use read.", "use goal and parts.")]
    [InlineData("""{"parts":[{"id":"visa","status":"done"}]}""", "A part has no \"status\"; use id, title, state and message.", "done_when")]
    [InlineData("""{"parts":[{"id":"visa","state":"waiting"}]}""", "The state of visa must be open, done, blocked, dropped or rule. What waits for the user, a later time or an event is blocked.",
        "The state of visa must be open, done, blocked or dropped; Harness works out the others.")]
    public void ARefusalNamesTheFieldsOfItsForm(string json, string inChat, string asLead)
    {
        string? Error(HarnessToolDefinition form) => RunWorker.AdmitToolCall(new("call-1", TaskLedgerTool.Name, json), "test", [form]).Error;
        Assert.Contains(inChat, Error(TaskLedgerTool.ChatToolDefinition), StringComparison.Ordinal);
        Assert.Contains(asLead, Error(TaskLedgerTool.ToolDefinition), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"goal":null,"parts":[],"read":""}""")]
    public void EmptyArgumentsAskForTheWholeLedger(string json)
    {
        var arguments = Parse(json);
        Assert.Equal((null, 0, null), (arguments.Goal, arguments.Parts.Count, arguments.Read));
    }
}
