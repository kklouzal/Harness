using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class HarnessTranscriptTests
{
    // Four bounded delegation controls add at most 2 KiB; children keep the prior catalog budget.
    private const int MaxStaticToolDefinitionBytes = 32_768;
    private const int MaxCompactionAwarenessBytes = 384;

    [Fact]
    public void ProviderToolCatalogUsesUniqueCanonicalNames()
    {
        var names = HarnessToolCatalog.All.Select(tool => tool.Name).ToArray();

        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            [
                "exec", "playwright_page", "web_search", "web_fetch", "exec_interactive", "exec_status", "exec_history", "exec_cancel",
                "context_status", "context_compact",
                "file_list", "file_search", "file_read", "file_edit", "file_create",
                "attach_file", "tts", "image_generate", "media_view", "skill_lookup",
                "memory_search", "memory_get", "memory_list", "memory_edit",
                "cron_list", "cron_edit", "yield_until", "ask_user",
                "subagent_create", "subagent_status", "subagent_cancel", "subagent_wait"
            ],
            names);
    }

    [Fact]
    public void HistoricalViewingCallsReplayWithoutReintroducingOldToolDeclarations()
    {
        List<HarnessMessage> messages =
        [
            HarnessMessage.User("Inspect the files."),
            HarnessMessage.Assistant(null, [new("old-image", "image_view", "{\"path\":\"image.png\"}"),
                new("old-video", "video_view", "{\"path\":\"video.mp4\"}")]),
            HarnessMessage.ToolResult("old-image", "old image receipt"),
            HarnessMessage.ToolResult("old-video", "old video receipt")
        ];
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 64));
        var history = request.RootElement.GetProperty("messages");
        var calls = history[1].GetProperty("tool_calls");
        Assert.Equal("image_view", calls[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("video_view", calls[1].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("old image receipt", history[2].GetProperty("content").GetString());
        Assert.Equal("old video receipt", history[3].GetProperty("content").GetString());
        Assert.Single(request.RootElement.GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("function").GetProperty("name").GetString() == "media_view");
        Assert.DoesNotContain(request.RootElement.GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("function").GetProperty("name").GetString() is "image_view" or "video_view");
    }

    [Fact]
    public void RecurringProviderContractsStayWithinExplicitPromptBudgets()
    {
        var request = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", [HarnessMessage.User("turn")], true, 128);
        using var document = JsonDocument.Parse(request);
        var toolBytes = Encoding.UTF8.GetByteCount(
            document.RootElement.GetProperty("tools").GetRawText());

        var imageTool = document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("function").GetProperty("name").GetString() == ImageGenerateTool.Name);
        var imageToolBytes = Encoding.UTF8.GetByteCount(imageTool.GetRawText());
        var viewTool = document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("function").GetProperty("name").GetString() == MediaViewTool.Name);
        var viewToolBytes = Encoding.UTF8.GetByteCount(viewTool.GetRawText());
        var skillTool = document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("function").GetProperty("name").GetString() == SkillLookupTool.Name);
        var skillToolBytes = Encoding.UTF8.GetByteCount(skillTool.GetRawText());
        var searchTool = document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("function").GetProperty("name").GetString() == WebSearchTool.Name);
        var searchToolBytes = Encoding.UTF8.GetByteCount(searchTool.GetRawText());
        Assert.InRange(searchToolBytes, 1, 2048);
        var fetchTool = document.RootElement.GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("function").GetProperty("name").GetString() == WebFetchTool.Name);
        var fetchToolBytes = Encoding.UTF8.GetByteCount(fetchTool.GetRawText());
        Assert.InRange(fetchToolBytes, 1, 1536);
        // Keep the pre-existing catalog budget intact; separately cap each added capability.
        Assert.InRange(imageToolBytes, 1, 1024);
        Assert.InRange(viewToolBytes, 1, 1024);
        Assert.InRange(skillToolBytes, 1, 512);
        Assert.InRange(toolBytes - imageToolBytes - viewToolBytes - skillToolBytes - searchToolBytes - fetchToolBytes - 5, 1, MaxStaticToolDefinitionBytes);
        Assert.InRange(
            Encoding.UTF8.GetByteCount(HarnessTranscript.CompactionAwarenessInstruction),
            1,
            MaxCompactionAwarenessBytes);
    }

    [Fact]
    public void ConversationTranscriptAddsCompactionAwarenessOnceWithoutChangingGenericPrompts()
    {
        var conversation = HarnessTranscript.CreateConversation(
            "agent policy", null, null, [], []);
        var generic = HarnessTranscript.Create("summary policy", []);

        var instruction = Assert.Single(conversation).Content!;
        Assert.StartsWith("agent policy\n\n", instruction, StringComparison.Ordinal);
        Assert.Equal(
            1,
            instruction.Split(
                HarnessTranscript.CompactionAwarenessInstruction,
                StringSplitOptions.None).Length - 1);
        Assert.Equal(instruction, HarnessTranscript.WithCompactionAwareness(instruction));
        Assert.DoesNotContain(
            HarnessTranscript.CompactionAwarenessInstruction,
            Assert.Single(generic).Content,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ContinuationFingerprintIsStableAndBindsProviderScopeConfigurationModelPromptAndToolContract()
    {
        var provider = Provider("codex", "model-a", "{}");
        var baseline = HarnessToolCatalog.ContinuationFingerprint(
            provider, "account-a", "policy");

        Assert.Equal(64, baseline.Length);
        Assert.Equal(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(provider, "account-a", "policy"));
        Assert.NotEqual(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(
                provider with { Model = "model-b" }, "account-a", "policy"));
        Assert.NotEqual(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(
                provider, "account-a", "changed policy"));
        Assert.NotEqual(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(
                provider with { Type = "future-native" }, "account-a", "policy"));
        Assert.NotEqual(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(
                provider with { ConfigurationJson = "{\"region\":\"west\"}" },
                "account-a", "policy"));
        Assert.NotEqual(
            baseline,
            HarnessToolCatalog.ContinuationFingerprint(provider, "account-b", "policy"));
        var revisedToolDescriptions = HarnessToolCatalog.All.Select((tool, index) => index == 0
            ? tool with { Description = tool.Description + " Additional model-facing guidance." }
            : tool).ToArray();
        Assert.NotEqual(baseline, HarnessToolCatalog.ContinuationFingerprint(
            provider, "account-a", "policy", revisedToolDescriptions));
        Assert.Equal(baseline, HarnessToolCatalog.ContinuationFingerprint(
            provider, "account-a", "policy", HarnessToolCatalog.All.ToArray()));
    }

    private static ProviderConfig Provider(
        string type,
        string model,
        string configurationJson) => new(
            Guid.Parse("11111111-1111-4111-8111-111111111111"),
            Guid.Parse("22222222-2222-4222-8222-222222222222"),
            "Provider", type, null, model, TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: configurationJson);

    [Fact]
    public void ProviderTranslationsPreserveTheSameCoreToolConversationSemantics()
    {
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"required\":[\"q\"]}");
        HarnessMessage[] transcript =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("checking",
                [new HarnessToolCall("call-1", "lookup", "{\"q\":\"needle\"}")]),
            HarnessMessage.ToolResult("call-1", "found"),
            HarnessMessage.User("new question")
        ];
        HarnessToolDefinition[] tools =
        [
            new("lookup", "Find a value", schema.RootElement.Clone())
        ];

        using var openAi = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", transcript, stream: true, maxCompletionTokens: 128, "auto", tools));
        var wireMessages = openAi.RootElement.GetProperty("messages");
        Assert.Equal(
            ["system", "user", "assistant", "tool", "user"],
            wireMessages.EnumerateArray().Select(message =>
                message.GetProperty("role").GetString()));
        var wireAssistant = wireMessages[2];
        Assert.Equal("checking", wireAssistant.GetProperty("content").GetString());
        Assert.Equal("call-1", wireAssistant.GetProperty("tool_calls")[0]
            .GetProperty("id").GetString());
        Assert.Equal("lookup", wireAssistant.GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("call-1", wireMessages[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("found", wireMessages[3].GetProperty("content").GetString());
        Assert.Equal("lookup", openAi.RootElement.GetProperty("tools")[0]
            .GetProperty("function").GetProperty("name").GetString());

        var codex = CodexMessageTranslator.Translate(transcript, resumedThread: false);
        Assert.Equal("policy", codex.DeveloperInstructions);
        Assert.Equal("new question", codex.UserText);
        Assert.Equal(
            ["message", "message", "function_call", "function_call_output"],
            codex.HistoryItems.Select(item => item.GetProperty("type").GetString()));
        Assert.Equal("assistant", codex.HistoryItems[1].GetProperty("role").GetString());
        Assert.Equal("checking", codex.HistoryItems[1].GetProperty("content")[0]
            .GetProperty("text").GetString());
        Assert.Equal("call-1", codex.HistoryItems[2].GetProperty("call_id").GetString());
        Assert.Equal("lookup", codex.HistoryItems[2].GetProperty("name").GetString());
        Assert.Equal("call-1", codex.HistoryItems[3].GetProperty("call_id").GetString());
        Assert.Equal("found", codex.HistoryItems[3].GetProperty("output").GetString());
    }

    [Fact]
    public void AppendingConversationHistoryPreservesTheStableInstructionHistoryAndToolPrefix()
    {
        var stable = new[]
        {
            HarnessMessage.Instruction("unchanging policy"),
            HarnessMessage.User("first question"),
            HarnessMessage.Assistant("first answer")
        };
        var extended = stable.Concat([
            HarnessMessage.User("second question")
        ]).ToArray();

        var stableMessages = OpenAiChatMessageTranslator.Translate(stable);
        var extendedMessages = OpenAiChatMessageTranslator.Translate(extended);
        Assert.Equal(stableMessages.Length + 1, extendedMessages.Length);
        for (var index = 0; index < stableMessages.Length; index++)
        {
            Assert.Equal(
                JsonSerializer.Serialize(stableMessages[index]),
                JsonSerializer.Serialize(extendedMessages[index]));
        }

        using var firstRequest = JsonDocument.Parse(
            OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                "model", stable, true, 100,
                requestOptions: new(CachePrompt: true)));
        using var secondRequest = JsonDocument.Parse(
            OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                "model", extended, true, 100,
                requestOptions: new(CachePrompt: true)));
        Assert.Equal(
            firstRequest.RootElement.GetProperty("tools").GetRawText(),
            secondRequest.RootElement.GetProperty("tools").GetRawText());
        Assert.True(firstRequest.RootElement.GetProperty("cache_prompt").GetBoolean());
        Assert.True(secondRequest.RootElement.GetProperty("cache_prompt").GetBoolean());
    }

    [Fact]
    public void MalformedDurableToolArgumentsRemainExactEvidenceInTemplateSafeReplay()
    {
        var runId = Guid.NewGuid();
        var assistantId = Guid.NewGuid();
        var providerTurnId = Guid.NewGuid();
        var messages = new[]
        {
            Message(runId, 0, "user", "question"),
            Message(runId, 1, "assistant", "working", assistantId)
        };
        var tools = new[]
        {
            Tool(runId, 2, "call-1", "{not-json", providerTurnId, assistantId)
        };

        var transcript = HarnessTranscript.Create("system", messages, tools);
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(
            OpenAiChatMessageTranslator.Translate(transcript)));

        var assistant = serialized.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() == "assistant");
        Assert.Equal(
            "{}",
            assistant.GetProperty("tool_calls")[0]
                .GetProperty("function").GetProperty("arguments").GetString());
        var result = serialized.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() == "tool");
        using var evidence = JsonDocument.Parse(result.GetProperty("content").GetString()!);
        Assert.Equal("{not-json", evidence.RootElement.GetProperty("harnessReplay")
            .GetProperty("receivedArguments").GetString());
        Assert.Equal(tools[0].ResultContent, evidence.RootElement.GetProperty("receivedResult").GetString());
        Assert.Equal("{not-json", tools[0].ArgumentsJson);
    }

    [Fact]
    public void ValidationRejectsOrphanRepeatedAndMissingToolResults()
    {
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
            [HarnessMessage.ToolResult("call-1", "orphan")]));

        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.Assistant(null, [new HarnessToolCall("call-1", "exec", "{}")]),
            HarnessMessage.ToolResult("call-1", "first"),
            HarnessMessage.ToolResult("call-1", "repeated")
        ]));

        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate(
        [
            HarnessMessage.Assistant(null, [new HarnessToolCall("call-1", "exec", "{}")]),
            HarnessMessage.User("continued too early")
        ]));
    }

    [Fact]
    public void DurableProjectionRejectsCrossRunAssistantLinkage()
    {
        var firstRun = Guid.NewGuid();
        var secondRun = Guid.NewGuid();
        var assistantId = Guid.NewGuid();
        var messages = new[]
        {
            Message(firstRun, 0, "user", "first"),
            Message(firstRun, 1, "assistant", "answer", assistantId),
            Message(secondRun, 0, "user", "second")
        };
        var tools = new[]
        {
            Tool(secondRun, 1, "call-1", "{}", Guid.NewGuid(), assistantId)
        };

        Assert.Throws<InvalidOperationException>(() =>
            HarnessTranscript.Create("system", messages, tools));
    }

    [Fact]
    public void DurableProjectionRejectsRepeatedRunSequence()
    {
        var runId = Guid.NewGuid();
        var messages = new[]
        {
            Message(runId, 0, "user", "question"),
            Message(runId, 1, "assistant", "first answer"),
            Message(runId, 1, "assistant", "second answer")
        };
        var tools = Array.Empty<HarnessDurableToolExecution>();

        Assert.Throws<InvalidOperationException>(() =>
            HarnessTranscript.Create("system", messages, tools));
    }

    [Fact]
    public void DurableProjectionDoesNotReorderAnAssistantPastInterveningMessages()
    {
        var runId = Guid.NewGuid();
        var assistantId = Guid.NewGuid();
        var messages = new[]
        {
            Message(runId, 0, "user", "question"),
            Message(runId, 1, "assistant", "calling", assistantId),
            Message(runId, 2, "assistant", "intervening")
        };
        var tools = new[]
        {
            Tool(runId, 3, "call-1", "{}", Guid.NewGuid(), assistantId)
        };

        Assert.Throws<InvalidOperationException>(() =>
            HarnessTranscript.Create("system", messages, tools));
    }

    [Fact]
    public void CompactedTranscriptPlacesDurableSummaryBeforeTheVerbatimSuffix()
    {
        var runId = Guid.NewGuid();
        var messages = new[]
        {
            Message(runId, 0, "user", "new question"),
            Message(runId, 1, "assistant", "new answer")
        };

        var transcript = HarnessTranscript.CreateCompacted(
            "stable policy", "Old archive.", "Recent requirements and decisions.", messages, []);

        Assert.Equal(
            [HarnessMessageKind.Instruction, HarnessMessageKind.User, HarnessMessageKind.User,
             HarnessMessageKind.User, HarnessMessageKind.Assistant],
            transcript.Select(message => message.Kind));
        Assert.Equal("stable policy", transcript[0].Content);
        Assert.Equal(
            HarnessTranscript.ArchivedConversationSummaryPrefix + "Old archive.",
            transcript[1].Content);
        Assert.Equal(
            HarnessTranscript.RecentConversationSummaryPrefix + "Recent requirements and decisions.",
            transcript[2].Content);
        Assert.Equal("new question", transcript[3].Content);
        Assert.Equal("new answer", transcript[4].Content);
    }

    [Fact]
    public void CompactionReceiptIsAttachedToFinalSummaryAtTheVerbatimBoundary()
    {
        var messages = new[]
        {
            Message(Guid.NewGuid(), 0, "user", "retained question")
        };
        var receipt = new ConversationCompactionReceipt(
            141_516, 52_384, 262_144, 32_768, "tokens");

        var transcript = HarnessTranscript.CreateCompacted(
            "stable policy", "Clean archive.", "Clean recent summary.", receipt, messages, []);

        Assert.Equal(4, transcript.Count);
        Assert.Equal(
            HarnessTranscript.ArchivedConversationSummaryPrefix + "Clean archive.",
            transcript[1].Content);
        Assert.StartsWith(
            HarnessTranscript.RecentConversationSummaryPrefix + "Clean recent summary.\n\n" +
            HarnessTranscript.CompactionBoundaryPrefix,
            transcript[2].Content,
            StringComparison.Ordinal);
        Assert.Contains(
            "compaction-time context 141,516 -> 52,384 tokens before this receipt " +
            "(capacity 262,144); " +
            "89,132 freed; protected recent history 32,768 tokens; " +
            "retained history follows (individual tool results may be summarized).]",
            transcript[2].Content,
            StringComparison.Ordinal);
        Assert.Equal("retained question", transcript[3].Content);
        Assert.Equal(1, transcript.Count(message =>
            message.Content?.Contains(
                HarnessTranscript.CompactionBoundaryPrefix,
                StringComparison.Ordinal) == true));
    }

    [Fact]
    public void CompactionReceiptUsesTheArchiveBoundaryWhenNoRecentSummaryExists()
    {
        var receipt = new ConversationCompactionReceipt(400, 200, 800, 100, "utf8_bytes");

        var transcript = HarnessTranscript.CreateCompacted(
            "stable policy", "Clean archive.", "", receipt, [], []);

        var summary = Assert.Single(transcript.Skip(1));
        Assert.StartsWith(
            HarnessTranscript.ArchivedConversationSummaryPrefix + "Clean archive.\n\n" +
            HarnessTranscript.CompactionBoundaryPrefix,
            summary.Content,
            StringComparison.Ordinal);
        Assert.Contains("UTF-8 bytes", summary.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void CompactionReceiptRejectsNonreducingUsage()
    {
        var receipt = new ConversationCompactionReceipt(200, 200, 800, 100, "tokens");

        Assert.Throws<ArgumentException>(() => HarnessTranscript.CreateCompacted(
            "stable policy", "", "summary", receipt, [], []));
    }

    [Fact]
    public void FirstCompactionOmitsTheEmptyArchiveSlot()
    {
        var transcript = HarnessTranscript.CreateCompacted(
            "stable policy", "", "First recent summary.", [], []);

        Assert.Equal(2, transcript.Count);
        Assert.Equal(HarnessMessageKind.Instruction, transcript[0].Kind);
        Assert.Equal(
            HarnessTranscript.RecentConversationSummaryPrefix + "First recent summary.",
            transcript[1].Content);
    }

    [Fact]
    public void Utf8MeasurementIncludesEveryProviderVisibleTranscriptField()
    {
        var transcript = new[]
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.Assistant("text", [new HarnessToolCall("call", "tool", "{\"x\":1}")]),
            HarnessMessage.ToolResult("call", "result")
        };

        Assert.Equal(
            Encoding.UTF8.GetByteCount("policytextcalltool{\"x\":1}callresult"),
            HarnessTranscript.MeasureUtf8(transcript));
    }

    private static HarnessDurableMessage Message(
        Guid runId,
        int sequence,
        string role,
        string content,
        Guid? id = null) =>
        new(id ?? Guid.NewGuid(), runId, sequence, role, content, DateTime.UtcNow);

    private static HarnessDurableToolExecution Tool(
        Guid runId,
        int sequence,
        string callId,
        string argumentsJson,
        Guid providerTurnId,
        Guid? assistantId) =>
        new(
            Guid.NewGuid(), runId, sequence, callId, "exec", argumentsJson, "result",
            false, providerTurnId, assistantId, DateTime.UtcNow);
}
