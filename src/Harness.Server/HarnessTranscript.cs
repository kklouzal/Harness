using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

internal enum HarnessMessageKind
{
    Instruction,
    RuntimeInstruction,
    SkillGuidance,
    Guidance,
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

    // Set when the provider stopped at its output limit (finish_reason length)
    // while still writing this call. ArgumentsJson keeps the received prefix;
    // Core never runs such a call and answers it with a failed receipt.
    internal bool CutByOutputLimit { get; init; }

    // What a native provider told the model when it refused this call itself (an unknown name, arguments that are not JSON).
    // Core records the call as failed with these words and never runs it.
    internal string? Refusal { get; init; }

    // Stands in for the name of a call that had none that can be kept.
    internal const string Unnamed = "unnamed_tool";

    // An ID for a call that came without a usable one. Letters and digits only and nine of them, because some chat templates take no other.
    internal static string NewCallId() => Guid.NewGuid().ToString("N")[..9];

    internal static string OversizedArgumentsPlaceholder(int receivedBytes) => JsonSerializer.Serialize(
        $"Harness did not keep these tool arguments: {receivedBytes} bytes exceeded the {HarnessProviderLimits.MaxToolArgumentsBytes}-byte limit.");
}

internal sealed record HarnessToolCallStart(
    string CallId,
    string Name);

/// <summary>
/// A piece of a tool call the provider is still writing. Index names the call within the provider turn; ID and name may come
/// later than the first piece. Text continues the arguments. Dropped: the call broke off and will not come.
/// </summary>
internal sealed record HarnessToolCallDelta(int Index, string? CallId, string? Name, string Text, bool Dropped = false);

internal static class HarnessProviderLimits
{
    internal const int MaxToolCallIdLength = 200;
    internal const int MaxNativeIdLength = 500;
    internal const int MaxToolNameLength = 100;
    internal const int MaxToolArgumentsBytes = 65_536;
    internal const int MaxEmbeddingDimensions = 4_096;
    internal const int MaxEmbeddingChunks = 32;
    internal const int MaxEmbeddingInputTokens = 1_048_576;
    internal const int MaxAssistantContentBytes = 1_048_576;
    internal const int MaxReasoningContentBytes = 1_048_576;
    // Aggregate UTF-8 text of bounded auxiliary model inputs: summarizer sources,
    // memory curation and run steering. The main
    // conversation transcript has its own bounds below.
    internal const int MaxAggregateContextContentBytes = 1_048_576;
    // Main-conversation transcript text sent to a deferred (exact-token) provider.
    // Token usage, not this transport bound, must govern compaction: against the
    // largest supported window (1,048,576 tokens) it binds first only above
    // 8 UTF-8 bytes per token. Measured Qwen-family ratios were about 2.0 for a
    // production agent history, 4.3 for mixed code/docs/logs and at most 6.6 for
    // any single sampled file.
    internal const int MaxConversationContextContentBytes = 8_388_608;
    // Native-continuation transcript text. Without a tokenizer its maintenance
    // uses this as the explicitly labeled UTF-8 storage-pressure maximum. The
    // Codex app-server measures the escaped JSON request separately.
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
    // Encoded media input has its own transport allowance beside the text request.
    internal const int MaxMediaInputBytes = 29_360_128;
    internal const int MaxMediaRequestBytes = MaxConversationRequestBytes + MaxMediaInputBytes;
    internal const int MaxProviderStreamBytes = 67_108_864;
    // Upper bound for every configurable provider request timeout and for the
    // provider snapshots retained with runs and compactions. For a streamed reply it is
    // how long a provider may be silent: a cold prefill of a very long prompt, or a tool
    // call a server only sends whole, can be silent for more than the 900 s a new chat
    // provider starts with. A server that is gone is noticed sooner (ProviderHttp).
    internal const int MaxRequestTimeoutSeconds = 86_400;

    internal static int ConversationContextContentBytes(bool nativeContinuation) => nativeContinuation
        ? MaxNativeContextContentBytes
        : MaxConversationContextContentBytes;
}

internal sealed record HarnessToolDefinition(
    string Name,
    string Description,
    JsonElement InputSchema,
    // Default to decoder enforcement. A tool may opt out only when its own
    // admission/parser rejects invalid arguments before any effects. TensorFold
    // honors this selection; other providers retain their existing strict policy.
    bool RequiresStrictArguments = true,
    // Set for a selected MCP tool (docs/mcp.md): the dynamic family outside the static catalogues.
    McpToolBinding? Mcp = null)
{
    /// <summary>
    /// This tool with <paramref name="added"/> appended to its input schema's properties, in order: a variant whose JSON is
    /// the plain definition's with those properties added (the same bytes otherwise, so a cached prefix stays comparable).
    /// </summary>
    internal HarnessToolDefinition WithProperties(params (string Name, object Schema)[] added)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse(InputSchema.GetRawText())!.AsObject();
        var properties = (schema["properties"] ?? throw new InvalidOperationException($"{Name} has no properties.")).AsObject();
        foreach (var (name, value) in added) properties.Add(name, JsonSerializer.SerializeToNode(value));
        return this with { InputSchema = JsonSerializer.SerializeToElement(schema) };
    }
}

internal static class HarnessToolCatalog
{
    internal static readonly IReadOnlyList<HarnessToolDefinition> All = Array.AsReadOnly(
    new HarnessToolDefinition[]
    {
        ExecTool.ToolDefinition,
        PlaywrightPageTool.ToolDefinition,
        PlaywrightPageTool.ActDefinition,
        PlaywrightPageTool.InspectDefinition,
        WebSearchTool.ToolDefinition,
        WebFetchTool.ToolDefinition,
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
        ImageEditTool.ToolDefinition,
        ImageUpscaleTool.ToolDefinition,
        VideoGenerateTool.ToolDefinition,
        MediaViewTool.ToolDefinition,
        SkillLookupTool.ToolDefinition,
        SkillSaveTool.ToolDefinition,
        MemoryTools.SearchToolDefinition,
        MemoryTools.GetToolDefinition,
        MemoryTools.ListToolDefinition,
        MemoryTools.EditToolDefinition,
        CronTools.ListToolDefinition,
        CronTools.EditToolDefinition,
        YieldUntilTool.ToolDefinition,
        AskUserTool.ToolDefinition,
        SubagentTools.SubagentDefinition,
        TaskLedgerTool.ChatToolDefinition
    });

