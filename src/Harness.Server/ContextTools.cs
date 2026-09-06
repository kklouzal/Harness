using System.Text.Json;

internal sealed record ContextCompactArguments(string? Hint);

internal static class ContextTools
{
    internal const string StatusName = "context_status";
    internal const string CompactName = "context_compact";
    internal const int MaxHintCharacters = 1_024;
    // A supplementary Unicode scalar is a pair of six-character JSON escapes.
    private const int MaxArgumentsCharacters = MaxHintCharacters * 12 + 128;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal static readonly HarnessToolDefinition StatusToolDefinition = new(
        StatusName,
        "Last-request usage, threshold and summary boundaries without model calls. " +
        "Not a live meter; threshold is not a deadline. Query only when useful.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition CompactToolDefinition = new(
        CompactName,
        "Compact eligible older history at a safe checkpoint; active/recent history stays protected. " +
        "Hints prioritize source details, not guaranteed verbatim retention. " +
        "Must be the final tool in a provider segment. Don't repeat unchanged requests; deferred is not completed.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                hint = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxHintCharacters,
                    description = "Source-supported preservation priorities for this attempt only."
                }
            },
            additionalProperties = false
        }));

    internal static bool IsKnown(string name) => name is StatusName or CompactName;

    internal static bool TryParseStatusArguments(string json, out string? error)
    {
        if (!TryParseObject(json, StatusName, [], out var document, out error)) return false;
        document.Dispose();
        return true;
    }

    internal static bool TryParseCompactArguments(
        string json, out ContextCompactArguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, CompactName, ["hint"], out var document, out error))
            return false;
        using (document)
        {
            string? hint = null;
            if (document.RootElement.TryGetProperty("hint", out var value))
            {
                string? text = null;
                if (value.ValueKind == JsonValueKind.String)
                {
                    try { text = value.GetString(); }
                    catch (InvalidOperationException)
                    {
                        error = "context_compact hint must contain valid Unicode.";
                        return false;
                    }
                }
                if (text is null
                    || string.IsNullOrWhiteSpace(text)
                    || text.EnumerateRunes().Count() > MaxHintCharacters)
                {
                    error = $"context_compact hint must be a nonblank string of at most {MaxHintCharacters} characters; omit it when unnecessary.";
                    return false;
                }
                hint = text.Trim();
            }
            arguments = new(hint);
            return true;
        }
    }

    private static bool TryParseObject(
        string json, string name, string[] allowed,
        out JsonDocument document, out string? error)
    {
        if (json.Length > MaxArgumentsCharacters)
        {
            document = null!;
            error = $"{name} arguments exceed the bounded JSON input size.";
            return false;
        }
        document = null!;
        try
        {
            return AttachmentToolJson.TryParseObject(json, name, allowed, out document, out error);
        }
        catch (InvalidOperationException)
        {
            // JsonDocument can parse an escaped unpaired surrogate before a property
            // name is decoded by the shared object validator.
            document?.Dispose();
            document = null!;
            error = $"{name} arguments must contain valid Unicode.";
            return false;
        }
    }

    internal static string SerializeStatus(ContextStatusResult status) =>
        JsonSerializer.Serialize(status, JsonOptions);
}

// This snapshot belongs to one admitted provider request, never cumulative run usage.
// utf8_bytes describes Harness transport pressure, not the model's token window.
internal sealed record ContextRequestMeasurement(
    int RequestSequence,
    DateTimeOffset MeasuredAt,
    long PromptUsage,
    long MaximumUsage,
    string UsageUnit,
    int? ReservedResponseTokens,
    bool IsExact);

internal sealed record ContextHistoryBoundary(string Kind, Guid SourceId);

internal sealed record ContextSummaryStatus(
    Guid CompactionId,
    ContextHistoryBoundary SummarizedThrough,
    ConversationCompactionReceipt? Receipt,
    string ReceiptMeasurementScope = "historical_summary_projection_excluding_receipt_text; not_live_occupancy");

