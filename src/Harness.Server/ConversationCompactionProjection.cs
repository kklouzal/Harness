using Npgsql;

internal sealed record ActiveConversationCompaction(
    Guid Id,
    string CutoffKind,
    Guid CutoffSourceId,
    string ArchiveContent,
    string RecentContent = "",
    ConversationCompactionReceipt? Receipt = null)
{
    internal static ActiveConversationCompaction? Read(
        NpgsqlDataReader reader,
        int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.IsDBNull(offset)) return null;
        var receipt = reader.IsDBNull(offset + 5)
                      || reader.IsDBNull(offset + 6)
                      || reader.IsDBNull(offset + 7)
                      || reader.IsDBNull(offset + 8)
            ? null
            : new ConversationCompactionReceipt(
                reader.GetInt64(offset + 5), reader.GetInt64(offset + 6),
                reader.GetInt64(offset + 7), reader.GetInt64(offset + 8),
                reader.GetString(offset + 9));
        return new ActiveConversationCompaction(
            reader.GetGuid(offset), reader.GetString(offset + 1),
            reader.GetGuid(offset + 2), reader.GetString(offset + 3),
            reader.GetString(offset + 4), receipt);
    }
}

internal sealed record ConversationCompactionReceipt(
    long ContextUsageBefore,
    long ContextUsageAfter,
    long ContextUsageMaximum,
    long ProtectedSuffixUsage,
    string UsageUnit);

internal sealed record ConversationHistoryGroup(
    string Kind,
    Guid SourceId,
    DateTime CreatedAt,
    IReadOnlyList<HarnessDurableMessage> Messages,
    IReadOnlyList<HarnessDurableToolExecution> Tools);

internal sealed record ProjectedConversationHistory(
    IReadOnlyList<HarnessDurableMessage> Messages,
    IReadOnlyList<HarnessDurableToolExecution> Tools);

internal static class ConversationCompactionProjection
{
    internal const string OrdinaryTurnKind = "ordinary_turn";
    internal const string RunKind = "run";
    internal const string ProviderTurnKind = "provider_turn";

    // Runs named by either split ID are grouped by provider turn; other runs stay whole.
    // Maintenance splits its active run and, when needed, a completed boundary run;
    // Apply splits the run owning a provider-turn cutoff.
    internal static IReadOnlyList<ConversationHistoryGroup> BuildGroups(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        Guid? splitRunId = null,
        Guid? boundarySplitRunId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);

        var groups = new List<(ConversationHistoryGroup Group, int TieBreak, Guid EnvelopeId, int Sequence)>();
        var ordinary = messages.Where(message => message.RunId is null)
            .OrderBy(message => message.CreatedAt)
            .ThenBy(message => message.Id);
        var pending = new List<HarnessDurableMessage>();
        foreach (var message in ordinary)
        {
            if (message.Role == "user" && pending.Count > 0)
                AddOrdinaryGroup(groups, pending);
            pending.Add(message);
        }
        AddOrdinaryGroup(groups, pending);