    // A subagent member gains team (it messages its parent and siblings; a root sends with subagent) and loses yield_until
    // (team wait is its timed wait), ask_user (it asks its parent, who is the user's liaison) and the ledger of what the user
    // asked for. One below the nesting limit
    // when it was created keeps subagent too (DelegatingChildTools); the class is fixed for the member's life, so its cached
    // prefix stays valid.
    internal static readonly IReadOnlyList<HarnessToolDefinition> ChildTools =
        Array.AsReadOnly(All
            .Where(tool => tool.Name is not (SubagentTools.SubagentName or YieldUntilTool.Name or AskUserTool.Name or TaskLedgerTool.Name))
            .Append(SubagentTools.TeamDefinition).ToArray());
    internal static readonly IReadOnlyList<HarnessToolDefinition> DelegatingChildTools =
        Array.AsReadOnly(All.Where(tool => tool.Name is not (YieldUntilTool.Name or AskUserTool.Name or TaskLedgerTool.Name)).Append(SubagentTools.TeamDefinition).ToArray());

    // A coding conversation's root catalogue: subagent also takes isolation (create) and discard_unmerged (retire)
    // (docs/design/subagents.md#isolated-worktree-members) and the ledger's part, and ledger has its lead's form. The rest is All.
    internal static readonly IReadOnlyList<HarnessToolDefinition> CodingRootTools =
        Array.AsReadOnly(All.Select(tool => tool.Name switch
        {
            SubagentTools.SubagentName => SubagentTools.LedgerSubagentDefinition,
            TaskLedgerTool.Name => TaskLedgerTool.ToolDefinition,
            _ => tool
        }).ToArray());
    internal static readonly IReadOnlyList<HarnessToolDefinition> CodingDelegatingChildTools =
        Array.AsReadOnly(DelegatingChildTools.Select(tool => tool.Name == SubagentTools.SubagentName ? SubagentTools.CodingSubagentDefinition : tool)
            .ToArray());

    // Known definitions support schema admission without advertising channel, coding or
    // language capabilities to conversations that do not currently have them. Where a tool has a
    // coding variant, the variant (a superset of its properties) is the known one.
    internal static readonly IReadOnlyList<HarnessToolDefinition> KnownTools =
        Array.AsReadOnly(CodingRootTools.Append(SubagentTools.TeamDefinition).Concat(GitTools.DelegatorDefinitions).Concat(CloakTools.Definitions).Concat(CloakTools.VoiceDefinitions)
            .Concat(LanguageTools.Definitions).Concat(NodeTools.DeviceDefinitions).Append(SshTool.ToolDefinition)
            .Append(GenerateAudioTool.ToolDefinition).Append(EbayTool.ToolDefinition).ToArray());

    // One stable list per (eBay keyset, own worktree, audio generation, SSH hosts, node tools, Cloak voice channel, role, Cloak binding,
    // coding conversation, language packs installed): the role's catalogue, then git tools (coding overlay, GAP-REPORT §3.1;
    // a delegating coding agent's git tools and subagent take subagent handles; a shared child works on its parent's
    // branch and receives git_inspect only, an isolated child owns its branch and gets all three), Cloak tools (plus cloak_music for
    // a bound voice channel), language tools, then device tools, then ssh, then generate_audio while an audio default is
    // configured, then ebay_search while an eBay keyset is enabled (docs/ebay.md). Node tools also add the node parameters to
    // the node-capable tools (companion specification 17.1); without them the list is unchanged.
    private static readonly IReadOnlyList<HarnessToolDefinition>[] Conversations = Combinations();

    private static IReadOnlyList<HarnessToolDefinition>[] Combinations()
    {
        // Half the lists carry node forms of the same few definitions, so each form's schema is made once and shared.
        var nodeForms = new Dictionary<HarnessToolDefinition, HarnessToolDefinition>(ReferenceEqualityComparer.Instance);
        HarnessToolDefinition NodeForm(HarnessToolDefinition tool)
        {
            if (!nodeForms.TryGetValue(tool, out var form)) nodeForms.Add(tool, form = NodeTools.WithNodeParameters(tool));
            return form;
        }
        return Enumerable.Range(0, 2048).Select(index => Combine(NodeForm, (index & 8) != 0, (index & 4) != 0, (index & 2) != 0, (index & 1) != 0,
            (index & 16) != 0, (index & 32) != 0, (index & 64) != 0, (index & 128) != 0, (index & 256) != 0, (index & 512) != 0,
            (index & 1024) != 0)).ToArray();
    }

    private static IReadOnlyList<HarnessToolDefinition> Combine(Func<HarnessToolDefinition, HarnessToolDefinition> nodeForm,
        bool child, bool cloak, bool coding, bool language, bool voice, bool nodes, bool ssh, bool audio, bool delegates, bool ownWorktree, bool ebay)
    {
        // An agent that owns its worktree (a coding root, or an isolated member) can fork isolated members and merge them:
        // its subagent takes isolation and discard_unmerged, its git tools ref and source. A member sharing its parent's
        // worktree inspects only, delegating or not (docs/design/subagents.md#isolated-worktree-members).
        var ownsWorktree = coding && (!child || ownWorktree);
        var role = !child ? ownsWorktree ? CodingRootTools : All
            : delegates ? ownsWorktree ? CodingDelegatingChildTools : DelegatingChildTools : ChildTools;
        if (!cloak && !coding && !language && !nodes && !ssh && !audio && !ebay) return role;
        var tools = role
            .Concat(!coding ? [] : !ownsWorktree ? GitTools.ChildDefinitions
                : role.Any(tool => tool.Name == SubagentTools.SubagentName) ? GitTools.DelegatorDefinitions : GitTools.Definitions)
            .Concat(cloak ? CloakTools.Definitions : [])
            .Concat(cloak && voice ? CloakTools.VoiceDefinitions : [])
            .Concat(language ? LanguageTools.Definitions : []);
        return Array.AsReadOnly((nodes
            ? tools.Select(nodeForm).Concat(NodeTools.DeviceDefinitions)
            : tools).Concat(ssh ? [SshTool.ToolDefinition] : []).Concat(audio ? [GenerateAudioTool.ToolDefinition] : [])
            .Concat(ebay ? [EbayTool.ToolDefinition] : []).ToArray());
    }

