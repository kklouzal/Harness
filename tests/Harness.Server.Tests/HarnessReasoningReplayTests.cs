using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class HarnessReasoningReplayTests
{
    [Fact]
    public void AssistantReasoningIsSeparateBoundedAndRetainedByCopies()
    {
        var source = Guid.NewGuid();
        var message = HarnessMessage.Assistant("answer", reasoningContent: "分析 🧠").WithSource(source).WithContent("revised answer");

        Assert.Equal("revised answer", message.Content);
        Assert.Equal("分析 🧠", message.ReasoningContent);
        Assert.Equal(source, message.SourceMessageId);
        Assert.Equal(Encoding.UTF8.GetByteCount("revised answer分析 🧠"), HarnessTranscript.MeasureUtf8([message]));
        Assert.Throws<InvalidOperationException>(() => HarnessMessage.FromStoredText("user", "question", "analysis"));
        Assert.Throws<ArgumentException>(() => HarnessMessage.Assistant("answer", reasoningContent: "\ud800"));
        Assert.Throws<ArgumentException>(() => HarnessMessage.Assistant("answer", reasoningContent: "\0"));
        Assert.Throws<ArgumentException>(() => HarnessMessage.Assistant("answer", reasoningContent:
            new string('é', HarnessProviderLimits.MaxReasoningContentBytes / 2 + 1)));
        Assert.NotNull(HarnessMessage.Assistant("answer", reasoningContent:
            new string('é', HarnessProviderLimits.MaxReasoningContentBytes / 2)));
    }

    [Fact]
    public void ReasoningUsesTheSameAggregateAdmissionAsVisibleContextAndCompactionSummaries()
    {
        var run = Guid.NewGuid();
        HarnessDurableMessage[] messages =
        [
            new(Guid.NewGuid(), run, 0, "user", "u", DateTime.UtcNow),
            new(Guid.NewGuid(), run, 2, "assistant", "a", DateTime.UtcNow, "é")
        ];
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Create("i", messages, [], maximumContentBytes: 4));
        var admitted = HarnessTranscript.Create("i", messages, [], maximumContentBytes: 5);
        Assert.Equal(5, HarnessTranscript.MeasureUtf8(admitted));

        var summary = HarnessTranscript.RecentConversationSummaryPrefix + "s";
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.CreateCompacted(
            "i", null, "s", null, messages, [], maximumContentBytes: Encoding.UTF8.GetByteCount(summary) + 4));
        Assert.Equal("é", HarnessTranscript.CreateCompacted(
            "i", null, "s", null, messages, [], maximumContentBytes: Encoding.UTF8.GetByteCount(summary) + 5)[^1].ReasoningContent);
    }

    [Fact]
    public void ReasoningStaysWithItsAssistantAndToolGroupThroughCompactionProjection()
    {
        var run = Guid.NewGuid();
        var firstTurn = Guid.NewGuid();
        var secondTurn = Guid.NewGuid();
        var assistant = Guid.NewGuid();
        HarnessDurableMessage[] messages =
        [
            new(Guid.NewGuid(), run, 0, "user", "question", DateTime.UtcNow),
            new(assistant, run, 5, "assistant", "checking", DateTime.UtcNow, "second reasoning"),
            new(Guid.NewGuid(), run, 9, "assistant", "answer", DateTime.UtcNow, "terminal reasoning")
        ];
        HarnessDurableToolExecution[] tools =
        [
            new(Guid.NewGuid(), run, 2, "first", "exec", "{}", "first receipt", false, firstTurn, null, DateTime.UtcNow,
                ReasoningContent: "first reasoning"),
            new(Guid.NewGuid(), run, 6, "second", "exec", "{}", "second receipt", false, secondTurn, assistant, DateTime.UtcNow),
            new(Guid.NewGuid(), run, 7, "third", "exec", "{}", "third receipt", false, secondTurn, assistant, DateTime.UtcNow)
        ];

        var full = HarnessTranscript.Create("policy", messages, tools);
        Assert.Equal(["first reasoning", "second reasoning", "terminal reasoning"], full.Where(item => item.Kind == HarnessMessageKind.Assistant).Select(item => item.ReasoningContent));
        var compacted = ConversationCompactionProjection.Apply(messages, tools,
            new(Guid.NewGuid(), ConversationCompactionProjection.ProviderTurnKind, firstTurn, "summary"));
        var retained = HarnessTranscript.Create("policy", compacted.Messages, compacted.Tools);
        Assert.Equal(["second reasoning", "terminal reasoning"], retained.Where(item => item.Kind == HarnessMessageKind.Assistant).Select(item => item.ReasoningContent));
        Assert.DoesNotContain(retained, item => item.ReasoningContent == "first reasoning");
    }

    [Fact]
    public void NativeTranslationDoesNotFabricateContinuationReasoningItems()
    {
        var transcript = new[]
        {
            HarnessMessage.Instruction("policy"), HarnessMessage.User("first"),
            HarnessMessage.Assistant("answer", reasoningContent: "private analysis"), HarnessMessage.User("next")
        };
        var withoutReasoning = new[] { transcript[0], transcript[1], HarnessMessage.Assistant("answer"), transcript[3] };
        var actual = CodexMessageTranslator.Translate(transcript, resumedThread: false);
        var expected = CodexMessageTranslator.Translate(withoutReasoning, resumedThread: false);

        Assert.Equal(expected.HistoryItems.Select(item => item.GetRawText()), actual.HistoryItems.Select(item => item.GetRawText()));
        Assert.Equal(expected.UserText, actual.UserText);
    }

    [Fact]
    public void NativeAdmissionProjectsOutPriorHttpAnalysisWithoutMutatingDurableRecords()
    {
        var run = Guid.NewGuid();
        var stored = new HarnessDurableMessage(Guid.NewGuid(), run, 2, "assistant", "a", DateTime.UtcNow,
            new string('r', HarnessProviderLimits.MaxReasoningContentBytes));
        var messages = new List<HarnessDurableMessage>
        {
            new(Guid.NewGuid(), run, 0, "user", "u", DateTime.UtcNow), stored
        };
        var tools = new List<HarnessDurableToolExecution>();

        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Create("i", messages, tools,
            maximumContentBytes: HarnessProviderLimits.MaxNativeContextContentBytes));
        var native = HarnessTranscript.Create("i", messages, tools,
            maximumContentBytes: HarnessProviderLimits.MaxNativeContextContentBytes, replayPolicy: ProviderReasoningReplayPolicy.Unknown);
        Assert.Equal(3, HarnessTranscript.MeasureUtf8(native));
        Assert.Null(native[^1].ReasoningContent);
        Assert.Equal(HarnessProviderLimits.MaxReasoningContentBytes, stored.ReasoningContent!.Length);
    }

    [Fact]
    public void SelectedReplayPolicyIsAppliedBeforeAdmissionAndUsesAuthoritativeRunOrdering()
    {
        var oldRun = Guid.NewGuid(); var currentRun = Guid.NewGuid();
        var origin = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var analysis = new string('r', HarnessProviderLimits.MaxReasoningContentBytes);
        var messages = new List<HarnessDurableMessage> { new(Guid.NewGuid(), oldRun, 0, "user", "old", origin) };
        for (var index = 0; index < 9; index++)
            messages.Add(new(Guid.NewGuid(), oldRun, index * 2 + 2, "assistant", "a", origin.AddDays(10), analysis));
        messages.Add(new(Guid.NewGuid(), currentRun, 0, "user", "current", origin.AddDays(1)));
        var currentAssistant = new HarnessDurableMessage(Guid.NewGuid(), currentRun, 2, "assistant", "checking",
            origin.AddDays(1), "required analysis");
        messages.Add(currentAssistant);
        HarnessDurableToolExecution[] tools =
        [new(Guid.NewGuid(), currentRun, 3, "call", "exec", "{}", "receipt", false, Guid.NewGuid(), currentAssistant.Id, origin.AddDays(1))];

        Assert.Contains("aggregate UTF-8 content limit", Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Create("i", messages, tools,
            replayPolicy: ProviderReasoningReplayPolicy.Preserve)).Message);
        foreach (var policy in new[] { ProviderReasoningReplayPolicy.CurrentUserTurn, ProviderReasoningReplayPolicy.ToolTurns })
        {
            var selected = HarnessTranscript.Create("i", messages, tools, replayPolicy: policy);
            Assert.Equal("required analysis", Assert.Single(selected, message => message.ReasoningContent is not null).ReasoningContent);
        }
        Assert.All(HarnessTranscript.Create("i", messages, tools, replayPolicy: ProviderReasoningReplayPolicy.Unknown),
            message => Assert.Null(message.ReasoningContent));
        Assert.All(HarnessTranscript.Create("i", messages, tools, candidateUserMessage: "next",
            replayPolicy: ProviderReasoningReplayPolicy.CurrentUserTurn), message => Assert.Null(message.ReasoningContent));
        var stillRequired = new List<HarnessDurableMessage> { new(Guid.NewGuid(), currentRun, 0, "user", "current", origin) };
        for (var index = 0; index < 9; index++)
            stillRequired.Add(new(Guid.NewGuid(), currentRun, index * 2 + 2, "assistant", "a", origin, analysis));
        // The required current turn remains bounded; projection cannot hide its analysis.
        Assert.Contains("aggregate UTF-8 content limit", Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Create("i", stillRequired, [],
            replayPolicy: ProviderReasoningReplayPolicy.CurrentUserTurn)).Message);
    }

    [Fact]
    public void CompactionPublicationFingerprintBindsRetainedAnalysis()
    {
        var first = new[] { HarnessMessage.User("question"), HarnessMessage.Assistant("answer", reasoningContent: "first analysis") };
        var second = new[] { first[0], HarnessMessage.Assistant("answer", reasoningContent: "second analysis") };
        Assert.NotEqual(CompactionPublicationGuard.PromptFingerprint(first, 1), CompactionPublicationGuard.PromptFingerprint(second, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransientEnvelopeAdmissionIncludesRetainedAnalysis(bool systemRole)
    {
        var analysis = new string('r', HarnessProviderLimits.MaxReasoningContentBytes);
        var visible = new string('v', HarnessProviderLimits.MaxAssistantContentBytes);
        var messages = new List<HarnessMessage>();
        for (var index = 0; index < 7; index++)
            messages.Add(HarnessMessage.Assistant(index == 6 ? visible[..^1] : visible,
                reasoningContent: index == 0 ? analysis : null));
        messages.Add(HarnessMessage.User("u"));
        Assert.Equal(HarnessProviderLimits.MaxConversationContextContentBytes, HarnessTranscript.MeasureUtf8(messages));
        Assert.False(TransientPromptEnvelope.TryProject(messages, ["new status"], systemRole, out _));
        Assert.True(TransientPromptEnvelope.TryProject(messages, [], systemRole, out var unchanged));
        Assert.Equal(analysis, unchanged[0].ReasoningContent);
    }

    [Fact]
    public void CurrentUserReplayRecognizesTheVisualBoundaryAfterEverySiblingToolResult()
    {
        var analysis = new string('r', HarnessProviderLimits.MaxReasoningContentBytes);
        var messages = new List<HarnessMessage> { HarnessMessage.User("Inspect.") };
        for (var index = 0; index < 9; index++)
            messages.Add(HarnessMessage.Assistant("a", reasoningContent: analysis));
        messages.Add(HarnessMessage.Assistant(null, [new("image", "media_view", "{}"), new("other", "exec", "{}")], "tool analysis"));
        messages.Add(HarnessMessage.ToolResult("image", "visual receipt", new("data:image/png;base64," + Convert.ToBase64String(GeneratedImageSanitizerTests.CreatePng(false)))));
        messages.Add(HarnessMessage.ToolResult("other", "other receipt"));
        var boundary = messages.Count - 1;
        messages.Add(HarnessMessage.Assistant("observed", reasoningContent: "after visual"));

        Assert.Equal(boundary, HarnessReasoningReplay.LastUserBoundary(messages));
        HarnessReasoningReplay.ProjectMessages(messages, ProviderReasoningReplayPolicy.CurrentUserTurn);
        Assert.True(HarnessTranscript.MeasureUtf8(messages, ProviderReasoningReplayPolicy.CurrentUserTurn) < HarnessProviderLimits.MaxConversationContextContentBytes);
        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(OpenAiChatMessageTranslator.Translate(messages,
            ProviderThinkingProfile.Unknown with { ReplayPolicy = ProviderReasoningReplayPolicy.CurrentUserTurn, ReasoningReplayField = "reasoning_content" })));
        Assert.Equal("after visual", Assert.Single(wire.RootElement.EnumerateArray(), message => message.TryGetProperty("reasoning_content", out _))
            .GetProperty("reasoning_content").GetString());
        Assert.Equal(analysis, messages[1].ReasoningContent); // Ephemeral raw input has no durable eviction source.
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GoalAndSkillCarriersUseTheirActualProviderRoleForReasoning(bool skill, bool systemRole)
    {
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.User("task"), HarnessMessage.Assistant("answer", reasoningContent: "prior reasoning"),
            skill ? HarnessMessage.SkillGuidance("procedure", new(Guid.NewGuid(), 1, Guid.NewGuid(), SystemRole: systemRole))
                : HarnessMessage.GoalGuidance("advice", systemRole),
            HarnessMessage.Assistant("next", reasoningContent: "new reasoning")
        };
        Assert.Equal(systemRole ? 0 : 2, HarnessReasoningReplay.LastUserBoundary(messages));
        HarnessReasoningReplay.ProjectMessages(messages, ProviderReasoningReplayPolicy.CurrentUserTurn);
        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(OpenAiChatMessageTranslator.Translate(messages,
            ProviderThinkingProfile.Unknown with { ReplayPolicy = ProviderReasoningReplayPolicy.CurrentUserTurn, ReasoningReplayField = "reasoning_content" })));
        Assert.Equal(systemRole ? 2 : 1, wire.RootElement.EnumerateArray().Count(message => message.TryGetProperty("reasoning_content", out _)));
        Assert.Equal("prior reasoning", messages[1].ReasoningContent);
        Assert.Equal("new reasoning", messages[3].ReasoningContent);
    }
}
