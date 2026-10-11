using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal enum HarnessMessageKind
{
    Instruction,
    RuntimeInstruction,
    SkillGuidance,
    GoalGuidance,
    User,
    Assistant,
    ToolResult
}

internal enum HarnessToolChoice
{
    Auto,
    Required
}

internal enum HarnessPromptCaching
{
    PreferReuse,
    NoReuse
}

internal enum HarnessProviderRequestLane
{
    ForegroundConversation,
    BackgroundMaintenance
}

internal enum HarnessFinishReason
{
    Completed,
    ToolCalls,
    OutputLimit
}

internal sealed record HarnessToolCall(
    string CallId,
    string Name,
    string ArgumentsJson)
{
    // Set only when Harness ran a near-miss name as a different advertised tool
    // (ToolCallNormalizer). Name keeps the provider's spelling for replay and
    // provider translation; code that reasons about which tool produced a result
    // uses ToolName. Never serialized to a provider.
    internal string? ExecutedName { get; init; }
    internal string ToolName => ExecutedName ?? Name;

    // Set by a streaming transport that received more argument bytes than
    // HarnessProviderLimits.MaxToolArgumentsBytes and kept none of them;
    // ArgumentsJson is then a placeholder string recording the omission.
    // Core answers such a call with a malformed-arguments receipt.
    internal int? OversizedArgumentBytes { get; init; }

    internal static string OversizedArgumentsPlaceholder(int receivedBytes) => JsonSerializer.Serialize(
        $"Harness did not keep these tool arguments: {receivedBytes} bytes exceeded the {HarnessProviderLimits.MaxToolArgumentsBytes}-byte limit.");
}

internal sealed record HarnessToolCallStart(
    string CallId,
    string Name);

internal static class HarnessProviderLimits
{
    internal const int MaxToolCallIdLength = 200;
    internal const int MaxToolNameLength = 100;
    internal const int MaxToolArgumentsBytes = 65_536;
    internal const int MaxEmbeddingDimensions = 4_096;
    internal const int MaxEmbeddingChunks = 32;
    internal const int MaxEmbeddingInputTokens = 1_048_576;
    internal const int MaxAssistantContentBytes = 1_048_576;
    internal const int MaxReasoningContentBytes = 1_048_576;
    // Aggregate UTF-8 text of bounded auxiliary model inputs: summarizer sources,
    // goal observation/state, memory curation and run steering. The main
    // conversation transcript has its own bounds below.
    internal const int MaxAggregateContextContentBytes = 1_048_576;
    // Main-conversation transcript text sent to a deferred (exact-token) provider.
    // Token usage, not this transport bound, must govern compaction: against the
    // largest supported window (1,048,576 tokens) it binds first only above
    // 8 UTF-8 bytes per token. Measured Qwen-family ratios were about 2.0 for a
    // production agent history, 4.3 for mixed code/docs/logs and at most 6.6 for
    // any single sampled file.
    internal const int MaxConversationContextContentBytes = 8_388_608;
    // Native-continuation (Codex) transcript text. Its history is injected in one
    // 1 MiB app-server message, and without a tokenizer its maintenance uses this
    // as the explicitly labeled UTF-8 storage-pressure maximum.
    internal const int MaxNativeContextContentBytes = 1_048_576;
    internal const int MaxProviderResponseBytes = 1_048_576;
    // Serialized private/auxiliary requests (plain completions and their prompt
    // measurement), embeddings and speech, whose text stays within the auxiliary bound.
    internal const int MaxProviderRequestBytes = 4_194_304;
    // Serialized main-conversation chat and exact prompt-measurement requests:
    // four times the conversation text bound. Default System.Text.Json escaping
    // measured 1.06-1.25x for code, docs, logs and JSON, 1.62x for emoji and 2.0x
    // for CJK text; the tool catalogue adds about 27 KB.
    internal const int MaxConversationRequestBytes = 33_554_432;
    // Encoded visual input has its own transport allowance beside the text request.
    internal const int MaxVisualInputBytes = 29_360_128;
    internal const int MaxVisualRequestBytes = MaxConversationRequestBytes + MaxVisualInputBytes;
    internal const int MaxProviderStreamBytes = 67_108_864;

    internal static int ConversationContextContentBytes(bool nativeContinuation) => nativeContinuation
        ? MaxNativeContextContentBytes
        : MaxConversationContextContentBytes;
}

internal sealed record HarnessToolDefinition(
    string Name,
    string Description,
    JsonElement InputSchema);