    // delegates: a member that may create members (meaningful for a subagent only). ownWorktree: the conversation codes in a
    // worktree of its own (always for a coding root; for a subagent, an isolated member).
    internal static IReadOnlyList<HarnessToolDefinition> ForConversation(bool isSubagent, bool cloakBound, bool coding = false,
        bool languageTools = false, bool cloakVoice = false, bool nodeTools = false, bool sshTools = false, bool audioTools = false,
        bool delegates = false, bool ownWorktree = false, bool ebayTools = false) =>
        Conversations[(ebayTools ? 1024 : 0) + (coding && isSubagent && ownWorktree ? 512 : 0) + (isSubagent && delegates ? 256 : 0) + (audioTools ? 128 : 0)
            + (sshTools ? 64 : 0) + (nodeTools ? 32 : 0) + (cloakBound && cloakVoice ? 16 : 0) + (isSubagent ? 8 : 0) + (cloakBound ? 4 : 0)
            + (coding ? 2 : 0) + (languageTools ? 1 : 0)];

    // Catalogues are rebuilt per run from the static lists plus the run's MCP snapshot, so change
    // detection compares what is advertised rather than list identity.
    internal static bool StructurallyEqual(IReadOnlyList<HarnessToolDefinition> left, IReadOnlyList<HarnessToolDefinition> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            var (a, b) = (left[index], right[index]);
            if (!ReferenceEquals(a, b) && (a.Name != b.Name || a.Description != b.Description
                    || a.RequiresStrictArguments != b.RequiresStrictArguments || a.Mcp != b.Mcp
                    || !JsonElement.DeepEquals(a.InputSchema, b.InputSchema)))
                return false;
        }
        return true;
    }

    internal static string ContinuationFingerprint(
        ProviderConfig provider,
        string providerScope,
        string systemPrompt,
        IReadOnlyList<HarnessToolDefinition>? effectiveTools = null)
    {
        var selectStrictness = provider.Type == ProviderTypes.TensorFold;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            contractVersion = 2,
            provider.Id,
            provider.Type,
            provider.Model,
            // Use for routes work; it never changes a generation.
            ConfigurationJson = ProviderUsage.WithoutRouting(provider.ConfigurationJson),
            providerScope,
            systemPrompt,
            tools = (effectiveTools ?? All).Select(tool => selectStrictness
                ? (object)new { tool.Name, tool.Description, schema = tool.InputSchema, strict = tool.RequiresStrictArguments }
                : new { tool.Name, tool.Description, schema = tool.InputSchema })
        });
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }
}

internal sealed record HarnessToolResult(string Content, bool Success, bool ContextCheckpointRequested = false,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessImageInput? Image = null,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessVideoInput? Video = null,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessMediaSnapshot? MediaPreview = null,
    [property: System.Text.Json.Serialization.JsonIgnore] HarnessAudioInput? Audio = null);

internal sealed record HarnessOutputItem(bool Reasoning, string Content);

/// <param name="Step">
/// Equal for the calls one model response asked for, or null when the native provider's messages do not tell.
/// </param>
internal sealed record HarnessToolInvocation(
    HarnessToolCall Call,
    IReadOnlyList<HarnessOutputItem> PrecedingOutput,
    string? Step = null);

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
// UsageUpdatedCallback observes validated native usage between tool callbacks and
// before a failed terminal result: its billing fields are the cumulative billed usage
// of this provider call so far (recorded if the call then fails), and
// ContextTokens/ContextMaximumTokens describe occupancy.
internal sealed record HarnessTurnRequest(
    IReadOnlyList<HarnessMessage> Messages,
    string SelectedModel,
    string? ContinuationId = null,
    IReadOnlyList<HarnessToolDefinition>? Tools = null,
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
    Action<HarnessTurnUsage>? UsageUpdatedCallback = null,
    GuidanceTransport? Guidance = null,
    HarnessProviderRequestLane RequestLane = HarnessProviderRequestLane.ForegroundConversation,
    // Captured before choosing native continuation. A provider must validate
    // this account/configuration scope under its execution admission before
    // resuming an existing native session across an authentication change.
    string? ContinuationScope = null,
    // An explicit sampling seed (OpenAI `seed`) for executors that declare
    // SupportsSamplingSeed; null keeps the provider's own seeding.
    int? SamplingSeed = null,
    // The run this turn was admitted under, which a native bridge call is bound to.
    Guid? RunId = null,
    // The last message is the assistant reply a provider outage interrupted: the provider continues it (vLLM
    // continue_final_message) instead of starting a new turn. Only for executors that declare
    // SupportsAssistantContinuation.
    bool ContinueFinalMessage = false,
    // Whose usage statistics this call counts toward and why (docs/usage.md).
    ProviderCallAttribution? Attribution = null,
    // Takes the write of a succeeded call's statistics, so that the caller can go on beside it; null: the call waits for it.
    Action<Task>? StatisticsWrite = null,
    // ContinuationId is the thread of the conversation this one was branched from: the turn goes into a new thread that has
    // that one's turns up to this one (NativeThreads).
    string? ContinuationForkTurnId = null,
    // The pieces of tool calls as they are written, for display only. No call is taken from them, and they do not decide
    // whether a failed attempt may be repeated; ToolCallStartedCallback does.
    Func<HarnessToolCallDelta, ValueTask>? ToolCallDeltaCallback = null);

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
    int TotalTokens,
    // Within PromptTokens, when the provider reported its cache hits (usage details or native timings) and writes.
    long? CachedPromptTokens = null,
    long? CacheWritePromptTokens = null);

internal sealed record HarnessTextCompletion(
    string Content,
    HarnessFinishReason FinishReason,
    HarnessTextUsage? Usage,
    // Preserve the selected private function and its call ID for same-observation
    // tool feedback. It is not a foreground tool execution or a ledger mutation.
    HarnessToolCall? FunctionCall = null,
    // The reply's native timings, read like a stream's (OpenAiChatStreamParser.ReadCompletionTelemetry).
    HarnessProviderMetrics? ProviderMetrics = null);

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

internal sealed record HarnessPartialTurn(string? Content, string? ReasoningContent, NativeKeptTurn? Kept = null);

/// <summary>A native thread that can go on after a turn that ended early, because the provider confirmed how it ended. It holds
/// that turn's input, everything the turn finished, the partial reply and the results of <paramref name="AnsweredCalls"/> tool
/// calls. Without a <paramref name="NativeTurnId"/> the turn never began, and the thread is as it was before it.</summary>
internal sealed record NativeKeptTurn(string ContinuationId, string? NativeTurnId, int AnsweredCalls);

