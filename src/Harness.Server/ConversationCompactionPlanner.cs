internal enum ContextItemKind
{
    Message,
    ToolCall,
    ToolResult,
    MissingToolResult
}

internal enum ContextToolStatus
{
    Running,
    Succeeded,
    Failed,
    TimedOut,
    MalformedArguments,
    ExecutionFailed
}

internal sealed record ContextSourceMessage(
    Guid Id,
    Guid? RunId,
    int? RunSequence,
    string Role,
    DateTime CreatedAt,
    int RenderedTokens);

internal sealed record ContextSourceToolExecution(
    Guid Id,
    Guid RunId,
    int RunSequence,
    DateTime CreatedAt,
    int CallRenderedTokens,
    int ResultRenderedTokens,
    ContextToolStatus Status);

internal sealed record ContextItem(
    ContextItemKind Kind,
    Guid SourceId,
    int? RunSequence,
    int RenderedTokens,
    ContextToolStatus? ToolStatus = null);

internal sealed record ContextUnit(
    Guid Id,
    string Kind,
    DateTime CreatedAt,
    bool IsCurrentActiveRun,
    IReadOnlyList<ContextItem> Items,
    int RenderedTokens);

internal sealed record CompactionCutPlan(
    IReadOnlyList<ContextUnit> Prefix,
    ContextUnit Cutoff,
    int PrefixRenderedTokens,
    int ProtectedSuffixRenderedTokens);

internal static class ConversationCompactionPlanner
{
    private sealed record ContextEnvelope(
        Guid Id,
        DateTime CreatedAt,
        int TieBreak,
        IReadOnlyList<ContextUnit> Units);

    internal static IReadOnlyList<ContextUnit> BuildUnits(
        IReadOnlyList<ContextSourceMessage> messages,
        IReadOnlyList<ContextSourceToolExecution> toolExecutions,
        Guid? currentActiveRunId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolExecutions);

        ValidateUniqueIds(messages.Select(message => message.Id), "message");
        ValidateUniqueIds(toolExecutions.Select(tool => tool.Id), "tool execution");

        foreach (var message in messages)
        {
            ValidateMessage(message, linkedToRun: message.RunId.HasValue);
        }
        foreach (var tool in toolExecutions)
        {
            ValidateTool(tool);
        }

        var envelopes = BuildOrdinaryTurnUnits(messages.Where(message => message.RunId is null))
            .Select(unit => new ContextEnvelope(unit.Id, unit.CreatedAt, 0, [unit]))
            .ToList();
        var runMessages = messages.Where(message => message.RunId is not null)
            .GroupBy(message => message.RunId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var runTools = toolExecutions.GroupBy(tool => tool.RunId)
            .ToDictionary(group => group.Key, group => group.ToArray());

        foreach (var runId in runMessages.Keys.Concat(runTools.Keys).Distinct().Order())
        {
            var linkedMessages = runMessages.GetValueOrDefault(runId) ?? [];
            var linkedTools = runTools.GetValueOrDefault(runId) ?? [];
            var userMessages = linkedMessages.Where(message => message.Role == "user").ToArray();
            if (userMessages.Length != 1 || userMessages[0].RunSequence != 0)
            {
                throw new ArgumentException($"Run '{runId}' must contain exactly one run-sequence-zero user message.");
            }

            var sequenced = new List<(int Sequence, int TieBreak, Guid Id, IReadOnlyList<ContextItem> Items)>();
            foreach (var message in linkedMessages)
            {
                sequenced.Add((
                    message.RunSequence!.Value,
                    0,
                    message.Id,
                    [new ContextItem(
                        ContextItemKind.Message,
                        message.Id,
                        message.RunSequence,
                        message.RenderedTokens)]));
            }

            foreach (var tool in linkedTools)
            {
                sequenced.Add((
                    tool.RunSequence,
                    1,
                    tool.Id,
                    [
                        new ContextItem(
                            ContextItemKind.ToolCall,
                            tool.Id,
                            tool.RunSequence,
                            tool.CallRenderedTokens,
                            tool.Status),
                        new ContextItem(
                            tool.Status == ContextToolStatus.Running
                                ? ContextItemKind.MissingToolResult
                                : ContextItemKind.ToolResult,
                            tool.Id,
                            tool.RunSequence,
                            tool.ResultRenderedTokens,
                            tool.Status)
                    ]));
            }

            var duplicateSequence = sequenced
                .GroupBy(entry => entry.Sequence)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicateSequence is not null)
            {
                throw new ArgumentException(
                    $"Run '{runId}' has more than one message or tool call at run sequence {duplicateSequence.Key}.");
            }

            var runUnits = new List<ContextUnit>();
            var pendingMessages = new List<ContextItem>();
            Guid pendingId = default;

            void FlushMessages()
            {
                if (pendingMessages.Count == 0) return;
                var items = pendingMessages.ToArray();
                runUnits.Add(new ContextUnit(
                    runUnits.Count == 0 ? runId : pendingId,
                    "run_messages",
                    userMessages[0].CreatedAt,
                    runId == currentActiveRunId,
                    items,
                    SumTokens(items.Select(item => item.RenderedTokens))));
                pendingMessages.Clear();
            }

            foreach (var entry in sequenced.OrderBy(entry => entry.Sequence)
                         .ThenBy(entry => entry.TieBreak)
                         .ThenBy(entry => entry.Id))
            {
                if (entry.Items[0].Kind == ContextItemKind.Message)
                {
                    if (pendingMessages.Count == 0) pendingId = entry.Id;
                    pendingMessages.Add(entry.Items[0]);
                    continue;
                }

                FlushMessages();
                runUnits.Add(new ContextUnit(
                    entry.Id,
                    "tool_execution",
                    userMessages[0].CreatedAt,
                    runId == currentActiveRunId,
                    entry.Items,
                    SumTokens(entry.Items.Select(item => item.RenderedTokens))));
            }
            FlushMessages();

            envelopes.Add(new ContextEnvelope(
                runId,
                userMessages[0].CreatedAt,
                1,
                runUnits));
        }

