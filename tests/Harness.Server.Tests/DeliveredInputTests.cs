using Xunit;

namespace Harness.Server.Tests;

/// <summary>Inputs delivered during a run return to their place in a rebuilt prompt (the run loop's end-to-end test:
/// RunWorkerRunLoopCases.ARebuiltPromptStartsWithTheBytesTheEarlierRunSent).</summary>
public sealed class DeliveredInputTests
{
    private static readonly Guid Run = Guid.NewGuid();
    private static readonly DateTime Time = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string Wake = "\n\n[Harness event delivered between provider calls]\nready 🎉";
    private const string First = "\n\n[User steering follow-up]\none";
    private const string Second = "\n\n[User steering follow-up]\ntwo";

    // The stored message and its column, with offsets in code points.
    private static HarnessDurableMessage Input(string text, params (int After, string Part, bool Steering)[] parts)
    {
        var content = text;
        var stored = new List<object[]>();
        foreach (var (after, part, steering) in parts)
        {
            var start = content.EnumerateRunes().Count();
            content += part;
            stored.Add([after, start, content.EnumerateRunes().Count(), steering]);
        }
        content += "\n\n[Harness attachments]\n- a.txt";
        return new(Guid.NewGuid(), Run, 0, "user", content, Time)
        { Delivered = DeliveredInput.Read(System.Text.Json.JsonSerializer.Serialize(stored), content) };
    }

    private static HarnessDurableMessage Reply(int sequence, string text) => new(Guid.NewGuid(), Run, sequence, "assistant", text, Time);

    private static HarnessDurableToolExecution Tool(int sequence, Guid turn, string? reasoning = null) => new(Guid.NewGuid(), Run, sequence,
        $"call-{sequence}", ExecTool.Name, "{}", $"result {sequence}", false, turn, null, Time, ReasoningContent: reasoning);

    private static string[] Shape(IEnumerable<HarnessMessage> messages) => messages.Skip(1)
        .Select(message => message.Kind == HarnessMessageKind.Assistant && message.ToolCalls.Count > 0
            ? "calls " + string.Join(",", message.ToolCalls.Select(call => call.CallId)) : message.Content!).ToArray();