internal interface IHarnessProviderStreamFailure
{
    HarnessPartialTurn PartialTurn { get; }
}

internal interface IHarnessCompletionLimitFailure : IHarnessProviderStreamFailure
{
    HarnessTurnUsage? Usage { get; }
    HarnessProviderMetrics? ProviderMetrics => null;
    // Tool calls the provider had begun when it stopped, each marked CutByOutputLimit.
    IReadOnlyList<HarnessToolCall> CutToolCalls => [];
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
    // Separate assistant analysis is replayed only by a provider profile whose
    // template requires it. It is never converted into visible message content.
    internal string? ReasoningContent { get; private init; }
    internal HarnessReasoningReference? ReasoningSource { get; private init; }
    internal Guid? SourceMessageId { get; private init; }
    // Set on a rebuilt message that was delivered during its run. Like the live one it has no SourceMessageId, so
    // nothing that belongs to the run's input message (status, instructions, skills) is placed at it.
    internal DeliveredInputSource? Delivery { get; private init; }
    internal SkillGuidanceReference? Skill { get; private init; }
    internal bool OptionalSkill { get; private init; }
    // What a new attached skill's guidance says instead when the whole text does not fit (SkillForms.GiveWay).
    internal string? SkillCard { get; private init; }
    internal DateTimeOffset? GuidanceCreatedAt { get; private init; }
    // The wire role of a Guidance message; a SkillGuidance message keeps its own in Skill.
    internal bool SystemRole { get; private init; }
    // A persisted runtime status frame (RuntimeStatusFrames), as opposed to a
    // transient runtime instruction that a later projection may replace; or a user message with one before its text.
    internal bool RuntimeStatusFrame { get; private init; }
    // On the instruction of a conversation's prompt: the day its context window began, in the instance's time zone. It goes to a chat
    // template that writes a date at the start of the prompt (ProviderThinkingProfile.ApplyTemplate).
    internal DateOnly? ContextDay { get; private init; }
    internal string? ToolCallId { get; }
    internal IReadOnlyList<HarnessToolCall> ToolCalls { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal HarnessImageInput? Image { get; private init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal HarnessVideoInput? Video { get; private init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal HarnessAudioInput? Audio { get; private init; }
    internal bool HasMediaInput => Image is not null || Video is not null || Audio is not null;

    internal static HarnessMessage Instruction(string content) =>
        new(HarnessMessageKind.Instruction, RequireContent(content), null, []);

    internal static HarnessMessage RuntimeInstruction(string content) =>
        new(HarnessMessageKind.RuntimeInstruction, RequireContent(content), null, []);

    internal static HarnessMessage PersistedRuntimeStatus(string content) =>
        new(HarnessMessageKind.RuntimeInstruction, RequireContent(content), null, []) { RuntimeStatusFrame = true };

    internal static HarnessMessage SkillGuidance(string content, SkillGuidanceReference? skill = null, bool optional = false, string? card = null) =>
        new(HarnessMessageKind.SkillGuidance, RequireContent(content), null, []) { Skill = skill, OptionalSkill = optional, SkillCard = card, GuidanceCreatedAt = skill?.CreatedAt };

    internal HarnessMessage AsSkillCard() =>
        SkillGuidance(SkillCard ?? throw new InvalidOperationException("This guidance has no card."),
            Skill! with { Form = SkillForm.AttachedCard }, optional: true);

    internal HarnessMessage WithSource(Guid id) =>
        new(Kind, Content, ToolCallId, ToolCalls) { SourceMessageId = id, ReasoningContent = ReasoningContent, ReasoningSource = ReasoningSource, Image = Image, Video = Video, Audio = Audio, Skill = Skill, OptionalSkill = OptionalSkill, SystemRole = SystemRole, GuidanceCreatedAt = GuidanceCreatedAt, RuntimeStatusFrame = RuntimeStatusFrame, ContextDay = ContextDay, Delivery = Delivery };

    internal HarnessMessage WithContent(string content) =>
        new(Kind, RequireContent(content), ToolCallId, ToolCalls) { SourceMessageId = SourceMessageId, ReasoningContent = ReasoningContent, ReasoningSource = ReasoningSource, Image = Image, Video = Video, Audio = Audio, Skill = Skill, OptionalSkill = OptionalSkill, SystemRole = SystemRole, GuidanceCreatedAt = GuidanceCreatedAt, RuntimeStatusFrame = RuntimeStatusFrame, ContextDay = ContextDay, Delivery = Delivery };

    /// <summary>With a persisted runtime status before its text, where the provider takes no system message there.</summary>
    internal HarnessMessage WithRuntimeStatus(string status) => WithContent(status + "\n\n" + Content) with { RuntimeStatusFrame = true };

    internal HarnessMessage WithContextDay(DateOnly day) => this with { ContextDay = day };

    internal HarnessMessage WithoutReasoning() => this with { ReasoningContent = null };
    internal HarnessMessage WithoutMedia() => this with { Image = null, Video = null, Audio = null };
    internal HarnessMessage WithMediaOf(HarnessMessage other) => this with { Image = other.Image, Video = other.Video, Audio = other.Audio };

    internal HarnessMessage WithReasoningSource(HarnessReasoningReference? reference)
    {
        if (reference is not null && (Kind != HarnessMessageKind.Assistant || reference.Utf8Bytes is <= 0 or > HarnessProviderLimits.MaxReasoningContentBytes
            || ReasoningContent is not null && Encoding.UTF8.GetByteCount(ReasoningContent) != reference.Utf8Bytes))
            throw new InvalidOperationException("Invalid durable assistant reasoning reference.");
        return this with { ReasoningSource = reference };
    }

    internal HarnessMessage WithRestoredReasoning(string content)
    {
        if (ReasoningSource is not { } reference || !TextBounds.IsPersistable(content)
            || Encoding.UTF8.GetByteCount(content) != reference.Utf8Bytes)
            throw new ProviderProtocolException("Durable reasoning did not match its bounded reference.");
        return this with { ReasoningContent = content };
    }

    internal static HarnessMessage Guidance(string content, bool systemRole = false) =>
        new(HarnessMessageKind.Guidance, RequireContent(content), null, []) { SystemRole = systemRole };

    internal static HarnessMessage User(string content) =>
        new(HarnessMessageKind.User, RequireContent(content), null, []);

    internal static HarnessMessage Delivered(DeliveredInputSource source) =>
        new(HarnessMessageKind.User, RequireContent(source.Text), null, []) { Delivery = source };

    internal static HarnessMessage Assistant(
        string? content,
        IReadOnlyList<HarnessToolCall>? toolCalls = null,
        string? reasoningContent = null)
    {
        var calls = toolCalls?.ToArray() ?? [];
        if (content is null && calls.Length == 0)
            throw new ArgumentException(
                "An assistant message requires content or at least one tool call.", nameof(content));
        ValidateToolCalls(calls);
        if (reasoningContent is not null && (!TextBounds.IsPersistable(reasoningContent)
            || Encoding.UTF8.GetByteCount(reasoningContent) > HarnessProviderLimits.MaxReasoningContentBytes))
            throw new ArgumentException("Assistant reasoning must be persistable text within its UTF-8 byte limit.", nameof(reasoningContent));
        return new(HarnessMessageKind.Assistant, content, null, calls) { ReasoningContent = reasoningContent };
    }

    internal static HarnessMessage ToolResult(string toolCallId, string content, HarnessImageInput? image = null, HarnessVideoInput? video = null, HarnessAudioInput? audio = null)
    {
        if (string.IsNullOrWhiteSpace(toolCallId))
            throw new ArgumentException("A tool result requires a call ID.", nameof(toolCallId));
        return new HarnessMessage(
            HarnessMessageKind.ToolResult,
            RequireContent(content),
            toolCallId,
            [])
        { Image = image, Video = video, Audio = audio };
    }

    // The native worker's side of the bridge: the same message the server admitted, field for field.
    internal static HarnessMessage Rehydrate(
        HarnessMessageKind kind, string? content, string? toolCallId, IReadOnlyList<HarnessToolCall> toolCalls,
        string? reasoningContent, Guid? sourceMessageId, SkillGuidanceReference? skill, bool optionalSkill,
        DateTimeOffset? guidanceCreatedAt, bool systemRole, bool runtimeStatusFrame, HarnessImageInput? image)
    {
        if (!Enum.IsDefined(kind) || kind != HarnessMessageKind.Assistant && content is null)
            throw new ArgumentException("A bridged message has no content.", nameof(content));
        ValidateToolCalls(toolCalls);
        return new(kind, content, toolCallId, toolCalls)
        {
            ReasoningContent = reasoningContent,
            SourceMessageId = sourceMessageId,
            Skill = skill,
            OptionalSkill = optionalSkill,
            GuidanceCreatedAt = guidanceCreatedAt,
            SystemRole = systemRole,
            RuntimeStatusFrame = runtimeStatusFrame,
            Image = image
        };
    }

    internal static HarnessMessage FromStoredText(string role, string content, string? reasoningContent = null)
    {
        if (reasoningContent is not null && role != "assistant")
            throw new InvalidOperationException("Separate reasoning can belong only to an assistant message.");
        return role switch
        {
            "system" => Instruction(content),
            "user" => User(content),
            "assistant" => Assistant(content, reasoningContent: reasoningContent),
            _ => throw new InvalidOperationException($"Unsupported durable message role '{role}'.")
        };
    }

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
    DateTime CreatedAt,
    string? ReasoningContent = null,
    HarnessReasoningReference? ReasoningSource = null)
{
    // A compacted-prefix row loaded without its payload (CompactedHistoryPayload): its
    // metadata keeps grouping exact; ConversationCompactionProjection.Apply never returns it.
    internal bool PayloadOmitted { get; init; }

    // The parts of Content that were delivered during the run, in order. Content is always the whole stored text.
    internal IReadOnlyList<DeliveredInput> Delivered { get; init; } = [];

    // The message as the run's first request carried it.
    internal string InitialContent => DeliveredInput.Without(Content, Delivered);

    internal string DeliveredText(DeliveredInput part) => Content[part.Start..part.End].TrimStart('\n');

    // Shared by foreground context, context estimates and conversation compaction.
    // omittedColumn names the loader's CompactedHistoryPayload flag column.
    internal static HarnessDurableMessage Read(DbDataReader reader, int? omittedColumn = null)
    {
        if (omittedColumn is int column && reader.GetBoolean(column))
            return new(reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetString(3), "", reader.GetDateTime(5))
            { PayloadOmitted = true };
        var content = reader.GetString(4); // Once: each call decodes the whole text again.
        return new(reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetString(3), content, reader.GetDateTime(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), HarnessReasoningReference.Read(reader, 7))
        { Delivered = DeliveredInput.Read(reader.IsDBNull(8) ? null : reader.GetString(8), content) };
    }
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
    string? ReceivedToolName = null,
    string? ReasoningContent = null,
    HarnessReasoningReference? ReasoningSource = null)
{
    // ToolName is the tool that ran (provider_tool_name). ArgumentsJson and
    // ResultContent are the model-facing replay forms: a corrected call replays
    // the provider's original arguments and its result carries the correction
    // note; ReceivedToolName is the provider's spelling of a near-miss name.
    internal string ReplayToolName => ReceivedToolName ?? ToolName;

    // As HarnessDurableMessage.PayloadOmitted.
    internal bool PayloadOmitted { get; init; }

    internal HarnessToolCall ReplayCall(string argumentsJson) =>
        new(CallId, ReplayToolName, argumentsJson)
        {
            ExecutedName = ReceivedToolName is null ? null : ToolName
        };

    // These three completed-history queries share one fixed column contract: the
    // twelve columns read below, then provider_received_tool_name,
    // provider_received_arguments_json, provider_correction_note and the
    // separately associated assistant reasoning.
    // Live tool-pair maintenance has different status/raw-payload semantics and
    // deliberately keeps its own reader.
    internal static HarnessDurableToolExecution Read(DbDataReader reader, DateTime? compactedAt, int? omittedColumn = null)
    {
        if (omittedColumn is int column && reader.GetBoolean(column))
            return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4),
                "", "", false, reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.GetDateTime(10))
            { PayloadOmitted = true };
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
            receivedName,
            reader.IsDBNull(15) ? null : reader.GetString(15), HarnessReasoningReference.Read(reader, 16));
    }
}