internal static class HarnessToolCatalog
{
    internal static readonly IReadOnlyList<HarnessToolDefinition> All = Array.AsReadOnly(
    new HarnessToolDefinition[]
    {
        ExecTool.ToolDefinition,
        PlaywrightPageTool.ToolDefinition,
        WebSearchTool.ToolDefinition,
        ExecInteractiveTool.ToolDefinition,
        ExecStatusTool.ToolDefinition,
        ExecHistoryTool.ToolDefinition,
        ExecCancelTool.ToolDefinition,
        ContextTools.StatusToolDefinition,
        ContextTools.CompactToolDefinition,
        FileTools.ListToolDefinition,
        FileTools.SearchToolDefinition,
        FileTools.ReadToolDefinition,
        FileTools.EditToolDefinition,
        FileTools.CreateToolDefinition,
        AttachFileTool.ToolDefinition,
        TextToSpeechTool.ToolDefinition,
        ImageGenerateTool.ToolDefinition,
        MediaViewTool.ToolDefinition,
        SkillLookupTool.ToolDefinition,
        MemoryTools.SearchToolDefinition,
        MemoryTools.GetToolDefinition,
        MemoryTools.ListToolDefinition,
        MemoryTools.EditToolDefinition,
        CronTools.ListToolDefinition,
        CronTools.EditToolDefinition,
        YieldUntilTool.ToolDefinition,
        AskUserTool.ToolDefinition
    }.Concat(SubagentTools.ToolDefinitions).ToArray());

    internal static readonly IReadOnlyList<HarnessToolDefinition> ChildTools =
        Array.AsReadOnly(All
            .Where(tool => !tool.Name.StartsWith("subagent_", StringComparison.Ordinal)
                && tool.Name != YieldUntilTool.Name)
            .Select(tool => tool.Name == AskUserTool.Name
                ? tool with { Description = AskUserTool.ChildDescription }
                : tool).ToArray());

    internal static string ContinuationFingerprint(
        ProviderConfig provider,
        string providerScope,
        string systemPrompt,
        IReadOnlyList<HarnessToolDefinition>? effectiveTools = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            contractVersion = 2,
            provider.Id,
            provider.Type,
            provider.Model,
            provider.ConfigurationJson,
            providerScope,
            systemPrompt,
            tools = (effectiveTools ?? All).Select(tool => new
            {
                tool.Name,
                tool.Description,
                schema = tool.InputSchema
            })
        });
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }
}

internal sealed record HarnessToolResult(string Content, bool Success, bool ContextCheckpointRequested = false,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessImageInput? Image = null,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessVideoInput? Video = null,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessMediaSnapshot? MediaPreview = null);

internal sealed record HarnessOutputItem(bool Reasoning, string Content);

internal sealed record HarnessToolInvocation(
    HarnessToolCall Call,
    IReadOnlyList<HarnessOutputItem> PrecedingOutput);

internal enum HarnessSubagentActivityKind
{
    Started,
    Stopped
}

internal sealed record HarnessSubagentActivity(
    string SubagentId,
    HarnessSubagentActivityKind Kind);

// OutputCompletedCallback durably accepts an ordered prefix at a completed
// assistant item; accepted items are excluded from later OrderedOutput. The
// aggregate result content still describes the full provider turn. Composition
// activity is advisory: native providers may announce tool items late.
// UsageUpdatedCallback observes validated native usage between tool callbacks;
// only ContextTokens/ContextMaximumTokens describe occupancy, not cumulative billing.
internal sealed record HarnessTurnRequest(
    IReadOnlyList<HarnessMessage> Messages,
    string SelectedModel,
    string? ContinuationId = null,
    IReadOnlyList<HarnessToolDefinition>? Tools = null,
    Func<HarnessToolCall, CancellationToken, Task<HarnessToolResult>>? ToolCallback = null,
    Func<string, ValueTask>? ContentDeltaCallback = null,
    Func<string, ValueTask>? ReasoningDeltaCallback = null,
    string? WorkingDirectory = null,
    int? MaxCompletionTokens = null,
    HarnessToolChoice ToolChoice = HarnessToolChoice.Auto,
    Action<int>? ResponseProgress = null,
    string? ReasoningEffort = null,
    int? ThinkingTokenBudget = null,
    Func<HarnessToolInvocation, CancellationToken, Task<HarnessToolResult>>? OrderedToolCallback = null,
    Func<HarnessToolCallStart, ValueTask>? ToolCallStartedCallback = null,
    Func<HarnessProviderProgress, ValueTask>? ProviderProgressCallback = null,
    Func<HarnessSubagentActivity, ValueTask>? SubagentActivityCallback = null,
    HarnessPromptCaching PromptCaching = HarnessPromptCaching.PreferReuse,
    IRunSteeringSource? Steering = null,
    bool ContextCheckpointResume = false,
    Func<IReadOnlyList<HarnessOutputItem>, CancellationToken, Task>? OutputCompletedCallback = null,
    Func<bool, ValueTask>? ToolCompositionCallback = null,
    Action<HarnessTurnUsage>? UsageUpdatedCallback = null,
    GoalGuidanceTransport? GoalGuidance = null,
    HarnessProviderRequestLane RequestLane = HarnessProviderRequestLane.ForegroundConversation);

