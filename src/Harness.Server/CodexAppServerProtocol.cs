using System.Text.Json;
using System.Text.Json.Serialization;

internal static class CodexAppServerProtocol
{
    internal const string InitializeMethod = "initialize";
    internal const string InitializedMethod = "initialized";
    internal const string ThreadStartMethod = "thread/start";
    internal const string ThreadResumeMethod = "thread/resume";
    internal const string ThreadForkMethod = "thread/fork";
    internal const string ThreadInjectItemsMethod = "thread/inject_items";
    internal const string TurnStartMethod = "turn/start";
    internal const string TurnSteerMethod = "turn/steer";
    internal const string TurnInterruptMethod = "turn/interrupt";
    internal const string TurnCompletedMethod = "turn/completed";
    internal const string ThreadTokenUsageUpdatedMethod = "thread/tokenUsage/updated";
    internal const string AgentMessageDeltaMethod = "item/agentMessage/delta";
    internal const string ReasoningTextDeltaMethod = "item/reasoning/textDelta";
    internal const string ReasoningSummaryTextDeltaMethod = "item/reasoning/summaryTextDelta";
    internal const string ItemStartedMethod = "item/started";
    internal const string ItemCompletedMethod = "item/completed";
    internal const string DynamicToolCallMethod = "item/tool/call";
    internal const string AccountReadMethod = "account/read";
    internal const string AccountUpdatedMethod = "account/updated";
    internal const string AccountRateLimitsUpdatedMethod = "account/rateLimits/updated";
    internal const string AccountLoginStartMethod = "account/login/start";
    internal const string AccountLoginCancelMethod = "account/login/cancel";
    internal const string AccountLoginCompletedMethod = "account/login/completed";
    internal const string ModelListMethod = "model/list";
    internal const string ConfigReadMethod = "config/read";

    internal sealed record ClientInfo(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null);

