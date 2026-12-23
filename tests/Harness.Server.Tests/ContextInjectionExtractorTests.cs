using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ContextInjectionExtractorTests
{
    private static readonly Guid Input = Guid.NewGuid(), Reply = Guid.NewGuid(), Tool = Guid.NewGuid();

    private static List<ContextInjection> Extract(IReadOnlyList<HarnessMessage> messages, string? input = null, string? tool = null,
        bool media = true) => ContextInjectionExtractor.Extract(messages,
        input is null ? new Dictionary<Guid, string>() : new Dictionary<Guid, string> { [Input] = input },
        tool is null ? new Dictionary<Guid, string>() : new Dictionary<Guid, string> { [Tool] = tool }, Input, null, media);

    [Fact]
    public void AMessageIdenticalToTheTranscriptIsNotAnInjection()
    {
        Assert.Empty(Extract([HarnessMessage.User("Hello").WithSource(Input)], "Hello"));
        Assert.Empty(Extract([HarnessMessage.ToolResult("call", "{\"ok\":true}").WithSource(Tool)], tool: "{\"ok\":true}"));
    }

    [Fact]
    public void TheSystemPromptIsRecordedWholeAtTheRunInput()
    {
        var item = Assert.Single(Extract([HarnessMessage.Instruction("Agent prompt\n\n[Harness multi-user channel]\nRules")]));
        Assert.Equal(ContextInjectionExtractor.SystemPromptCarrier, item.Carrier);
        Assert.Equal(Input, item.AnchorId);
        Assert.Equal("before", item.Position);
        Assert.Contains("Rules", item.Content);
    }

    [Fact]
    public void FramesPrefixingAUserMessageAreSeparatedAndReassembleTheSentText()
    {
        const string status = "[Harness context status]\nused 5\n[/Harness context status]";
        const string instructions = "[Harness project instructions]\nSource: AGENTS.md\n\nBe careful [not a block].";
        const string coding = "[Harness coding notice: Plan mode]\nPlan only.";
        var sent = $"{status}\n\n{instructions}\n\n{coding}\n\nHello";
        var items = Extract([HarnessMessage.User(sent).WithSource(Input)], "Hello");
        Assert.Equal(["Harness context status", "Harness project instructions", "Harness coding notice: Plan mode"], items.Select(item => item.Label));
        Assert.All(items, item => { Assert.Equal("user_prefix", item.Carrier); Assert.Equal(Input, item.AnchorId); Assert.Equal("before", item.Position); });
        Assert.Equal(sent, string.Join("\n\n", items.Select(item => item.Content)) + "\n\nHello");
    }

    [Fact]
    public void AnAttachmentManifestIsASuffix()
    {
        var item = Assert.Single(Extract([HarnessMessage.User("Hello\n\n[Harness attachments]\nnotes.txt").WithSource(Input)], "Hello"));
        Assert.Equal(("user_suffix", "after", "Harness attachments"), (item.Carrier, item.Position, item.Label));
    }

    [Fact]
    public void TextThatNoLongerContainsTheTranscriptIsReportedAsAReplacement()
    {
        var item = Assert.Single(Extract([HarnessMessage.User("Something else").WithSource(Input)], "Hello"));
        Assert.Equal(("replaced", "user_replaced"), (item.Kind, item.Carrier));
        Assert.Equal("Something else", item.Content);
    }

    [Fact]
    public void ANoticeWithoutASourceIsPlacedAfterTheLatestEarlierMessage()
    {
        var items = Extract([
            HarnessMessage.User("Hello").WithSource(Input),
            HarnessMessage.Assistant(null, [new("call", "exec", "{}")]),
            HarnessMessage.ToolResult("call", "done").WithSource(Tool),
            HarnessMessage.User("[Harness step limit]\nLast call."),
        ], "Hello", "done");
        var item = Assert.Single(items);
        Assert.Equal(("Harness step limit", "user_message", ContextInjectionAnchor.Tool, Tool, "after"), (item.Label, item.Carrier, item.AnchorKind, item.AnchorId!.Value, item.Position));
    }

    [Fact]
    public void ACompactionSummaryBeforeAnyMessageIsPlacedBeforeTheNext()
    {
        var items = Extract([
            HarnessMessage.User(HarnessTranscript.ArchivedConversationSummaryPrefix + "Summary"),
            HarnessMessage.User("Hello").WithSource(Input),
        ], "Hello");
        var item = Assert.Single(items);
        Assert.Equal(("Compaction summary", Input, "before"), (item.Label, item.AnchorId!.Value, item.Position));
    }

    [Fact]
    public void GuidanceIsAlwaysRecorded()
    {
        var items = Extract([
            HarnessMessage.User("Hello").WithSource(Input),
            HarnessMessage.Guidance("[Harness runtime notice]\nDone: x"),
            HarnessMessage.SkillGuidance("[Harness procedural guidance: a]\nSteps"),
        ], "Hello");
        Assert.Equal(["Harness runtime notice", "Harness procedural guidance: a"], items.Select(item => item.Label));
    }

    // The real header is longer than a block label, so a delivered skill is named by its title instead.
    [Fact]
    public void DeliveredSkillIsLabelledWithItsTitle()
    {
        var document = new SkillDocument("Archive procedure", "Checks an archive.", "An archive arrives.", [], ["List it first."], [], ["Compare the listing."], []);
        var body = SkillContract.Render(document);
        var skill = new StoredSkill(Guid.NewGuid(), 2, SkillContract.HashContent(body), document, body, "evidence_reviewed");
        var items = Extract([
            HarnessMessage.User("Hello").WithSource(Input),
            HarnessMessage.SkillGuidance(SkillContextSession.Render(skill)),
        ], "Hello");
        Assert.Equal("Skill guidance: Archive procedure", Assert.Single(items).Label);
    }

    [Theory]
    [InlineData("project_instructions")]
    [InlineData("harness_note")]
    [InlineData("coding_invariant_violations")]
    [InlineData("diagnostics")]
    public void NestedToolResultAdditionsAreSurfaced(string field)
    {
        var sent = JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, [field] = "added" });
        var item = Assert.Single(Extract([HarnessMessage.ToolResult("call", sent).WithSource(Tool)], tool: sent));
        Assert.Equal(($"Tool result: {field}", ContextInjectionAnchor.Tool, "added"), (item.Label, item.AnchorKind, item.Content));
    }

    [Fact]
    public void AToolCorrectionNoteIsNotAlsoAReplacement()
    {
        var item = Assert.Single(Extract([HarnessMessage.ToolResult("call", "{\"ok\":true,\"harness_note\":\"fixed\"}").WithSource(Tool)], tool: "{\"ok\":true}"));
        Assert.Equal("Tool result: harness_note", item.Label);
    }

    [Fact]
    public void AToolSummaryThatReplacesTheStoredResultIsReported()
    {
        var item = Assert.Single(Extract([HarnessMessage.ToolResult("call", "Summary of the result").WithSource(Tool)], tool: "Full output"));
        Assert.Equal(("tool_result", "Summary of the result"), (item.Kind, item.Content));
    }

    [Fact]
    public void AnInjectedLineInsideAStoredToolResultIsSurfaced()
    {
        const string content = "output\n[Harness coding invariant violations] {\"a\":1}";
        Assert.Contains(Extract([HarnessMessage.ToolResult("call", content).WithSource(Tool)], tool: content), item => item.Carrier == "tool_result" && item.Content.StartsWith("[Harness coding"));
    }

    [Fact]
    public void MediaEvidenceLabelsMatchTheTranslatorAndOnlyApplyWhereItAddsThem()
    {
        var message = HarnessMessage.ToolResult("call", "done", new HarnessImageInput("data:image/png;base64,AAAA")).WithSource(Tool);
        var label = Assert.Single(OpenAiChatMessageTranslator.MediaEvidenceText(message));
        var translated = JsonSerializer.Serialize(OpenAiChatMessageTranslator.Translate([
            HarnessMessage.Instruction("System"), HarnessMessage.User("Hello"),
            HarnessMessage.Assistant(null, [new("call", "media_view", "{}")]), message]));
        Assert.Contains(label, JsonDocument.Parse(translated).RootElement.ToString());
        Assert.Contains(Extract([message], tool: "done"), item => item.Carrier == "media_evidence" && item.Content == label);
        Assert.Empty(Extract([message], tool: "done", media: false));
    }

    [Fact]
    public void ReplayedFramesDedupeWhileAChangeTrackedPromptKeysByRun()
    {
        var frame = new ContextInjection("prefix", "x", "user_prefix", ContextInjectionAnchor.Message, Input, "before", "text");
        Assert.Equal(ContextInjectionStore.DedupeKey(frame, Guid.NewGuid()), ContextInjectionStore.DedupeKey(frame, Guid.NewGuid()));
        var prompt = new ContextInjection("system_prompt", "x", ContextInjectionExtractor.SystemPromptCarrier, ContextInjectionAnchor.Message, Input, "before", "text");
        Assert.NotEqual(ContextInjectionStore.DedupeKey(prompt, Guid.NewGuid()), ContextInjectionStore.DedupeKey(prompt, Guid.NewGuid()));
    }

    [Fact]
    public void AShortMessageBetweenAFrameAndAManifestIsFoundAtItsOwnPlace()
    {
        // "ok" also occurs inside "token"; only the blank-line-delimited occurrence is the message.
        var items = Extract([HarnessMessage.User("[Harness context status]\ntoken ok here\n\nok\n\n[Harness attachments]\nnotes.txt").WithSource(Input)], "ok");
        Assert.Equal([("user_prefix", "before", "Harness context status"), ("user_suffix", "after", "Harness attachments")],
            items.Select(item => (item.Carrier, item.Position, item.Label)));
        Assert.Equal("[Harness context status]\ntoken ok here", items[0].Content);
    }

    [Fact]
    public void BracketedTextInsideAProjectFileIsNotASeparateBlock()
    {
        const string instructions = "[Harness project instructions]\nRules\n\n[not harness] stays with the file\n\n[Harness is mentioned] here";
        var parts = ContextInjectionExtractor.Parts(instructions).ToArray();
        Assert.Contains("[not harness] stays with the file", parts[0]);
    }

    [Fact]
    public void ToolOutputThatMerelyMentionsTheMarkerIsNotLabelled()
    {
        const string output = "log line\n[Harness coding invariant violations] quoted from a file\nmore output";
        Assert.Empty(Extract([HarnessMessage.ToolResult("call", output).WithSource(Tool)], tool: output));
    }

    [Fact]
    public void ASummaryForARetiredPayloadIsStillRecorded()
    {
        var item = Assert.Single(Extract([HarnessMessage.ToolResult("call", "Summary kept").WithSource(Tool)], tool: ""));
        Assert.Equal(("tool_result", "Summary kept"), (item.Kind, item.Content));
    }

    [Fact]
    public void AToolSummaryAlsoReportsItsReplacedArguments()
    {
        var summary = HarnessTranscript.SummaryResultPrefix + "short version";
        var items = Extract([HarnessMessage.ToolResult("call", summary).WithSource(Tool)], tool: "Full output");
        Assert.Contains(items, item => item.Position == "before" && item.Content == HarnessTranscript.SummaryDerivedArguments());
        Assert.Contains(items, item => item.Kind == "tool_result" && item.Content == summary);
    }

    [Fact]
    public void ANoticeFollowingALiveReplyIsPlacedAfterThatReply()
    {
        var reply = Guid.NewGuid();
        var items = ContextInjectionExtractor.Extract([
            HarnessMessage.User("Hello").WithSource(Input),
            HarnessMessage.Assistant("Partial answer"),
            HarnessMessage.User("[Harness output limit]\nContinue."),
        ], new Dictionary<Guid, string> { [Input] = "Hello" }, new Dictionary<Guid, string>(), Input, replyAnchors: new Dictionary<int, Guid> { [2] = reply });
        var item = Assert.Single(items);
        Assert.Equal(("Harness output limit", reply, "after"), (item.Label, item.AnchorId!.Value, item.Position));
    }

    [Fact]
    public async Task ACaptureFailureNeverReachesTheRun()
    {
        var recorder = new ContextInjectionRecorder("Host=127.0.0.1;Port=1;Timeout=1;Username=x;Database=x", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null);
        recorder.CaptureRequest([HarnessMessage.Instruction("System"), HarnessMessage.User("Hello")], null);
        await recorder.DrainAsync();
    }
}