internal sealed record HarnessReasoningReference(Guid Id, int Utf8Bytes)
{
    internal static HarnessReasoningReference? Read(DbDataReader reader, int column)
    {
        if (reader.IsDBNull(column)) return null;
        using var document = JsonDocument.Parse(reader.GetString(column));
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id) || !id.TryGetGuid(out var value)
            || !root.TryGetProperty("utf8_bytes", out var bytes) || !bytes.TryGetInt32(out var length)
            || length is <= 0 or > HarnessProviderLimits.MaxReasoningContentBytes)
            throw new ProviderProtocolException("Invalid durable reasoning reference.");
        return new(value, length);
    }
}

internal static class HarnessReasoningReplaySql
{
    // Deferred turns persist one analysis row directly before their assistant
    // message, or directly before the first tool when there is no visible text.
    // Both the run identity and sequence are authoritative; timestamps are not.
    // Native Codex analysis belongs to its app-server continuation and cannot be
    // reconstructed as a chat message without its encrypted/native item identity.
    internal const string MessageContent = "NULL::text";
    internal static readonly string MessageReference = Reference("m", "m.role='assistant'");

    internal const string ToolContent = "NULL::text";
    internal static string ToolReference(string alias) => Reference(alias, $"{alias}.assistant_message_id IS NULL");