internal sealed record HarnessTurnUsage(
    long? PromptTokens,
    long? CompletionTokens,
    long? CachedPromptTokens,
    long? CacheWritePromptTokens = null,
    long? ContextTokens = null,
    long? ContextMaximumTokens = null);

internal sealed record HarnessTextUsage(
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens);

internal sealed record HarnessTextCompletion(
    string Content,
    HarnessFinishReason FinishReason,
    HarnessTextUsage? Usage,
    // Preserve the selected private function and its call ID for same-observation
    // tool feedback. It is not a foreground tool execution or a ledger mutation.
    HarnessToolCall? FunctionCall = null);

internal sealed record HarnessTurnResult(
    string? ContinuationId,
    string? NativeTurnId,
    string? AssistantContent,
    string? ReasoningContent,
    IReadOnlyList<HarnessToolCall> ToolCalls,
    HarnessTurnUsage Usage,
    HarnessFinishReason FinishReason,
    IReadOnlyList<HarnessOutputItem>? OrderedOutput = null,
    HarnessProviderMetrics? ProviderMetrics = null,
    bool ContextCheckpoint = false);

internal sealed record HarnessPartialTurn(string? Content, string? ReasoningContent);

internal interface IHarnessProviderStreamFailure
{
    HarnessPartialTurn PartialTurn { get; }
}

internal interface IHarnessCompletionLimitFailure : IHarnessProviderStreamFailure
{
    HarnessTurnUsage? Usage { get; }
    HarnessProviderMetrics? ProviderMetrics => null;
}

internal interface IHarnessProviderStreamCancellation;

internal sealed record HarnessMessage
{
    private HarnessMessage(
        HarnessMessageKind kind,
        string? content,
        string? toolCallId,
        IReadOnlyList<HarnessToolCall> toolCalls)
    {
        Kind = kind;
        Content = content;
        ToolCallId = toolCallId;
        ToolCalls = toolCalls;
    }

    internal HarnessMessageKind Kind { get; }
    internal string? Content { get; }
    internal Guid? SourceMessageId { get; private init; }
    internal SkillGuidanceReference? Skill { get; private init; }
    internal bool OptionalSkill { get; private init; }
    internal DateTimeOffset? GuidanceCreatedAt { get; private init; }
    internal Guid? GoalDeliveryId { get; private init; }
    internal bool GoalSystemRole { get; private init; }
    internal bool PendingGoalGuidance { get; private init; }
    internal string? ToolCallId { get; }
    internal IReadOnlyList<HarnessToolCall> ToolCalls { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal HarnessImageInput? Image { get; private init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal HarnessVideoInput? Video { get; private init; }
    internal bool HasVisualInput => Image is not null || Video is not null;

    internal static HarnessMessage Instruction(string content) =>
        new(HarnessMessageKind.Instruction, RequireContent(content), null, []);

    internal static HarnessMessage RuntimeInstruction(string content) =>
        new(HarnessMessageKind.RuntimeInstruction, RequireContent(content), null, []);

    internal static HarnessMessage SkillGuidance(string content, SkillGuidanceReference? skill = null, bool optional = false) =>
        new(HarnessMessageKind.SkillGuidance, RequireContent(content), null, []) { Skill = skill, OptionalSkill = optional, GuidanceCreatedAt = skill?.CreatedAt };

    internal HarnessMessage WithSource(Guid id) =>
        new(Kind, Content, ToolCallId, ToolCalls) { SourceMessageId = id, Image = Image, Video = Video, Skill = Skill, OptionalSkill = OptionalSkill, GoalDeliveryId = GoalDeliveryId, GoalSystemRole = GoalSystemRole, PendingGoalGuidance = PendingGoalGuidance, GuidanceCreatedAt = GuidanceCreatedAt };

    internal HarnessMessage WithContent(string content) =>
        new(Kind, RequireContent(content), ToolCallId, ToolCalls) { SourceMessageId = SourceMessageId, Image = Image, Video = Video, Skill = Skill, OptionalSkill = OptionalSkill, GoalDeliveryId = GoalDeliveryId, GoalSystemRole = GoalSystemRole, PendingGoalGuidance = PendingGoalGuidance, GuidanceCreatedAt = GuidanceCreatedAt };

    internal static HarnessMessage GoalGuidance(string content, bool systemRole = false, Guid? deliveryId = null, bool pending = false, DateTimeOffset? createdAt = null) =>
        new(HarnessMessageKind.GoalGuidance, RequireContent(content), null, [])
        { GoalDeliveryId = deliveryId, GoalSystemRole = systemRole, PendingGoalGuidance = pending, GuidanceCreatedAt = createdAt };

    internal static HarnessMessage User(string content) =>
        new(HarnessMessageKind.User, RequireContent(content), null, []);

    internal static HarnessMessage Assistant(
        string? content,
        IReadOnlyList<HarnessToolCall>? toolCalls = null)
    {
        var calls = toolCalls?.ToArray() ?? [];
        if (content is null && calls.Length == 0)
            throw new ArgumentException(
                "An assistant message requires content or at least one tool call.", nameof(content));
        ValidateToolCalls(calls);
        return new(HarnessMessageKind.Assistant, content, null, calls);
    }

    internal static HarnessMessage ToolResult(string toolCallId, string content, HarnessImageInput? image = null, HarnessVideoInput? video = null)
    {
        if (string.IsNullOrWhiteSpace(toolCallId))
            throw new ArgumentException("A tool result requires a call ID.", nameof(toolCallId));
        return new HarnessMessage(
            HarnessMessageKind.ToolResult,
            RequireContent(content),
            toolCallId,
            [])
        { Image = image, Video = video };
    }

    internal static HarnessMessage FromStoredText(string role, string content) => role switch
    {
        "system" => Instruction(content),
        "user" => User(content),
        "assistant" => Assistant(content),
        _ => throw new InvalidOperationException($"Unsupported durable message role '{role}'.")
    };

    private static string RequireContent(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content;
    }

    private static void ValidateToolCalls(IReadOnlyList<HarnessToolCall> calls)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.CallId)
                || string.IsNullOrWhiteSpace(call.Name)
                || call.ArgumentsJson is null)
                throw new ArgumentException("An assistant tool call is incomplete.", nameof(calls));
            if (!ids.Add(call.CallId))
                throw new ArgumentException(
                    $"An assistant message repeated tool-call ID '{call.CallId}'.", nameof(calls));
        }
    }
}