        var runMessages = messages.Where(message => message.RunId.HasValue)
            .GroupBy(message => message.RunId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var runTools = tools.GroupBy(tool => tool.RunId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var runId in runMessages.Keys.Concat(runTools.Keys).Distinct().Order())
        {
            var groupedMessages = runMessages.GetValueOrDefault(runId) ?? [];
            var groupedTools = runTools.GetValueOrDefault(runId) ?? [];
            var start = groupedMessages.SingleOrDefault(message => message.RunSequence == 0)
                ?? throw new InvalidOperationException(
                    $"Durable run '{runId}' did not contain its user message.");
            if (start.Role != "user")
                throw new InvalidOperationException(
                    $"Durable run '{runId}' did not begin with a user message.");
            if ((runId == splitRunId || runId == boundarySplitRunId) && groupedTools.Length > 0)
            {
                // Each group keeps its user anchor so it is independently renderable.
                // Consumers combining groups must deduplicate messages by durable ID.
                var previousSequence = 0;
                foreach (var turn in groupedTools.GroupBy(tool => tool.TurnGroupId)
                             .OrderBy(turn => turn.Min(tool => tool.RunSequence)))
                {
                    var turnTools = turn.OrderBy(tool => tool.RunSequence).ToArray();
                    var lastSequence = turnTools[^1].RunSequence;
                    if (turnTools[0].RunSequence <= previousSequence
                        || (long)lastSequence - turnTools[0].RunSequence + 1 != turnTools.Length)
                        throw new InvalidOperationException("Durable provider turn tools are not contiguous.");
                    var turnMessages = groupedMessages.Where(message => message.RunSequence == 0
                            || message.RunSequence > previousSequence && message.RunSequence <= lastSequence)
                        .OrderBy(message => message.RunSequence).ToArray();
                    var assistantIds = turnTools.Select(tool => tool.AssistantMessageId).Distinct().ToArray();
                    if (assistantIds.Length != 1 || assistantIds[0] is Guid assistantId
                        && !turnMessages.Any(message => message.Id == assistantId && message.Role == "assistant"))
                        throw new InvalidOperationException("Durable provider turn assistant linkage crosses a compaction boundary.");
                    groups.Add((new ConversationHistoryGroup(
                        ProviderTurnKind, turn.Key, start.CreatedAt, turnMessages, turnTools),
                        1, runId, lastSequence));
                    previousSequence = lastSequence;
                }
                var tail = groupedMessages.Where(message => message.RunSequence == 0
                    || message.RunSequence > previousSequence).ToArray();
                if (tail.Length > 1)
                    groups.Add((new ConversationHistoryGroup(
                        RunKind, runId, start.CreatedAt, tail, []), 1, runId, int.MaxValue));
            }
            else
            {
                groups.Add((new ConversationHistoryGroup(
                    RunKind,
                    runId,
                    start.CreatedAt,
                    groupedMessages,
                    groupedTools), 1, runId, 0));
            }
        }

        return groups
            .OrderBy(entry => entry.Group.CreatedAt)
            .ThenBy(entry => entry.TieBreak)
            .ThenBy(entry => entry.EnvelopeId)
            .ThenBy(entry => entry.Sequence)
            .Select(entry => entry.Group)
            .ToArray();
    }

    internal static ProjectedConversationHistory Apply(
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        ActiveConversationCompaction? compaction)
    {
        if (compaction is null) return new(messages, tools);

        Guid? splitRunId = null;
        HarnessDurableMessage? retainedAnchor = null;
        if (compaction.CutoffKind == ProviderTurnKind)
        {
            var cutoffRuns = tools.Where(tool => tool.TurnGroupId == compaction.CutoffSourceId)
                .Select(tool => tool.RunId).Distinct().ToArray();
            if (cutoffRuns.Length != 1)
                throw new InvalidOperationException("Active conversation compaction provider turn was not present in durable history.");
            splitRunId = cutoffRuns[0];
            retainedAnchor = messages.Single(message => message.RunId == splitRunId && message.RunSequence == 0);
        }
        var groups = BuildGroups(messages, tools, splitRunId);
        var cutoff = -1;
        for (var index = 0; index < groups.Count; index++)
        {
            if (groups[index].Kind == compaction.CutoffKind
                && groups[index].SourceId == compaction.CutoffSourceId)
            {
                cutoff = index;
                break;
            }
        }
        if (cutoff < 0)
            throw new InvalidOperationException(
                "Active conversation compaction cutoff was not present in durable history.");

        var suffix = groups.Skip(cutoff + 1).ToArray();
        return new ProjectedConversationHistory(
            (retainedAnchor is null ? suffix.SelectMany(group => group.Messages)
                : suffix.SelectMany(group => group.Messages).Prepend(retainedAnchor))
                .DistinctBy(message => message.Id).ToArray(),
            suffix.SelectMany(group => group.Tools).ToArray());
    }

    private static void AddOrdinaryGroup(
        ICollection<(ConversationHistoryGroup Group, int TieBreak, Guid EnvelopeId, int Sequence)> groups,
        List<HarnessDurableMessage> pending)
    {
        if (pending.Count == 0) return;
        var grouped = pending.ToArray();
        var last = grouped[^1];
        groups.Add((new ConversationHistoryGroup(
            OrdinaryTurnKind,
            last.Id,
            grouped[0].CreatedAt,
            grouped,
            []), 0, last.Id, 0));
        pending.Clear();
    }
}