    // The sequence before the row's comes from a subquery of its own: under the row policy an index condition may only use
    // functions that are leakproof, which integer subtraction is not, and all reasoning of the conversation was read instead.
    private static string Reference(string alias, string belongs) => $"""
        (SELECT jsonb_build_object('id',reasoning.id,'utf8_bytes',octet_length(reasoning.content))::text
         FROM (SELECT {alias}.run_sequence-1 AS run_sequence OFFSET 0) before
         INNER JOIN reasoning_messages reasoning ON reasoning.run_id={alias}.run_id AND reasoning.run_sequence=before.run_sequence
         INNER JOIN runs reasoning_run ON reasoning_run.id=reasoning.run_id
         WHERE @include_reasoning AND {belongs}
           AND reasoning.owner_user_id={alias}.owner_user_id AND reasoning.conversation_id={alias}.conversation_id
           AND reasoning_run.provider_type IN ('llama.cpp','vllm','tensorfold'))
        """;
}

internal static class HarnessReasoningReplay
{
    // Match the provider's user-role boundaries, including guidance carriers and
    // the media supplement emitted only after all sibling tool results.
    internal static int LastUserBoundary(IReadOnlyList<HarnessMessage> messages)
    {
        var last = -1;
        var pendingMedia = false;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Kind == HarnessMessageKind.User
                || message.Kind == HarnessMessageKind.Guidance && !message.SystemRole
                || message.Kind == HarnessMessageKind.SkillGuidance && message.Skill?.SystemRole != true)
                last = index;
            pendingMedia |= message.HasMediaInput;
            if (pendingMedia && (index + 1 == messages.Count || messages[index + 1].Kind != HarnessMessageKind.ToolResult))
            {
                last = index;
                pendingMedia = false;
            }
        }
        return last;
    }

    internal static void ProjectMessages(List<HarnessMessage> messages, ProviderReasoningReplayPolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        if (policy == ProviderReasoningReplayPolicy.Preserve) return;
        var lastUser = policy == ProviderReasoningReplayPolicy.CurrentUserTurn
            ? LastUserBoundary(messages) : -1;
        for (var index = 0; index < messages.Count; index++)
            if (messages[index] is { ReasoningContent: not null, ReasoningSource: not null } message
                && !(policy == ProviderReasoningReplayPolicy.CurrentUserTurn && index > lastUser))
                messages[index] = message.WithoutReasoning();
    }

    internal static bool Includes(IReadOnlyList<HarnessMessage> messages, int index, ProviderReasoningReplayPolicy policy,
        int lastUserBoundary) => policy switch
        {
            ProviderReasoningReplayPolicy.Preserve => true,
            ProviderReasoningReplayPolicy.CurrentUserTurn => index > lastUserBoundary,
            ProviderReasoningReplayPolicy.Unknown => false,
            _ => throw new ArgumentOutOfRangeException(nameof(policy))
        };

    internal static async Task MaterializeAsync(List<HarnessMessage> messages, ProviderReasoningReplayPolicy policy,
        string connectionString, Guid owner, Guid conversation, Guid scope, CancellationToken token)
    {
        var boundary = LastUserBoundary(messages);
        // Tool arguments and identifiers have a separate request budget; they do
        // not consume the established conversation content allowance. Both raw
        // text bounds are necessary before restoring strings, while the provider
        // serializer still bounds the complete escaped/framed request afterward.
        var contentBytes = 0L;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Content is not null) contentBytes += Encoding.UTF8.GetByteCount(message.Content);
            if (Includes(messages, index, policy, boundary))
                contentBytes += message.ReasoningSource?.Utf8Bytes
                    ?? (message.ReasoningContent is null ? 0 : Encoding.UTF8.GetByteCount(message.ReasoningContent));
            if (contentBytes > HarnessProviderLimits.MaxConversationContextContentBytes)
                throw new ProviderProtocolException("Provider context exceeded the aggregate UTF-8 content limit while restoring reasoning.");
        }
        if (HarnessTranscript.MeasureUtf8(messages, policy) > HarnessProviderLimits.MaxConversationRequestBytes)
            throw new ProviderProtocolException("Provider context exceeded the aggregate UTF-8 request limit while restoring reasoning.");
        var needed = new Dictionary<Guid, HarnessReasoningReference>();
        var staged = messages.ToArray();
        for (var index = 0; index < staged.Length; index++)
        {
            var message = staged[index];
            if (!Includes(messages, index, policy, boundary))
            {
                if (message.ReasoningSource is not null && message.ReasoningContent is not null)
                    staged[index] = message.WithoutReasoning();
                continue;
            }
            if (message.ReasoningContent is null && message.ReasoningSource is { } reference)
            {
                if (!needed.TryAdd(reference.Id, reference))
                    throw new ProviderProtocolException("A reasoning reference appeared more than once in the provider transcript.");
            }
        }
        var restored = new Dictionary<Guid, string>();
        if (needed.Count > 0)
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                SELECT reasoning.id,octet_length(reasoning.content),reasoning.content
                FROM reasoning_messages reasoning INNER JOIN runs source ON source.id=reasoning.run_id
                WHERE reasoning.id=ANY(@ids) AND reasoning.owner_user_id=@owner
                  AND reasoning.conversation_id=@conversation AND source.execution_scope_id=@scope
                  AND source.provider_type IN ('llama.cpp','vllm','tensorfold');
                """, connection);
            command.Parameters.AddWithValue("ids", needed.Keys.ToArray());
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("scope", scope);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetGuid(0);
                if (!needed.TryGetValue(id, out var reference) || reader.GetInt32(1) != reference.Utf8Bytes)
                    throw new ProviderProtocolException("Durable reasoning did not match its bounded reference.");
                var content = reader.GetString(2);
                if (!TextBounds.IsPersistable(content) || Encoding.UTF8.GetByteCount(content) != reference.Utf8Bytes)
                    throw new ProviderProtocolException("Durable reasoning did not match its bounded reference.");
                restored.Add(id, content);
            }
            if (restored.Count != needed.Count)
                throw new ProviderProtocolException("A required durable reasoning reference was missing or outside this execution scope.");
        }
        for (var index = 0; index < staged.Length; index++)
            if (staged[index].ReasoningContent is null && staged[index].ReasoningSource is { } reference
                && Includes(messages, index, policy, boundary))
                staged[index] = staged[index].WithRestoredReasoning(restored[reference.Id]);
        for (var index = 0; index < staged.Length; index++) messages[index] = staged[index];
    }

    internal static ProjectedConversationHistory Project(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        ProviderReasoningReplayPolicy policy,
        bool candidateUserMessage = false)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        if (policy == ProviderReasoningReplayPolicy.Preserve
            || !messages.Any(message => message.ReasoningContent is not null || message.ReasoningSource is not null)
                && !tools.Any(tool => tool.ReasoningContent is not null || tool.ReasoningSource is not null)) return new(messages, tools);
        HarnessDurableMessage? lastUser = null;
        if (policy == ProviderReasoningReplayPolicy.CurrentUserTurn && !candidateUserMessage)
        {
            // Same envelope ordering as Create: ordinary records by their own
            // creation time/ID, complete run blocks by their sequence-zero anchor.
            var anchors = messages.Where(message => message.RunId.HasValue)
                .GroupBy(message => message.RunId!.Value)
                .ToDictionary(group => group.Key, group => group.Single(message => message.RunSequence == 0).CreatedAt);
            lastUser = messages.Where(message => message.Role == "user")
                .OrderBy(message => message.RunId is { } run ? anchors[run] : message.CreatedAt)
                .ThenBy(message => message.RunId.HasValue ? 1 : 0)
                .ThenBy(message => message.RunId ?? message.Id)
                .ThenBy(message => message.RunSequence ?? 0)
                .LastOrDefault();
        }
        // What was delivered during the run is a user message after the work it followed.
        var boundary = lastUser is null ? null : lastUser.Delivered.Select(part => (int?)part.AfterSequence)
            .Append(lastUser.RunSequence).Max();
        bool InCurrentTurn(Guid? run, int? sequence) => lastUser?.RunId is { } current
            && run == current && sequence > boundary;
        return new(
            messages.Select(message => message.ReasoningContent is null && message.ReasoningSource is null
                || policy == ProviderReasoningReplayPolicy.CurrentUserTurn && InCurrentTurn(message.RunId, message.RunSequence)
                ? message : message with { ReasoningContent = null, ReasoningSource = null }).ToArray(),
            tools.Select(tool => tool.ReasoningContent is null && tool.ReasoningSource is null
                || policy == ProviderReasoningReplayPolicy.CurrentUserTurn && InCurrentTurn(tool.RunId, tool.RunSequence)
                ? tool : tool with { ReasoningContent = null, ReasoningSource = null }).ToArray());
    }

}

internal static class HarnessTranscript
{
    internal const string CompactionAwarenessInstruction =
        "History/tools may be summarized; save facts. Skill notices: advisory, not proof or permission; absence does not retract requirements. Tool errors can follow effects: inspect before retrying. Use context_status/context_compact as useful. For code, build early; test edited artifacts with assertions that fail. Stubs/syntax are not browser proof. Report checks and gaps.";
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
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        ArgumentNullException.ThrowIfNull(durableMessages);
        ArgumentNullException.ThrowIfNull(durableTools);

        ValidateDurableIdentity(durableMessages, durableTools);
        var replay = HarnessReasoningReplay.Project(durableMessages, durableTools, replayPolicy, candidateUserMessage is not null);
        durableMessages = replay.Messages;
        durableTools = replay.Tools;
        var messagesById = durableMessages.ToDictionary(message => message.Id);

        var aggregateContentBytes = 0;
        AddContextContentBytes(ref aggregateContentBytes, instruction, maximumContentBytes);
        var result = new List<HarnessMessage> { HarnessMessage.Instruction(instruction) };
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
            // Unique, as checked above: what follows a position is its neighbour here.
            var messageSequences = messages.Select(message => message.RunSequence!.Value).Order().ToArray();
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
                    && messagesById[assistantId] is var assistant
                    && (!string.Equals(assistant.Role, "assistant", StringComparison.Ordinal)
                        || assistant.RunId != runId
                        || assistant.RunSequence is not int assistantSequence
                        || assistantSequence > orderedToolSequences[0]
                        || Array.BinarySearch(messageSequences, assistantSequence) + 1 is var next && next < messageSequences.Length
                            && messageSequences[next] <= orderedToolSequences[^1]))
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
                            ? messagesById[assistantId].RunSequence
                            : null;
                        return new DurableEntry(
                            linkedAssistantSequence ?? ordered[0].RunSequence,
                            1,
                            ordered[0].Id,
                            null,
                            ordered);
                    }))
                // A turn group is one entry at its first sequence, so what arrived during it follows it whole.
                .Concat(messages.SelectMany(message => message.Delivered.Select(part =>
                    new DurableEntry(part.AfterSequence, 2, message.Id, message, null, part))))
                .OrderBy(entry => entry.RunSequence)
                .ThenBy(entry => entry.TieBreak)
                .ThenBy(entry => entry.Delivered?.Start)
                .ThenBy(entry => entry.Id)
                .ToArray();
            envelopes.Add(new DurableEnvelope(createdAt, 1, runId, entries));
        }

        foreach (var entry in envelopes.OrderBy(envelope => envelope.CreatedAt)
                     .ThenBy(envelope => envelope.TieBreak)
                     .ThenBy(envelope => envelope.Id)
                     .SelectMany(envelope => envelope.Entries))
        {
            if (entry is { Message: { } input, Delivered: { } part })
            {
                var text = input.DeliveredText(part);
                AddContextContentBytes(ref aggregateContentBytes, text, maximumContentBytes);
                result.Add(HarnessMessage.Delivered(new(input.Id, part, text)));
                continue;
            }
            if (entry.Message is { } message)
            {
                var content = message.InitialContent;
                AddContextContentBytes(ref aggregateContentBytes, content, maximumContentBytes);
                if (message.ReasoningContent is { } reasoning)
                    AddContextContentBytes(ref aggregateContentBytes, reasoning, maximumContentBytes);
                result.Add(HarnessMessage.FromStoredText(message.Role, content, message.ReasoningContent)
                    .WithReasoningSource(message.ReasoningSource).WithSource(message.Id));
                continue;
            }

            var tools = entry.Tools!;
            var assistantId = tools[0].AssistantMessageId;
            var linkedAssistant = assistantId is { } linkedId ? messagesById[linkedId] : null;
            var assistantContent = linkedAssistant?.Content;
            if (assistantContent is not null)
                AddContextContentBytes(ref aggregateContentBytes, assistantContent, maximumContentBytes);
            var assistantReasoning = linkedAssistant is null ? tools[0].ReasoningContent : linkedAssistant.ReasoningContent;
            var assistantReasoningSource = linkedAssistant is null ? tools[0].ReasoningSource : linkedAssistant.ReasoningSource;
            if (assistantReasoning is not null)
                AddContextContentBytes(ref aggregateContentBytes, assistantReasoning, maximumContentBytes);
            var replays = tools.Select(tool => ToolCallReplay.Create(
                tool.ReplayCall(tool.IsSummary ? SummaryDerivedArguments() : tool.ArgumentsJson))).ToArray();
            var assistantMessage = HarnessMessage.Assistant(assistantContent,
                replays.Select(replay => replay.Call).ToArray(), assistantReasoning).WithReasoningSource(assistantReasoningSource);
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
        string? candidateUserMessage = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve) => CreateCompacted(
            instruction, archiveSummary, recentSummary, null,
            durableMessages, durableTools, candidateUserMessage, replayPolicy: replayPolicy);

    internal static List<HarnessMessage> CreateCompacted(
        string instruction,
        string? archiveSummary,
        string? recentSummary,
        ConversationCompactionReceipt? receipt,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        var result = Create(
            instruction, durableMessages, durableTools, candidateUserMessage, maximumContentBytes, replayPolicy);
        var aggregateContentBytes = result.Sum(message =>
            (message.Content is null ? 0 : Encoding.UTF8.GetByteCount(message.Content))
            + (message.ReasoningContent is null ? 0 : Encoding.UTF8.GetByteCount(message.ReasoningContent)));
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
        string? candidateUserMessage = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve) => CreateCompacted(
            WithCompactionAwareness(instruction),
            archiveSummary,
            recentSummary,
            durableMessages,
            durableTools,
            candidateUserMessage, replayPolicy);

    internal static List<HarnessMessage> CreateConversation(
        string instruction,
        ActiveConversationCompaction? compaction,
        IReadOnlyList<HarnessDurableMessage> durableMessages,
        IReadOnlyList<HarnessDurableToolExecution> durableTools,
        string? candidateUserMessage = null,
        int maximumContentBytes = HarnessProviderLimits.MaxConversationContextContentBytes,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        var result = CreateCompacted(
            WithCompactionAwareness(instruction),
            compaction?.ArchiveContent,
            compaction?.RecentContent,
            compaction?.Receipt,
            durableMessages,
            durableTools,
            candidateUserMessage,
            maximumContentBytes, replayPolicy);
        // The context window began with its compaction, else with the conversation's first message.
        var began = compaction is null ? durableMessages.Min(message => (DateTime?)message.CreatedAt) : compaction.CompletedAt;
        if (began is { } at) result[0] = result[0].WithContextDay(InstanceTimeZone.Day(at, InstanceTimeZone.Current));
        return result;
    }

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
        var transientRuntimeInstructionCount = 0;
        var pendingCallIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Kind == HarnessMessageKind.RuntimeInstruction)
            {
                // Persisted status frames repeat once per run input; a transient
                // instruction remains unique. Each precedes its own user message.
                if (!message.RuntimeStatusFrame) transientRuntimeInstructionCount++;
                if (transientRuntimeInstructionCount > 1
                    || index + 1 >= messages.Count
                    || messages[index + 1].Kind != HarnessMessageKind.User)
                {
                    throw new InvalidOperationException(
                        "A Harness runtime instruction must appear immediately before its user message, and a transient one only once.");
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

    internal static int MeasureUtf8(IReadOnlyList<HarnessMessage> messages,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Preserve)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var total = 0L;
        void Add(string? value)
        {
            if (value is null || total >= int.MaxValue) return;
            total = Math.Min(int.MaxValue, total + Encoding.UTF8.GetByteCount(value));
        }

        var boundary = HarnessReasoningReplay.LastUserBoundary(messages);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            Add(message.Content);
            if (HarnessReasoningReplay.Includes(messages, index, replayPolicy, boundary))
            {
                if (message.ReasoningSource is { } reference)
                    total = Math.Min(int.MaxValue, total + reference.Utf8Bytes);
                else Add(message.ReasoningContent);
            }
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

    internal const string SummaryResultPrefix = "Durable summary of the earlier tool call/result pair: ";

    internal static string SummaryResultContent(string summary) =>
        SummaryResultPrefix + ExtractLegacyToolPairSummaryContent(summary);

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
        if (durableMessages.Any(message => (message.ReasoningContent is not null || message.ReasoningSource is not null)
            && (message.Role != "assistant" || message.RunId is null)))
            throw new InvalidOperationException("Durable reasoning must belong to a run's assistant message.");
        foreach (var group in durableTools.GroupBy(tool => tool.TurnGroupId))
        {
            var first = group.Min(tool => tool.RunSequence);
            if (group.Any(tool => (tool.ReasoningContent is not null || tool.ReasoningSource is not null)
                && (tool.AssistantMessageId is not null || tool.RunSequence != first)))
                throw new InvalidOperationException($"Durable turn group '{group.Key}' has invalid reasoning linkage.");
        }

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
        IReadOnlyList<HarnessDurableToolExecution>? Tools,
        DeliveredInput? Delivered = null);
}