internal sealed record HarnessDurableMessage(
    Guid Id,
    Guid? RunId,
    int? RunSequence,
    string Role,
    string Content,
    DateTime CreatedAt)
{
    // Shared by foreground context, context estimates and conversation compaction.
    internal static HarnessDurableMessage Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetInt32(2),
        reader.GetString(3), reader.GetString(4), reader.GetDateTime(5));
}

internal sealed record HarnessDurableToolExecution(
    Guid Id,
    Guid RunId,
    int RunSequence,
    string CallId,
    string ToolName,
    string ArgumentsJson,
    string ResultContent,
    bool IsSummary,
    Guid TurnGroupId,
    Guid? AssistantMessageId,
    DateTime CreatedAt,
    string? ReceivedToolName = null)
{
    // ToolName is the tool that ran (provider_tool_name). ArgumentsJson and
    // ResultContent are the model-facing replay forms: a corrected call replays
    // the provider's original arguments and its result carries the correction
    // note; ReceivedToolName is the provider's spelling of a near-miss name.
    internal string ReplayToolName => ReceivedToolName ?? ToolName;

    internal HarnessToolCall ReplayCall(string argumentsJson) =>
        new(CallId, ReplayToolName, argumentsJson)
        {
            ExecutedName = ReceivedToolName is null ? null : ToolName
        };

    // These three completed-history queries share one fixed column contract: the
    // twelve columns read below, then provider_received_tool_name,
    // provider_received_arguments_json and provider_correction_note.
    // Live tool-pair maintenance has different status/raw-payload semantics and
    // deliberately keeps its own reader.
    internal static HarnessDurableToolExecution Read(DbDataReader reader, DateTime? compactedAt)
    {
        var pairSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
        var receivedName = reader.IsDBNull(12) ? null : reader.GetString(12);
        var receivedArguments = reader.IsDBNull(13) ? null : reader.GetString(13);
        var note = reader.IsDBNull(14) ? null : reader.GetString(14);
        var skillReceipt = reader.GetString(4) == SkillLookupTool.Name && compactedAt is { } boundary
            && !reader.IsDBNull(11) && reader.GetDateTime(11) <= boundary;
        return new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            pairSummary is not null
                ? HarnessTranscript.SummaryDerivedArguments()
                : receivedArguments ?? reader.GetString(5),
            skillReceipt
                ? SkillLookupTool.SummaryReceipt(pairSummary ?? reader.GetString(6))
                : pairSummary ?? (note is null ? reader.GetString(6) : ToolCallNormalizer.WithNote(reader.GetString(6), note)),
            pairSummary is not null,
            reader.GetGuid(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.GetDateTime(10),
            receivedName);
    }
}