    internal sealed record InitializeParams(
        [property: JsonPropertyName("clientInfo")] ClientInfo ClientInfo,
        [property: JsonPropertyName("capabilities"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        InitializeCapabilities? Capabilities = null);

    internal sealed record InitializeCapabilities(
        [property: JsonPropertyName("experimentalApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool ExperimentalApi = false);

    internal sealed record InitializeResponse(
        [property: JsonPropertyName("userAgent")] string UserAgent,
        [property: JsonPropertyName("platformFamily")] string PlatformFamily,
        [property: JsonPropertyName("platformOs")] string PlatformOs,
        [property: JsonPropertyName("codexHome")] string CodexHome);

    // Codex 0.180.0 app-server v2 protocol. These shapes are intentionally
    // limited to non-secret account state, device-code data, and model metadata.
    internal sealed record GetAccountParams(
        [property: JsonPropertyName("refreshToken")] bool RefreshToken = false);

    internal sealed record GetAccountResponse(
        [property: JsonPropertyName("account")] Account? Account,
        [property: JsonPropertyName("requiresOpenaiAuth"), JsonRequired] bool RequiresOpenaiAuth);

    internal sealed record Account(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("email")] string? Email = null,
        [property: JsonPropertyName("planType")] string? PlanType = null,
        [property: JsonPropertyName("usesCodexManagedCredentials")] bool UsesCodexManagedCredentials = false);

    internal sealed record ChatgptDeviceCodeLoginParams(
        [property: JsonPropertyName("type")] string Type = "chatgptDeviceCode");

    internal sealed record ChatgptDeviceCodeLoginResponse(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("loginId")] string LoginId,
        [property: JsonPropertyName("verificationUrl")] string VerificationUrl,
        [property: JsonPropertyName("userCode")] string UserCode);

    internal sealed record CancelLoginParams(
        [property: JsonPropertyName("loginId")] string LoginId);

    internal sealed record CancelLoginResponse(
        [property: JsonPropertyName("status"), JsonRequired] string Status);

    internal sealed record AccountLoginCompletedNotification(
        [property: JsonPropertyName("loginId")] string? LoginId,
        [property: JsonPropertyName("success"), JsonRequired] bool Success,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("onboardingEntrypoint")] string? OnboardingEntrypoint);

    internal sealed record AccountRateLimitsUpdatedNotification(
        [property: JsonPropertyName("rateLimits")] RateLimitSnapshot? RateLimits);

    /// <summary>The usage windows of one of the account's limits, and what refused the last request where that is known.</summary>
    internal sealed record RateLimitSnapshot(
        [property: JsonPropertyName("primary")] RateLimitWindow? Primary,
        [property: JsonPropertyName("secondary")] RateLimitWindow? Secondary,
        [property: JsonPropertyName("rateLimitReachedType")] string? ReachedType)
    {
        /// <summary>
        /// When a used-up window resets; null without one, or where credits or a spending limit ended the usage. Of two the
        /// earlier: Codex rounds the percentages, and the next refusal tells which one still holds.
        /// </summary>
        internal DateTimeOffset? ExhaustedUntil(DateTimeOffset now) => ReachedType is null or "rate_limit_reached"
            ? new[] { Primary, Secondary }.Min(window => window?.ExhaustedUntil(now)) : null;
    }

    internal sealed record RateLimitWindow(
        [property: JsonPropertyName("usedPercent"), JsonRequired] double UsedPercent,
        [property: JsonPropertyName("resetsAt")] long? ResetsAt)
    {
        internal DateTimeOffset? ExhaustedUntil(DateTimeOffset now) => UsedPercent >= 100 && ResetsAt is { } seconds
            && seconds > now.ToUnixTimeSeconds() && seconds < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }

    internal sealed record ModelListParams(
        [property: JsonPropertyName("cursor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor = null,
        [property: JsonPropertyName("limit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Limit = null,
        [property: JsonPropertyName("includeHidden"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IncludeHidden = null);

    internal sealed record ModelListResponse(
        [property: JsonPropertyName("data")] IReadOnlyList<Model> Data,
        [property: JsonPropertyName("nextCursor")] string? NextCursor);

    internal sealed record ConfigReadParams(
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("includeLayers")] bool IncludeLayers = false);

    // Keep only the provider policy needed for default effort resolution. The
    // pinned Config uses Option<ReasoningEffort>: missing and null both mean None.
    internal sealed record ConfigReadResponse(
        [property: JsonPropertyName("config"), JsonRequired] ReasoningConfig Config);

    internal sealed record ReasoningConfig(
        [property: JsonPropertyName("model_reasoning_effort")] string? ModelReasoningEffort = null);

    internal sealed record Model(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("model")] string ModelName,
        [property: JsonPropertyName("upgrade")] string? Upgrade,
        [property: JsonPropertyName("upgradeInfo")] ModelUpgradeInfo? UpgradeInfo,
        [property: JsonPropertyName("availabilityNux")] ModelAvailabilityNux? AvailabilityNux,
        [property: JsonPropertyName("displayName")] string DisplayName,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("modelSpecialty")] string? ModelSpecialty,
        [property: JsonPropertyName("hidden")] bool Hidden,
        [property: JsonPropertyName("supportedReasoningEfforts")] IReadOnlyList<ReasoningEffortOption> SupportedReasoningEfforts,
        [property: JsonPropertyName("defaultReasoningEffort")] string DefaultReasoningEffort,
        [property: JsonPropertyName("inputModalities")] IReadOnlyList<string> InputModalities,
        [property: JsonPropertyName("supportsPersonality")] bool SupportsPersonality,
        [property: JsonPropertyName("multiAgentVersion")] string? MultiAgentVersion,
        [property: JsonPropertyName("additionalSpeedTiers")] IReadOnlyList<string> AdditionalSpeedTiers,
        [property: JsonPropertyName("serviceTiers")] IReadOnlyList<ModelServiceTier> ServiceTiers,
        [property: JsonPropertyName("defaultServiceTier")] string? DefaultServiceTier,
        [property: JsonPropertyName("isDefault")] bool IsDefault);

    internal sealed record ReasoningEffortOption(
        [property: JsonPropertyName("reasoningEffort")] string ReasoningEffort,
        [property: JsonPropertyName("description")] string Description);

    internal sealed record ModelServiceTier(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description);

    internal sealed record ModelUpgradeInfo(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("upgradeCopy")] string? UpgradeCopy,
        [property: JsonPropertyName("modelLink")] string? ModelLink,
        [property: JsonPropertyName("migrationMarkdown")] string? MigrationMarkdown,
        [property: JsonPropertyName("retirementAt")] long? RetirementAt);

    internal sealed record ModelAvailabilityNux(
        [property: JsonPropertyName("message")] string Message);

    internal sealed record DynamicToolSpec(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("inputSchema")] JsonElement InputSchema,
        [property: JsonPropertyName("deferLoading"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeferLoading = false);

    internal sealed record ThreadStartParams(
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("modelProvider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelProvider = null,
        [property: JsonPropertyName("dynamicTools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DynamicToolSpec>? DynamicTools = null,
        [property: JsonPropertyName("developerInstructions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeveloperInstructions = null,
        [property: JsonPropertyName("config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, JsonElement>? Config = null,
        [property: JsonPropertyName("environments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JsonElement>? Environments = null,
        [property: JsonPropertyName("ephemeral"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Ephemeral = null);

    internal sealed record ThreadResumeParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("modelProvider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelProvider = null,
        [property: JsonPropertyName("config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, JsonElement>? Config = null,
        [property: JsonPropertyName("excludeTurns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExcludeTurns = false);

    /// <summary>A new thread with the source's turns up to <paramref name="LastTurnId"/>, which it includes. Answered like a resume.</summary>
    internal sealed record ThreadForkParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("lastTurnId")] string LastTurnId,
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("modelProvider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelProvider = null,
        [property: JsonPropertyName("config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, JsonElement>? Config = null,
        [property: JsonPropertyName("excludeTurns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExcludeTurns = false);

    internal sealed record ThreadStartResponse(
        [property: JsonPropertyName("thread")] Thread Thread,
        [property: JsonPropertyName("model"), JsonRequired] string Model,
        [property: JsonPropertyName("cwd"), JsonRequired] string Cwd);
    internal sealed record ThreadResumeResponse(
        [property: JsonPropertyName("thread")] Thread Thread,
        [property: JsonPropertyName("model"), JsonRequired] string Model,
        [property: JsonPropertyName("cwd"), JsonRequired] string Cwd);
    internal sealed record ThreadInjectItemsParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("items")] IReadOnlyList<JsonElement> Items);
    internal sealed record ThreadInjectItemsResponse;
    internal sealed record Thread([property: JsonPropertyName("id")] string Id);

    internal sealed record TextUserInput(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string Text)
    {
        internal static TextUserInput FromText(string text) => new("text", text);
    }

    internal sealed record TurnStartParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("input")] IReadOnlyList<TextUserInput> Input,
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("effort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort = null,
        [property: JsonPropertyName("environments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JsonElement>? Environments = null);

    internal sealed record TurnStartResponse([property: JsonPropertyName("turn")] Turn Turn);
    internal sealed record TurnSteerParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("input")] IReadOnlyList<TextUserInput> Input,
        [property: JsonPropertyName("expectedTurnId")] string ExpectedTurnId);
    internal sealed record TurnSteerResponse(
        [property: JsonPropertyName("turnId")] string TurnId);
    internal sealed record TurnInterruptParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId);
    internal sealed record TurnInterruptResponse;

    internal sealed record Turn(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("items")] IReadOnlyList<JsonElement>? Items = null,
        [property: JsonPropertyName("error")] TurnError? Error = null);
    internal sealed record TurnError([property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("codexErrorInfo")] JsonElement? Info = null)
    {
        /// <summary>
        /// Whether the turn failed on the account's usage or rate limit, or for lack of capacity: Codex names the error, or
        /// passes on the HTTP status that ended its own retries.
        /// </summary>
        internal bool Limited => Info switch
        {
            { ValueKind: JsonValueKind.String } name => name.GetString() is "usageLimitExceeded" or "rateLimitExceeded" or "serverOverloaded",
            { ValueKind: JsonValueKind.Object } detail => detail.EnumerateObject().Any(error => error.Value.ValueKind == JsonValueKind.Object
                && error.Value.TryGetProperty("httpStatusCode", out var status) && status.ValueKind == JsonValueKind.Number
                && status.TryGetInt32(out var code) && code == 429),
            _ => false
        };

        /// <summary>Whether that is a usage limit, which holds until its window resets.</summary>
        internal bool UsageLimited => Info is { ValueKind: JsonValueKind.String } name && name.ValueEquals("usageLimitExceeded");
    }
    internal sealed record TurnCompletedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turn")] Turn Turn);

    internal sealed record TokenUsageBreakdown(
        [property: JsonPropertyName("inputTokens"), JsonRequired] long InputTokens,
        [property: JsonPropertyName("cachedInputTokens"), JsonRequired] long CachedInputTokens,
        [property: JsonPropertyName("cacheWriteInputTokens")] long CacheWriteInputTokens,
        [property: JsonPropertyName("outputTokens"), JsonRequired] long OutputTokens,
        [property: JsonPropertyName("reasoningOutputTokens"), JsonRequired] long ReasoningOutputTokens,
        [property: JsonPropertyName("totalTokens"), JsonRequired] long TotalTokens);

    internal sealed record ThreadTokenUsage(
        [property: JsonPropertyName("total"), JsonRequired] TokenUsageBreakdown Total,
        [property: JsonPropertyName("last"), JsonRequired] TokenUsageBreakdown Last,
        [property: JsonPropertyName("modelContextWindow")] long? ModelContextWindow);

    internal sealed record ThreadTokenUsageUpdatedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("tokenUsage"), JsonRequired] ThreadTokenUsage TokenUsage);

    internal sealed record ScopedDeltaNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("itemId")] string ItemId,
        [property: JsonPropertyName("delta")] string Delta);

    internal sealed record ItemCompletedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("item")] JsonElement Item);

    internal sealed record ItemStartedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("item")] JsonElement Item);

    internal sealed record DynamicToolCallParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("callId")] string CallId,
        [property: JsonPropertyName("namespace")] string? Namespace,
        [property: JsonPropertyName("tool")] string Tool,
        [property: JsonPropertyName("arguments")] JsonElement Arguments)
    {
        // Harness-owned admission metadata, never part of the pinned wire schema.
        // Arguments is an omission placeholder when the received document exceeded
        // the foreground bound; the shared tool path returns the failed receipt.
        [JsonIgnore] internal int? OversizedArgumentBytes { get; init; }
        // Which of the turn's model responses asked for it (HarnessToolInvocation.Step).
        [JsonIgnore] internal int Step { get; init; }
    }

    internal sealed record DynamicToolCallResponse(
        [property: JsonPropertyName("contentItems")] IReadOnlyList<DynamicToolCallOutputContentItem> ContentItems,
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonIgnore] bool ContextCheckpointRequested = false);
    internal sealed record DynamicToolCallOutputContentItem(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
        [property: JsonPropertyName("imageUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ImageUrl = null)
    {
        internal static DynamicToolCallOutputContentItem FromText(string text) => new("inputText", text);
        internal static DynamicToolCallOutputContentItem FromImage(HarnessImageInput image) => new("inputImage", null, image.DataUrl);

        internal static IReadOnlyList<DynamicToolCallOutputContentItem> FromResult(HarnessToolResult result) =>
            result.Audio is not null
                ? throw new ProviderProtocolException("Codex dynamic tool output does not support raw audio input.")
                : result.Video is not null
                ? throw new ProviderProtocolException("Codex dynamic tool output does not support native video input.")
                : result.Image is null ? [FromText(result.Content)] : [FromText(result.Content), FromImage(result.Image)];
    }
}
