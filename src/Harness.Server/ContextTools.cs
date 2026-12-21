using System.Text.Json;

internal sealed record ContextCompactArguments(string? Hint, string? Note = null);

internal static class ContextTools
{
    internal const string StatusName = "context_status";
    internal const string CompactName = "context_compact";
    internal const int MaxHintCharacters = 1_024;
    // A supplementary Unicode scalar is a pair of six-character JSON escapes.
    private const int MaxArgumentsCharacters = MaxHintCharacters * 12 + 128;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // An unavailable measurement is said by measurement_scope "unavailable"; its null fields add nothing.
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal static readonly HarnessToolDefinition StatusToolDefinition = new(
        StatusName,
        "Inspect last-measured context capacity (tokens used of the window) and eligible history: when asked " +
        "how full your context is, or before large input or long work. No model call. Not a live meter; " +
        "threshold is not a deadline.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition CompactToolDefinition = new(
        CompactName,
        "Request room for continuing long/noisy work by compacting eligible history, also when asked to " +
        "compact; current/recent work stays protected. Final tool in the segment. Hints guide retention, not " +
        "verbatim guarantees. Deferred is not completed; do not repeat unchanged attempts.",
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
        }), RequiresStrictArguments: false);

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
            string? note = null;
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
                // An empty or null hint carries no preservation priority, which is
                // exactly the omitted-hint request; compaction already ignores blanks.
                if (value.ValueKind == JsonValueKind.Null || text is not null && string.IsNullOrWhiteSpace(text))
                {
                    note = "Ignored the empty hint; omit hint when there are no preservation priorities.";
                }
                else if (text is null)
                {
                    error = "context_compact hint must be a string, for example {\"hint\":\"Keep the failing test names.\"}, or omitted.";
                    return false;
                }
                else if (text.EnumerateRunes().Count() > MaxHintCharacters)
                {
                    error = $"context_compact hint must be at most {MaxHintCharacters} characters; shorten it to the key preservation priorities or omit it.";
                    return false;
                }
                else hint = text.Trim();
            }
            arguments = new(hint, note);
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

// One admitted request or provider occupancy report, never cumulative run usage.
// utf8_bytes describes Harness transport pressure, not the model's token window.
internal sealed record ContextRequestMeasurement(
    int RequestSequence,
    DateTimeOffset MeasuredAt,
    long PromptUsage,
    long MaximumUsage,
    string UsageUnit,
    int? ReservedResponseTokens,
    bool IsExact,
    bool IsProviderReported = false);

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

        var groups = ConversationCompactionProjection.BuildGroups(projectedMessages, projectedTools, activeRunId);
        var latestActiveGroup = -1;
        for (var index = 0; index < groups.Count; index++)
            if (groups[index].Messages.Any(message => message.RunId == activeRunId))
                latestActiveGroup = index;
        var candidates = latestActiveGroup < 0 ? groups.Count : latestActiveGroup;
        var first = groups.FirstOrDefault();
        var tokens = measurement?.UsageUnit == "tokens";
        var guidance =
            "The automatic threshold starts considering maintenance; it is not the context limit or a deadline. " +
            "Continue normal work. Measurements describe the last admitted request or provider occupancy report, not a live meter. " +
            "Admitted token measurements include tool definitions and injected metadata; cached tokens still occupy context. " +
            (nativeContinuation
                ? "The native provider owns automatic compaction during its invocation; Harness's configured percentage is not its policy. "
                : "Pressure can trigger maintenance between completed model/tool iterations, including within this run. ") +
            "The historical cutoff is separate from that threshold. Retained history may contain summarized tool exchanges, " +
            "so it is not necessarily all verbatim. The current task, pending tools, latest iteration and recent suffix remain protected; " +
            "candidate history does not guarantee safe compaction or useful savings. Summaries are not lossless backups.";
        if (nativeContinuation)
            guidance += " Native occupancy uses the latest provider report when available, for status only. Harness byte pressure is not model token occupancy. " +
                "Use an explicit final-tool context_compact checkpoint when useful; Harness does not interrupt arbitrary native callbacks.";

        return new(
            activeRunId,
            provider?.Name,
            provider?.Type,
            provider?.Model,
            measurement is null ? "unavailable"
                : measurement.IsProviderReported ? "last_provider_report" : "last_admitted_request",
            measurement,
            tokens ? measurement!.MaximumUsage : null,
            settings.TriggerPercentage,
            measurement is null || nativeContinuation ? null : TriggerUsage(measurement.MaximumUsage, settings.TriggerPercentage),
            tokens ? measurement!.ReservedResponseTokens : null,
            compaction is null ? null : new(
                compaction.Id, new(compaction.CutoffKind, compaction.CutoffSourceId), compaction.Receipt),
            first is null ? null : new(first.Kind, first.SourceId),
            projectedTools.Count(tool => tool.IsSummary),
            candidates,
            false,
            candidates == 0
                ? "no_older_history_candidates; current task and latest iteration remain protected"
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