internal static class HarnessTranscript
{
    internal const string CompactionAwarenessInstruction =
        "History/tools may be summarized; save facts. Goal/skill notices: advisory, not proof or permission; absence does not retract requirements. Tool errors can follow effects: inspect before retrying. Use context_status/context_compact as useful. For code, build early; test edited artifacts with assertions that fail. Stubs/syntax are not browser proof. Report checks and gaps.";
    internal const string ArchivedConversationSummaryPrefix =
        "Durable archive summary of the oldest conversation context:\n";
    internal const string RecentConversationSummaryPrefix =
        "Durable summary of more recent compacted conversation context:\n";
    internal const string CompactionBoundaryPrefix = "[Harness compaction boundary: ";

    internal static List<HarnessMessage> Create(
        string instruction,
        IEnumerable<(string Role, string Content)> durableMessages,
        string? candidateUserMessage = null)
    {
        var aggregateContentBytes = 0;
        AddContextContentBytes(ref aggregateContentBytes, instruction);
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.Instruction(instruction)
        };

        foreach (var (role, content) in durableMessages)
        {
            AddContextContentBytes(ref aggregateContentBytes, content);
            messages.Add(HarnessMessage.FromStoredText(role, content));
        }

        if (candidateUserMessage is not null)
        {
            AddContextContentBytes(ref aggregateContentBytes, candidateUserMessage);
            messages.Add(HarnessMessage.User(candidateUserMessage));
        }