        return envelopes.OrderBy(envelope => envelope.CreatedAt)
            .ThenBy(envelope => envelope.TieBreak)
            .ThenBy(envelope => envelope.Id)
            .SelectMany(envelope => envelope.Units)
            .ToArray();
    }

    internal static CompactionCutPlan? Plan(
        IReadOnlyList<ContextUnit> units,
        int currentRenderedTokens,
        int contextMaximumTokens,
        int triggerPercentage,
        int protectedSuffixTokens,
        bool bypassTrigger = false)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentOutOfRangeException.ThrowIfNegative(currentRenderedTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximumTokens);
        if (triggerPercentage is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(triggerPercentage));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(protectedSuffixTokens);
        if (units.Any(unit => unit.RenderedTokens < 0)) throw new ArgumentOutOfRangeException(nameof(units));

        var triggerTokens = TriggerTokens(contextMaximumTokens, triggerPercentage);
        if ((!bypassTrigger && currentRenderedTokens < triggerTokens) || units.Count == 0) return null;

        var suffixTokens = 0;
        var suffixStart = units.Count;
        while (suffixStart > 0 && suffixTokens < protectedSuffixTokens)
        {
            suffixStart--;
            suffixTokens = checked(suffixTokens + units[suffixStart].RenderedTokens);
        }

        if (suffixTokens < protectedSuffixTokens) return null;

        if (suffixStart == 0) return null;

        var prefixEnd = suffixStart;
        for (var index = 0; index < prefixEnd; index++)
        {
            if (units[index].IsCurrentActiveRun)
            {
                prefixEnd = index;
                break;
            }
        }

        if (prefixEnd == 0) return null;

        var prefix = units.Take(prefixEnd).ToArray();
        return new CompactionCutPlan(
            prefix,
            prefix[^1],
            SumTokens(prefix.Select(unit => unit.RenderedTokens)),
            SumTokens(units.Skip(prefixEnd).Select(unit => unit.RenderedTokens)));
    }

    internal static IReadOnlyList<Guid> SelectCompletedToolPairsForMaintenance(
        IReadOnlyList<ContextUnit> units,
        CompactionCutPlan? cut)
    {
        ArgumentNullException.ThrowIfNull(units);
        if (cut is null) return [];

        return cut.Prefix
            .Where(unit => !unit.IsCurrentActiveRun
                           && IsCompletedToolPair(unit))
            .Select(unit => unit.Id)
            .ToArray();
    }

    internal static long TriggerTokens(int contextMaximumTokens, int triggerPercentage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximumTokens);
        if (triggerPercentage is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(triggerPercentage));
        return ((long)contextMaximumTokens * triggerPercentage + 99) / 100;
    }

    internal static int EffectiveProtectedSuffix(
        int configuredProtectedSuffix,
        int contextMaximumTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(configuredProtectedSuffix);
        return Math.Min(configuredProtectedSuffix, ProtectedSuffixCap(contextMaximumTokens));
    }

    // The protected recent suffix is capped at a quarter of measured capacity (at least one unit).
    internal static int ProtectedSuffixCap(int contextMaximumTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximumTokens);
        return Math.Max(1, contextMaximumTokens / 4);
    }

    // The same cap for a compaction whose other parts (system prompt, tools, summaries) are known: the history it keeps takes at
    // most half of the room they leave below the trigger. On a small window it would fill that room, and nearly every message
    // would start the next compaction, after each of which the provider reads the conversation again. At least a sixteenth stays.
    internal static int ProtectedSuffixCap(int contextMaximumTokens, int triggerPercentage, long fixedTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fixedTokens);
        var cap = ProtectedSuffixCap(contextMaximumTokens);
        return (int)Math.Clamp((TriggerTokens(contextMaximumTokens, triggerPercentage) - fixedTokens) / 2, Math.Max(1, cap / 4), cap);
    }

    private static List<ContextUnit> BuildOrdinaryTurnUnits(IEnumerable<ContextSourceMessage> source)
    {
        var ordered = source.OrderBy(message => message.CreatedAt).ThenBy(message => message.Id).ToArray();
        var groups = new List<List<ContextSourceMessage>>();
        List<ContextSourceMessage>? current = null;

        foreach (var message in ordered)
        {
            if (message.Role == "user" || current is null)
            {
                current = [];
                groups.Add(current);
            }
            current.Add(message);
        }

        return groups.Select(group =>
        {
            var first = group[0];
            var items = group.Select(message => new ContextItem(
                ContextItemKind.Message,
                message.Id,
                null,
                message.RenderedTokens)).ToArray();
            return new ContextUnit(
                first.Id,
                "ordinary_turn",
                first.CreatedAt,
                false,
                items,
                SumTokens(items.Select(item => item.RenderedTokens)));
        }).ToList();
    }

    private static void ValidateMessage(ContextSourceMessage message, bool linkedToRun)
    {
        if (message.Role is not ("user" or "assistant"))
            throw new ArgumentException($"Message '{message.Id}' has an unsupported role.");
        if (message.RenderedTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(message));
        if (linkedToRun != message.RunSequence.HasValue)
            throw new ArgumentException($"Message '{message.Id}' has inconsistent run metadata.");
        if (message.RunSequence < 0)
            throw new ArgumentException($"Message '{message.Id}' has a negative run sequence.");
    }

    private static void ValidateTool(ContextSourceToolExecution tool)
    {
        if (tool.RunSequence < 0) throw new ArgumentException($"Tool execution '{tool.Id}' has a negative run sequence.");
        if (tool.CallRenderedTokens < 0 || tool.ResultRenderedTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(tool));
        if (!Enum.IsDefined(tool.Status))
            throw new ArgumentException($"Tool execution '{tool.Id}' has an unsupported status.");
    }

    private static void ValidateUniqueIds(IEnumerable<Guid> ids, string sourceName)
    {
        var duplicate = ids.GroupBy(id => id).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new ArgumentException($"Duplicate {sourceName} id '{duplicate.Key}'.");
    }

    private static bool IsCompletedToolPair(ContextUnit unit) =>
        unit.Kind == "tool_execution"
        && unit.Items.Count == 2
        && unit.Items[0].Kind == ContextItemKind.ToolCall
        && unit.Items[1].Kind == ContextItemKind.ToolResult;

    private static int SumTokens(IEnumerable<int> costs)
    {
        var total = 0;
        foreach (var cost in costs) total = checked(total + cost);
        return total;
    }
}