    [Fact]
    public void EachInputFollowsTheWorkItArrivedAfter()
    {
        var (turn, later) = (Guid.NewGuid(), Guid.NewGuid());
        var input = Input("Go 🙂", (0, Wake, false), (3, Wake, false), (3, First, true), (3, Second, true), (6, First, true), (6, Second, false));
        var messages = HarnessTranscript.Create("system", [input, Reply(5, "Half")], [Tool(2, turn), Tool(3, turn), Tool(7, later)]);
        Assert.Equal(
        [
            "Go 🙂\n\n[Harness attachments]\n- a.txt", Wake.Trim(), "calls call-2,call-3", "result 2", "result 3",
            Wake.Trim(), (First + Second).Trim(), "Half", First.Trim(), Second.Trim(), "calls call-7", "result 7"
        ], Shape(messages));
        // Only the run's own input is the anchor of what belongs to that input.
        Assert.Equal(input.Id, Assert.Single(messages, message => message.Kind == HarnessMessageKind.User && message.SourceMessageId is not null).SourceMessageId);
        // The stored text stays whole for every reader but the prompt.
        Assert.Contains("ready 🎉", input.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInputDuringAToolGroupFollowsTheWholeGroup()
    {
        var turn = Guid.NewGuid();
        Assert.Equal(["Go\n\n[Harness attachments]\n- a.txt", "calls call-1,call-2,call-3", "result 1", "result 2", "result 3", First.Trim()],
            Shape(HarnessTranscript.Create("system", [Input("Go", (2, First, true))], [Tool(1, turn), Tool(2, turn), Tool(3, turn)])));
    }

    [Fact]
    public void AfterACompactionInsideTheRunItsEarlierInputsStayWithItsMessage()
    {
        var (old, kept) = (Guid.NewGuid(), Guid.NewGuid());
        var input = Input("Go", (2, First, true), (4, Second, true));
        var projected = ConversationCompactionProjection.Apply([input], [Tool(1, old), Tool(2, old), Tool(4, kept)],
            new(Guid.NewGuid(), ConversationCompactionProjection.ProviderTurnKind, old, "Summary"));
        Assert.Equal(["Go\n\n[Harness attachments]\n- a.txt", First.Trim(), "calls call-4", "result 4", Second.Trim()],
            Shape(HarnessTranscript.Create("system", projected.Messages, projected.Tools)));
    }

    [Fact]
    public void AFollowUpsMemoryNotePrecedesItWhereItWasSent()
    {
        var input = Input("Go 🙂", (2, Wake, false), (2, First, true), (2, Second, true));
        var turn = Guid.NewGuid();
        var messages = HarnessTranscript.Create("system", [input], [Tool(1, turn), Tool(2, turn)]);
        var (own, note) = (ActiveMemoryService.Block("Go is a game."), ActiveMemoryService.Block("One is a number."));
        // As the run records it: at the first follow-up's start in the stored message, in UTF-16.
        var offset = input.Content.IndexOf(First, StringComparison.Ordinal);
        var rendered = RuntimeStatusFrames.Project(messages,
        [
            new(input.Id, false, own, RuntimeFrameKind.ActiveMemory), new(input.Id, false, note, RuntimeFrameKind.ActiveMemory, Offset: offset),
            new(input.Id, false, "[Harness nodes]\nx\n[/Harness nodes]", RuntimeFrameKind.Nodes, new string('a', 64))
        ]);
        Assert.Equal(["[Harness nodes]\nx\n[/Harness nodes]\n\n" + own + "\n\nGo 🙂\n\n[Harness attachments]\n- a.txt", "calls call-1,call-2",
            "result 1", "result 2", Wake.Trim(), note + "\n\n" + (First + Second).Trim()], Shape(rendered));

        // Show Injections: the transcript shows the whole stored message, so what was delivered later is neither an addition nor
        // a replacement of it; only the notes, the frame and the attachment list are additions.
        var stored = new Dictionary<Guid, string> { [input.Id] = input.Content[..input.Content.IndexOf("\n\n[Harness attachments]", StringComparison.Ordinal)] };
        var injections = ContextInjectionExtractor.Extract(rendered[1..], stored, new Dictionary<Guid, string>(), input.Id);
        Assert.Equal([("prefix", "[Harness nodes]\nx\n[/Harness nodes]"), ("prefix", own), ("suffix", "[Harness attachments]\n- a.txt"), ("inline", note)],
            injections.Select(card => (card.Kind, card.Content)));
        Assert.All(injections, card => Assert.Equal(input.Id, card.AnchorId));
    }

    [Theory]
    [InlineData(0, new string?[] { null, "late" })]
    [InlineData(4, new string?[] { null, null })]
    public void ReasoningOfTheCurrentTurnStartsAfterTheLastInput(int after, string?[] kept)
    {
        var (early, late) = (Guid.NewGuid(), Guid.NewGuid());
        HarnessDurableToolExecution[] tools = [Tool(2, early, "early"), Tool(4, late, "late")];
        var projected = HarnessReasoningReplay.Project([Input("Go", (after == 0 ? 2 : after, First, true))], tools, ProviderReasoningReplayPolicy.CurrentUserTurn);
        Assert.Equal(kept, projected.Tools.Select(tool => tool.ReasoningContent));
    }

    [Theory]
    [InlineData("[[1, 2, 99, true]]")]
    [InlineData("[[1, 3, 3, true]]")]
    [InlineData("[[1, 3, 4, true], [1, 2, 3, true]]")]
    [InlineData("[[-1, 0, 1, true]]")]
    public void PositionsThatDoNotFitTheMessageAreRefused(string json) =>
        Assert.Throws<InvalidOperationException>(() => DeliveredInput.Read(json, "short"));
}