        return messages;
    }

    internal static List<HarnessMessage> Create(
        string instruction,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes)
    {
        ArgumentNullException.ThrowIfNull(durableMessages);
        ArgumentNullException.ThrowIfNull(durableTools);

        var aggregateContentBytes = 0;
        AddContextContentBytes(ref aggregateContentBytes, instruction, maximumContentBytes);
        var result = new List<HarnessMessage> { HarnessMessage.Instruction(instruction) };
        ValidateDurableIdentity(durableMessages, durableTools);
        var linkedAssistantIds = durableTools
            .Where(tool => tool.AssistantMessageId.HasValue)
            .Select(tool => tool.AssistantMessageId!.Value)
            .ToHashSet();

        var ordinary = durableMessages.Where(message => message.RunId is null)
            .Select(message => new DurableEnvelope(
                message.CreatedAt, 0, message.Id,
                [new DurableEntry(message.RunSequence ?? 0, 0, message.Id, message, null)]));
        var runMessages = durableMessages.Where(message => message.RunId.HasValue)
            .GroupBy(message => message.RunId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var runTools = durableTools.GroupBy(tool => tool.RunId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var envelopes = ordinary.ToList();

        foreach (var runId in runMessages.Keys.Concat(runTools.Keys).Distinct().Order())
        {
            var messages = runMessages.GetValueOrDefault(runId) ?? [];
            var tools = runTools.GetValueOrDefault(runId) ?? [];
            if (messages.Length == 0 || messages.Count(message => message.RunSequence == 0) != 1)
            {
                throw new InvalidOperationException(
                    $"Durable run '{runId}' must contain exactly one run-sequence-zero message.");
            }
            var runStart = messages.Single(message => message.RunSequence == 0);
            if (!string.Equals(runStart.Role, "user", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Durable run '{runId}' must begin with a user message.");
            if (messages.Any(message => message.RunSequence is not >= 0)
                || messages.GroupBy(message => message.RunSequence).Any(group => group.Count() > 1)
                || tools.Any(tool => tool.RunSequence < 0)
                || tools.GroupBy(tool => tool.RunSequence).Any(group => group.Count() > 1))
                throw new InvalidOperationException(
                    $"Durable run '{runId}' contains an invalid or repeated run sequence.");
            var createdAt = messages.First(message => message.RunSequence == 0).CreatedAt;
            foreach (var group in tools.GroupBy(tool => tool.TurnGroupId))
            {
                var orderedToolSequences = group.Select(tool => tool.RunSequence).Order().ToArray();
                if ((long)orderedToolSequences[^1] - orderedToolSequences[0] + 1
                    != orderedToolSequences.Length)
                {
                    throw new InvalidOperationException(
                        $"Durable turn group '{group.Key}' has noncontiguous tool sequences.");
                }
                var assistantIds = group.Select(tool => tool.AssistantMessageId).Distinct().ToArray();
                if (assistantIds.Length != 1)
                {
                    throw new InvalidOperationException(
                        $"Durable turn group '{group.Key}' has inconsistent assistant linkage.");
                }
                if (assistantIds[0] is Guid assistantId
                    && durableMessages.Single(message => message.Id == assistantId) is { } assistant
                    && (!string.Equals(assistant.Role, "assistant", StringComparison.Ordinal)
                        || assistant.RunId != runId
                        || assistant.RunSequence is not int assistantSequence
                        || assistantSequence > orderedToolSequences[0]
                        || messages.Any(message => message.Id != assistantId
                                                   && message.RunSequence > assistantSequence
                                                   && message.RunSequence <= orderedToolSequences[^1])))
                {
                    throw new InvalidOperationException(
                        $"Durable turn group '{group.Key}' has invalid assistant linkage.");
                }
            }

            var entries = messages
                .Where(message => !linkedAssistantIds.Contains(message.Id))
                .Select(message => new DurableEntry(
                    message.RunSequence ?? throw new InvalidOperationException(
                        $"Durable run message '{message.Id}' has no run sequence."),
                    0, message.Id, message, null))
                .Concat(tools.GroupBy(tool => tool.TurnGroupId)
                    .Select(group =>
                    {
                        var ordered = group.OrderBy(tool => tool.RunSequence).ThenBy(tool => tool.Id).ToArray();
                        var linkedAssistantSequence = ordered[0].AssistantMessageId is Guid assistantId
                            ? durableMessages.Single(message => message.Id == assistantId).RunSequence
                            : null;
                        return new DurableEntry(
                            linkedAssistantSequence ?? ordered[0].RunSequence,
                            1,
                            ordered[0].Id,
                            null,
                            ordered);
                    }))
                .OrderBy(entry => entry.RunSequence)
                .ThenBy(entry => entry.TieBreak)
                .ThenBy(entry => entry.Id)
                .ToArray();
            envelopes.Add(new DurableEnvelope(createdAt, 1, runId, entries));
        }

        foreach (var entry in envelopes.OrderBy(envelope => envelope.CreatedAt)
                     .ThenBy(envelope => envelope.TieBreak)
                     .ThenBy(envelope => envelope.Id)
                     .SelectMany(envelope => envelope.Entries))
        {
            if (entry.Message is { } message)
            {
                AddContextContentBytes(ref aggregateContentBytes, message.Content, maximumContentBytes);
                result.Add(HarnessMessage.FromStoredText(message.Role, message.Content).WithSource(message.Id));
                continue;
            }

            var tools = entry.Tools!;
            var assistantId = tools[0].AssistantMessageId;
            var assistantContent = assistantId.HasValue
                ? durableMessages.Single(message => message.Id == assistantId.Value).Content
                : null;
            if (assistantContent is not null)
                AddContextContentBytes(ref aggregateContentBytes, assistantContent, maximumContentBytes);
            var replays = tools.Select(tool => ToolCallReplay.Create(
                tool.ReplayCall(tool.IsSummary ? SummaryDerivedArguments() : tool.ArgumentsJson))).ToArray();
            var assistantMessage = HarnessMessage.Assistant(assistantContent,
                replays.Select(replay => replay.Call).ToArray());
            result.Add(assistantId is { } sourceId ? assistantMessage.WithSource(sourceId) : assistantMessage);
            for (var toolIndex = 0; toolIndex < tools.Count; toolIndex++)
            {
                var tool = tools[toolIndex];
                var resultContent = replays[toolIndex].ResultContent(tool.IsSummary
                    ? SummaryResultContent(tool.ResultContent)
                    : tool.ResultContent);
                AddContextContentBytes(ref aggregateContentBytes, resultContent, maximumContentBytes);
                result.Add(HarnessMessage.ToolResult(tool.CallId, resultContent).WithSource(tool.Id));
            }
        }

        if (candidateUserMessage is not null)
        {
            AddContextContentBytes(ref aggregateContentBytes, candidateUserMessage, maximumContentBytes);
            result.Add(HarnessMessage.User(candidateUserMessage));
        }

        Validate(result);
        return result;
    }

    internal static List<HarnessMessage> CreateCompacted(
        string instruction,
        string? archiveSummary,
        string? recentSummary,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null) => CreateCompacted(
            instruction, archiveSummary, recentSummary, null,
            durableMessages, durableTools, candidateUserMessage);

    internal static List<HarnessMessage> CreateCompacted(
        string instruction,
        string? archiveSummary,
        string? recentSummary,
        ConversationCompactionReceipt? receipt,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes)
    {
        var result = Create(
            instruction, durableMessages, durableTools, candidateUserMessage, maximumContentBytes);
        var aggregateContentBytes = result.Sum(message =>
            message.Content is null ? 0 : Encoding.UTF8.GetByteCount(message.Content));
        var hasArchive = !string.IsNullOrWhiteSpace(archiveSummary);
        var hasRecent = !string.IsNullOrWhiteSpace(recentSummary);
        if (receipt is not null && !hasArchive && !hasRecent)
            throw new ArgumentException(
                "A compaction receipt requires an archive or recent summary.", nameof(receipt));
        var receiptContent = receipt is null
            ? null
            : "\n\n" + FormatCompactionReceipt(receipt);
        var insertAt = 1;
        if (hasArchive)
        {
            var archiveContent = ArchivedConversationSummaryPrefix + archiveSummary;
            if (!hasRecent) archiveContent += receiptContent;
            AddContextContentBytes(ref aggregateContentBytes, archiveContent, maximumContentBytes);
            result.Insert(insertAt++, HarnessMessage.User(archiveContent));
        }
        if (hasRecent)
        {
            var recentContent = RecentConversationSummaryPrefix + recentSummary;
            recentContent += receiptContent;
            AddContextContentBytes(ref aggregateContentBytes, recentContent, maximumContentBytes);
            result.Insert(insertAt, HarnessMessage.User(recentContent));
        }
        Validate(result);
        return result;
    }

    internal static List<HarnessMessage> CreateConversation(
        string instruction,
        string? archiveSummary,
        string? recentSummary,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null) => CreateCompacted(
            WithCompactionAwareness(instruction),
            archiveSummary,
            recentSummary,
            durableMessages,
            durableTools,
            candidateUserMessage);

    internal static List<HarnessMessage> CreateConversation(
        string instruction,
        ActiveConversationCompaction? compaction,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes) => CreateCompacted(
            WithCompactionAwareness(instruction),
            compaction?.ArchiveContent,
            compaction?.RecentContent,
            compaction?.Receipt,
            durableMessages,
            durableTools,
            candidateUserMessage,
            maximumContentBytes);

    private static string FormatCompactionReceipt(ConversationCompactionReceipt receipt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(receipt.ContextUsageBefore);
        ArgumentOutOfRangeException.ThrowIfNegative(receipt.ContextUsageAfter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(receipt.ContextUsageMaximum);
        ArgumentOutOfRangeException.ThrowIfNegative(receipt.ProtectedSuffixUsage);
        if (receipt.ContextUsageAfter >= receipt.ContextUsageBefore)
            throw new ArgumentException(
                "Compacted context usage must be less than its pre-compaction usage.", nameof(receipt));

        var unit = receipt.UsageUnit switch
        {
            "tokens" => "tokens",
            "utf8_bytes" => "UTF-8 bytes",
            _ => throw new ArgumentException(
                "Compaction receipt usage must be measured in tokens or UTF-8 bytes.",
                nameof(receipt))
        };
        var before = receipt.ContextUsageBefore.ToString("N0", CultureInfo.InvariantCulture);
        var after = receipt.ContextUsageAfter.ToString("N0", CultureInfo.InvariantCulture);
        var maximum = receipt.ContextUsageMaximum.ToString("N0", CultureInfo.InvariantCulture);
        var freed = (receipt.ContextUsageBefore - receipt.ContextUsageAfter)
            .ToString("N0", CultureInfo.InvariantCulture);
        var protectedSuffix = receipt.ProtectedSuffixUsage
            .ToString("N0", CultureInfo.InvariantCulture);
        return CompactionBoundaryPrefix +
               $"compaction-time context {before} -> {after} {unit} before this receipt " +
               $"(capacity {maximum}); {freed} freed; " +
               $"protected recent history {protectedSuffix} {unit}; retained history follows (individual tool results may be summarized).]";
    }

    internal static string WithCompactionAwareness(string instruction)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        if (instruction.Contains(CompactionAwarenessInstruction, StringComparison.Ordinal))
            return instruction;
        return instruction.Length == 0
            ? CompactionAwarenessInstruction
            : instruction + "\n\n" + CompactionAwarenessInstruction;
    }

    internal static void Validate(IReadOnlyList<HarnessMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var runtimeInstructionCount = 0;
        var pendingCallIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Kind == HarnessMessageKind.RuntimeInstruction)
            {
                runtimeInstructionCount++;
                if (runtimeInstructionCount > 1
                    || index + 1 >= messages.Count
                    || messages[index + 1].Kind != HarnessMessageKind.User)
                {
                    throw new InvalidOperationException(
                        "A Harness runtime instruction must appear exactly once immediately before a user message.");
                }
            }
            if (message.Kind == HarnessMessageKind.ToolResult)
            {
                if (!pendingCallIds.Remove(message.ToolCallId!))
                    throw new InvalidOperationException(
                        $"Harness transcript contains an orphan or repeated tool result '{message.ToolCallId}'.");
                continue;
            }

            if (pendingCallIds.Count > 0)
                throw new InvalidOperationException(
                    "Harness transcript did not provide every tool result before the next message.");
            if (message.Kind == HarnessMessageKind.Assistant)
                pendingCallIds.UnionWith(message.ToolCalls.Select(call => call.CallId));
        }

        if (pendingCallIds.Count > 0)
            throw new InvalidOperationException(
                "Harness transcript ended before every tool call received a result.");
    }

    internal static int MeasureUtf8(IReadOnlyList<HarnessMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var total = 0L;
        void Add(string? value)
        {
            if (value is null || total >= int.MaxValue) return;
            total = Math.Min(int.MaxValue, total + Encoding.UTF8.GetByteCount(value));
        }

        foreach (var message in messages)
        {
            Add(message.Content);
            Add(message.ToolCallId);
            foreach (var call in message.ToolCalls)
            {
                Add(call.CallId);
                Add(call.Name);
                Add(call.ArgumentsJson);
            }
        }
        return (int)total;
    }

    // The maximum is the selected provider transport's conversation text bound:
    // MaxConversationContextContentBytes for deferred chat providers,
    // MaxNativeContextContentBytes for native continuation.
    internal static void AddContextContentBytes(ref int aggregateBytes, string content,
        int maximumBytes = HarnessProviderLimits.MaxConversationContextContentBytes)
    {
        if (!TryAddContextContentBytes(ref aggregateBytes, content, maximumBytes))
        {
            throw new InvalidOperationException(
                $"Provider context exceeded the {maximumBytes / 1_048_576} MiB aggregate UTF-8 content limit.");
        }
    }

    internal static bool TryAddContextContentBytes(ref int aggregateBytes, string content,
        int maximumBytes = HarnessProviderLimits.MaxConversationContextContentBytes)
    {
        var contentBytes = Encoding.UTF8.GetByteCount(content);
        if (contentBytes > maximumBytes - aggregateBytes)
            return false;
        aggregateBytes += contentBytes;
        return true;
    }

    internal static string SummaryResultContent(string summary) =>
        "Durable summary of the earlier tool call/result pair: " +
        ExtractLegacyToolPairSummaryContent(summary);

    internal static string SummaryDerivedArguments() => JsonSerializer.Serialize(new
    {
        summaryDerived = true,
        source = "provider_pair_summary"
    });

    internal static string ExtractLegacyToolPairSummaryContent(string summary)
    {
        try
        {
            using var document = JsonDocument.Parse(summary);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("kind", out var kind)
                && kind.ValueKind == JsonValueKind.String
                && kind.GetString() == "provider_tool_pair_summary"
                && root.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(content.GetString()))
                return content.GetString()!.Trim();
        }
        catch (JsonException)
        {
            // New summaries are stored as plain text. Legacy envelopes are decoded above.
        }
        return summary.Trim();
    }

    private static void ValidateDurableIdentity(
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools)
    {
        if (durableMessages.Select(message => message.Id).Distinct().Count() != durableMessages.Count)
            throw new InvalidOperationException("Durable transcript contains duplicate message IDs.");
        if (durableTools.Select(tool => tool.Id).Distinct().Count() != durableTools.Count)
            throw new InvalidOperationException("Durable transcript contains duplicate tool-execution IDs.");
        if (durableMessages.Any(message => message.RunId is null && message.RunSequence is not null))
            throw new InvalidOperationException(
                "A durable message without a run cannot have a run sequence.");

        var messagesById = durableMessages.ToDictionary(message => message.Id);
        var assistantTurns = new Dictionary<Guid, Guid>();
        foreach (var tool in durableTools.Where(tool => tool.AssistantMessageId.HasValue))
        {
            var assistantId = tool.AssistantMessageId!.Value;
            if (!messagesById.ContainsKey(assistantId))
                throw new InvalidOperationException(
                    $"Durable turn group '{tool.TurnGroupId}' references a missing assistant message.");
            if (assistantTurns.TryGetValue(assistantId, out var existingTurn)
                && existingTurn != tool.TurnGroupId)
                throw new InvalidOperationException(
                    $"Durable assistant message '{assistantId}' is linked to multiple turn groups.");
            assistantTurns[assistantId] = tool.TurnGroupId;
        }
    }

    private sealed record DurableEnvelope(
        DateTime CreatedAt,
        int TieBreak,
        Guid Id,
        IReadOnlyList<DurableEntry> Entries);

    private sealed record DurableEntry(
        int RunSequence,
        int TieBreak,
        Guid Id,
        HarnessDurableMessage? Message,
        IReadOnlyList<HarnessDurableToolExecution>? Tools);
}