internal sealed record ContextStatusResult(
    Guid ActiveRunId,
    string? ProviderName,
    string? ProviderType,
    string? Model,
    string MeasurementScope,
    ContextRequestMeasurement? Measurement,
    long? ModelCapacityTokens,
    int AutomaticTriggerPercentage,
    long? AutomaticTriggerUsage,
    int? ReservedResponseHeadroomTokens,
    ContextSummaryStatus? WholeConversationSummary,
    ContextHistoryBoundary? RetainedHistoryBeginsAt,
    int SummarizedRetainedToolExchanges,
    int OlderHistoryCandidateGroups,
    bool ActiveRunProtected,
    string CompactionAvailability,
    string Guidance);

internal sealed class ContextStatusService(CompactionPolicySettings settings)
{
    internal ContextStatusResult Create(
        Guid activeRunId,
        ActiveConversationCompaction? compaction,
        IReadOnlyList<HarnessDurableMessage> projectedMessages,
        IReadOnlyList<HarnessDurableToolExecution> projectedTools,
        ContextRequestMeasurement? measurement,
        bool nativeContinuation = false,
        ProviderConfig? provider = null)
    {
        ArgumentNullException.ThrowIfNull(projectedMessages);
        ArgumentNullException.ThrowIfNull(projectedTools);
        if (measurement is not null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(measurement.PromptUsage);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(measurement.MaximumUsage);
            ArgumentOutOfRangeException.ThrowIfNegative(measurement.RequestSequence);
            if (measurement.UsageUnit is not ("tokens" or "utf8_bytes"))
                throw new ArgumentException("Context measurement requires tokens or utf8_bytes.", nameof(measurement));
            if (measurement.ReservedResponseTokens is < 0)
                throw new ArgumentOutOfRangeException(nameof(measurement));
        }

        var groups = ConversationCompactionProjection.BuildGroups(projectedMessages, projectedTools);
        var candidates = groups.TakeWhile(group =>
            group.Kind != ConversationCompactionProjection.RunKind || group.SourceId != activeRunId).Count();
        var first = groups.FirstOrDefault();
        var tokens = measurement?.UsageUnit == "tokens";
        var guidance =
            "The automatic threshold starts considering maintenance; it is not the context limit or a deadline. " +
            "Continue normal work. Measurements describe the last admitted request, not ongoing generation or subsequent tool results. " +
            "Token measurements include that request's tool definitions and injected metadata; cached tokens still occupy context. " +
            "Automatic maintenance is considered between runs, not when generation crosses the threshold. " +
            "The historical cutoff is separate from that threshold. Retained history may contain summarized tool exchanges, " +
            "so it is not necessarily all verbatim. The active run and recent suffix remain protected; " +
            "candidate history does not guarantee safe compaction or useful savings. Summaries are not lossless backups.";
        if (nativeContinuation)
            guidance += " Native provider context is provider-managed; Harness byte pressure is not model token occupancy.";

        return new(
            activeRunId,
            provider?.Name,
            provider?.Type,
            provider?.Model,
            measurement is null ? "unavailable" : "last_admitted_request",
            measurement,
            tokens ? measurement!.MaximumUsage : null,
            settings.TriggerPercentage,
            measurement is null ? null : TriggerUsage(measurement.MaximumUsage, settings.TriggerPercentage),
            tokens ? measurement!.ReservedResponseTokens : null,
            compaction is null ? null : new(
                compaction.Id, new(compaction.CutoffKind, compaction.CutoffSourceId), compaction.Receipt),
            first is null ? null : new(first.Kind, first.SourceId),
            projectedTools.Count(tool => tool.IsSummary),
            candidates,
            true,
            candidates == 0
                ? "no_older_history_candidates; active run remains protected"
                : "older_history_candidates_exist; protected suffix and savings require planning",
            guidance);
    }

    // Ceiling without overflowing a long multiplication; matches the token planner.
    private static long TriggerUsage(long maximum, int percentage)
    {
        if (percentage is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percentage));
        return checked(maximum / 100 * percentage + (maximum % 100 * percentage + 99) / 100);
    }
}
