using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed record ConversationCompactionOutcome(
    string Status,
    string Reason,
    Guid? CompactionId = null,
    int? UsageBefore = null,
    int? UsageAfter = null,
    string? UsageUnit = null,
    string? CutoffKind = null,
    Guid? CutoffSourceId = null,
    int? ProtectedSuffixUsage = null,
    int? RemainingOlderCandidateGroups = null);

internal sealed class ConversationCompactionMaintenance(
    IConfiguration configuration,
    CompactionPolicySettings settings,
    IRuntimeSettingsAccessor runtimeSettings,
    ProviderAdapterCatalog providerAdapters,
    ProviderCompactionService compactionService,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ILogger<ConversationCompactionMaintenance> logger,
    PromptTokenBounds? promptBounds = null)
{
    private const string InterruptedError =
        "Conversation compaction was interrupted before it completed.";
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // compacted: the caller's CompactedHistoryPayload.OmitSql choice for the scope.
    // True when this maintenance adopted a new compaction.
    internal async Task<bool> TryMaintainConversationAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid triggerRunId,
        ProviderConfig contextProvider,
        CancellationToken cancellationToken,
        bool compacted = false)
        => (await MaintainAsync(ownerUserId, conversationId, triggerRunId,
            contextProvider, null, false, cancellationToken, compacted: compacted)).Status == "compacted";

    internal bool IsUnderPressure(long usage, long maximum, int reserved = 0) =>
        usage >= (maximum / 100 * settings.TriggerPercentage
            + (maximum % 100 * settings.TriggerPercentage + 99) / 100)
        || !HasResponseHeadroom(usage, maximum, reserved);

    // Keep this subtraction ordered so an untrusted/provider-reported usage value
    // cannot overflow while deciding whether a request still has one response token.
    internal static bool HasResponseHeadroom(long usage, long maximum, int reserved)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usage);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        ArgumentOutOfRangeException.ThrowIfNegative(reserved);
        return usage < maximum && reserved < maximum - usage;
    }

    internal static bool ShouldAutomaticallyMaintain(
        long durableUsage, int contextMaximum, int triggerPercentage,
        ContextRequestMeasurement? boundaryMeasurement)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(durableUsage);
        var durableAtThreshold = durableUsage >= ConversationCompactionPlanner.TriggerTokens(
            contextMaximum, triggerPercentage);
        // A draft, attachment, or other transient request addition can cross the
        // nominal threshold even though there is ample response room. Compaction
        // cannot remove that addition, so do not compact durable history early for
        // it. At actual admission exhaustion, attempt to free durable room.
        var admissionExhausted = boundaryMeasurement is { } boundary
            && !HasResponseHeadroom(boundary.PromptUsage, boundary.MaximumUsage,
                boundary.ReservedResponseTokens ?? 0);
        return durableAtThreshold || admissionExhausted;
    }

    internal Task<ConversationCompactionOutcome> MaintainAtBoundaryAsync(
        Guid ownerUserId, Guid conversationId, Guid triggerRunId,
        ProviderConfig contextProvider, ContextRequestMeasurement measurement,
        CancellationToken cancellationToken, bool compacted = false, long? roomNeeded = null) =>
        MaintainAsync(ownerUserId, conversationId, triggerRunId, contextProvider,
            null, false, cancellationToken, measurement, compacted: compacted, roomNeeded: roomNeeded);

    internal Task<ConversationCompactionOutcome> CompactAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid triggerRunId,
        ProviderConfig contextProvider,
        string? hint,
        CancellationToken cancellationToken,
        bool compacted = false)
        => MaintainAsync(ownerUserId, conversationId, triggerRunId,
            contextProvider, hint, true, cancellationToken, compacted: compacted);

    // A user can compact an idle ordinary conversation after selecting a provider
    // with a smaller context window. There is deliberately no synthetic run: the
    // null trigger is the durable representation of the ordinary scope.
    internal Task<ConversationCompactionOutcome> CompactOrdinaryAsync(
        Guid ownerUserId,
        Guid conversationId,
        ProviderConfig contextProvider,
        CancellationToken cancellationToken, bool requireFailureSettlement = false) =>
        MaintainAsync(ownerUserId, conversationId, null, contextProvider,
            null, true, cancellationToken, requireFailureSettlement: requireFailureSettlement);

    private async Task<ConversationCompactionOutcome> MaintainAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid? triggerRunId,
        ProviderConfig contextProvider,
        string? hint,
        bool manual,
        CancellationToken cancellationToken,
        ContextRequestMeasurement? boundaryMeasurement = null,
        bool requireFailureSettlement = false,
        bool compacted = false,
        // What must fit beside the compacted history, the reply's reserve included (a subagent's report, LongWakes).
        long? roomNeeded = null)
    {
        ArgumentNullException.ThrowIfNull(contextProvider);
        ProviderCompactionService.ValidateCompactionHint(hint);
        cancellationToken.ThrowIfCancellationRequested();
        if (!contextProvider.VisibleTo(ownerUserId))
            throw new ArgumentException(
                "The context provider snapshot must belong to the conversation owner.",
                nameof(contextProvider));

        Guid? pendingId = null;
        Guid? scopeId = null;
        Guid? previousFailure = null;
        var phase = "preparation";
        ProviderConfig? diagnosticProvider = contextProvider;
        ConversationCompactionOutcome? committedOutcome = null;
        async Task<ConversationCompactionOutcome> FinishAsync(ConversationCompactionOutcome outcome)
        {
            if (scopeId is Guid scope)
            {
                await ConversationMaintenanceFailures.ResolveAsync(_connectionString, ownerUserId,
                    conversationId, scope, "conversation", previousFailure, cancellationToken);
                deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            }
            return outcome;
        }
        try
        {
            var loaded = await LoadAsync(ownerUserId, conversationId, triggerRunId, cancellationToken, contextProvider: contextProvider,
                omitCompactedPayloads: compacted);
            if (loaded is null) return new("deferred", triggerRunId.HasValue
                ? "The conversation no longer has this active run."
                : "The conversation no longer exists or has no ordinary execution scope.");
            scopeId = loaded.ScopeId;
            previousFailure = await ConversationMaintenanceFailures.ReadVersionAsync(
                _connectionString, ownerUserId, conversationId, loaded.ScopeId, "conversation", cancellationToken);
            var configurationSnapshot = await CompactionPublicationGuard.ConfigurationAsync(
                _connectionString, ownerUserId, conversationId, contextProvider.Id, cancellationToken, runId: triggerRunId);
            var (coding, ownWorktree) = await CodingStore.CodingCatalogAsync(_connectionString, ownerUserId, conversationId, cancellationToken);
            var effectiveTools = ConversationToolCatalog.WithMcp(ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(loaded.IsSubagent,
                configurationSnapshot.CloakBound, coding,
                configurationSnapshot.LanguageTools, nodeTools: configurationSnapshot.NodeTools, sshTools: configurationSnapshot.SshTools,
                audioTools: configurationSnapshot.AudioTools, delegates: loaded.Delegates, ownWorktree: ownWorktree,
                ebayTools: configurationSnapshot.EbayTools),
                configurationSnapshot.DisabledTools), configurationSnapshot.Mcp);
            var projected = ConversationCompactionProjection.Apply(
                loaded.Messages, loaded.Tools, loaded.ActiveCompaction);
            var groups = ConversationCompactionProjection.BuildGroups(
                projected.Messages, projected.Tools, triggerRunId);
            // A lone completed run with tools can still be split at its provider turns below.
            if (groups.Count == 0 || (groups.Count == 1
                    && groups[0] is not { Kind: ConversationCompactionProjection.RunKind, Tools.Count: > 0 }))
                return await FinishAsync(new("no_eligible_history", "No completed prefix can be removed while retaining the current task and recent history."));

            var hasExactMetrics = providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                contextProvider.Type, out var promptMetrics);
            var byteAnalysis = boundaryMeasurement is { UsageUnit: "utf8_bytes", IsExact: false };
            hasExactMetrics &= !byteAnalysis;
            var usesNativeStoragePressure = !hasExactMetrics
                && providerAdapters.GetDescriptor(contextProvider.Type)
                    .Supports(ProviderCapabilities.NativeContinuation);
            if (!hasExactMetrics && !usesNativeStoragePressure && !byteAnalysis) return new("not_needed", "This provider does not expose a supported context measurement.");

            var usageUnit = hasExactMetrics ? "tokens" : "utf8_bytes";
            var pressureRequested = boundaryMeasurement is not null && IsUnderPressure(
                boundaryMeasurement.PromptUsage, boundaryMeasurement.MaximumUsage,
                boundaryMeasurement.ReservedResponseTokens ?? 0);
            if (!manual && boundaryMeasurement is not null && !pressureRequested)
                return await FinishAsync(new("not_needed", "Usage is below the automatic maintenance threshold.",
                    UsageBefore: checked((int)boundaryMeasurement.PromptUsage), UsageUnit: boundaryMeasurement.UsageUnit));

            int contextMaximum;
            int currentUsage;
            var measurementOptions = new HarnessPromptMeasurementOptions(loaded.ReasoningEffort);
            var configurationFingerprint = configurationSnapshot.Fingerprint;
            // Retained status frames are current context (and fingerprinted); every
            // post-compaction measurement omits them because adoption retires them.
            var canonicalBefore = byteAnalysis
                ? CreateMaintenanceTranscript(
                    HarnessTranscript.CreateConversation(loaded.SystemPrompt, loaded.ActiveCompaction, [], []),
                    groups, loaded.Skills, loaded.ReplayPolicy, loaded.StatusFrames)
                : CreateProjectedTranscript(loaded.SystemPrompt, loaded.ActiveCompaction,
                    projected.Messages, projected.Tools, loaded.Skills, loaded.ReplayPolicy,
                    loaded.StatusFrames);
            var countedContextFingerprint = CompactionPublicationGuard.PromptFingerprint(
                canonicalBefore, loaded.EvidenceEpoch, loaded.ReasoningEffort);
            async Task<int> CountPromptAsync(IReadOnlyList<HarnessMessage> input)
            {
                var prepared = input as List<HarnessMessage> ?? input.ToList();
                await HarnessReasoningReplay.MaterializeAsync(prepared, loaded.ReplayPolicy,
                    _connectionString, ownerUserId, conversationId, loaded.ScopeId, cancellationToken);
                return await promptMetrics!.CountPromptTokensAsync(
                    contextProvider, prepared, HarnessToolChoice.Auto, effectiveTools, measurementOptions, cancellationToken);
            }
            if (hasExactMetrics)
            {
                phase = "measurement";
                if (boundaryMeasurement is { UsageUnit: "tokens", IsExact: true })
                {
                    contextMaximum = checked((int)boundaryMeasurement.MaximumUsage);
                }
                else
                {
                    var metadata = ProviderResultContract.Validate(
                        await promptMetrics!.GetOrchestrationMetadataAsync(contextProvider, cancellationToken));
                    if (metadata.Capability.ContextMaximum is not int maximum)
                        return new("not_needed", "The provider context capacity is unavailable.");
                    contextMaximum = maximum;
                }
                // Automatic maintenance at a run's start mostly finds plenty of room, which the
                // last request's count and what was added since show without another count.
                var identity = PromptTokenBounds.Identity.From(loaded.ScopeId, contextProvider, loaded.ReasoningEffort, loaded.ReplayPolicy);
                if (!manual && boundaryMeasurement is null
                    && promptBounds?.UpperBound(identity, effectiveTools, canonicalBefore)
                        < ConversationCompactionPlanner.TriggerTokens(contextMaximum, settings.TriggerPercentage))
                    return await FinishAsync(new("not_needed", "Usage is below the automatic maintenance threshold."));
                // The boundary request includes live media and transient runtime
                // metadata. Compare canonical durable projections on both sides
                // so removing that transient content cannot masquerade as savings.
                currentUsage = ProviderResultContract.ValidatePromptTokenCount(
                    await CountPromptAsync(canonicalBefore));
                promptBounds?.Record(identity, effectiveTools, canonicalBefore, currentUsage);
            }
            else
            {
                // Byte analysis keeps the transport bound it was measured against;
                // native continuation keeps its labeled storage-pressure maximum.
                contextMaximum = byteAnalysis
                    ? checked((int)boundaryMeasurement!.MaximumUsage)
                    : HarnessProviderLimits.MaxNativeContextContentBytes;
                currentUsage = HarnessTranscript.MeasureUtf8(canonicalBefore, loaded.ReplayPolicy);
            }
            if (!manual && !ShouldAutomaticallyMaintain(currentUsage, contextMaximum,
                    settings.TriggerPercentage, boundaryMeasurement))
                return await FinishAsync(new("not_needed", "Usage is below the automatic maintenance threshold.", UsageBefore: currentUsage, UsageUnit: usageUnit));

            var measurement = hasExactMetrics
                ? await MaintenancePromptMeasurement.CreateAsync(
                    projected.Messages.Where(message => message.Role == "user")
                        .Select(message => HarnessMessage.User(message.Content)).ToArray(), CountPromptAsync, contextProvider.Type, cancellationToken)
                : null;
            var byteBaseline = hasExactMetrics ? 0
                : HarnessTranscript.MeasureUtf8(HarnessTranscript.Create("", []));

            async Task<int> MeasureGroupsAsync(int start, int count)
            {
                var selected = groups.Skip(start).Take(count).ToArray();
                var transcript = byteAnalysis
                    ? CreateMaintenanceTranscript(HarnessTranscript.Create("", []), selected, replayPolicy: loaded.ReplayPolicy)
                    : HarnessTranscript.Create("",
                        selected.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
                        selected.SelectMany(group => group.Tools).ToArray(), replayPolicy: loaded.ReplayPolicy);
                return measurement is not null
                    ? await measurement.WeightAsync(transcript)
                    : Math.Max(0, HarnessTranscript.MeasureUtf8(transcript, loaded.ReplayPolicy) - byteBaseline);
            }

            var configuredProtectedSuffix = hasExactMetrics
                ? settings.ProtectedSuffixTokens
                : (int)Math.Min(
                    int.MaxValue, (long)settings.ProtectedSuffixTokens * 4);
            var protectedSuffixCap = ConversationCompactionPlanner.ProtectedSuffixCap(contextMaximum);
            if (measurement is not null)
            {
                // Everything a compaction keeps besides the history: the system prompt, the tools, the skills and the summaries.
                var fixedUsage = measurement.BaseWindowTokens + (long)await measurement.WeightAsync(SkillContextSession.ReserveRebuild(
                    HarnessTranscript.CreateConversation(loaded.SystemPrompt, loaded.ActiveCompaction, [], []), loaded.Skills, newWindow: true));
                if (loaded.ActiveCompaction is null)
                    fixedUsage += LongEventAdmission.SummaryTokens(await runtimeSettings.GetAsync(cancellationToken));
                protectedSuffixCap = ConversationCompactionPlanner.ProtectedSuffixCap(contextMaximum, settings.TriggerPercentage, fixedUsage);
            }
            var protectedSuffixTarget = Math.Min(configuredProtectedSuffix, protectedSuffixCap);
            // The shortest group suffix reaching the protected target, or null when the
            // current task and recent iterations leave no eligible prefix.
            async Task<(int Count, int Usage)?> SelectProtectedSuffixAsync()
            {
                // Never summarize the newest active iteration: its results may include
                // media awaiting consumption, or siblings of a pending checkpoint tool.
                // An idle ordinary scope has none; a null trigger must not match the
                // null run ID of run-less messages and protect everything after them.
                var protectedActiveGroup = triggerRunId is null ? null : groups.LastOrDefault(group =>
                    group.Messages.Any(message => message.RunId == triggerRunId));
                var retained = protectedActiveGroup is null
                    ? 1
                    : groups.Count - groups.TakeWhile(group =>
                        !ReferenceEquals(group, protectedActiveGroup)).Count();
                if (retained == groups.Count) return null;

                // Token counts are not additive across independently rendered groups.
                // Grow whole suffixes geometrically, then refine while preserving a
                // measured-safe candidate; a long run needs logarithmic tokenizer calls.
                var insufficient = retained - 1;
                var usage = await MeasureGroupsAsync(groups.Count - retained, retained);
                while (usage < protectedSuffixTarget && retained < groups.Count - 1)
                {
                    insufficient = retained;
                    retained = (int)Math.Min(groups.Count - 1L, (long)retained * 2);
                    usage = await MeasureGroupsAsync(groups.Count - retained, retained);
                }
                if (usage < protectedSuffixTarget) return null;
                while (retained - insufficient > 1)
                {
                    var candidateCount = insufficient + (retained - insufficient) / 2;
                    var candidateUsage = await MeasureGroupsAsync(groups.Count - candidateCount, candidateCount);
                    if (candidateUsage >= protectedSuffixTarget)
                    {
                        retained = candidateCount;
                        usage = candidateUsage;
                    }
                    else insufficient = candidateCount;
                }
                return (retained, usage);
            }

            // Completed runs are normally whole groups, so ordinary cutoffs stay at run
            // boundaries. A completed run that would carry the protected suffix past its
            // cap, or that is the first group when whole groups leave no
            // eligible prefix, is split at its provider turns like an active run so its
            // earlier turns stay compactable.
            // A whole run group with tools is never the active run, which is already split.
            var suffix = await SelectProtectedSuffixAsync();
            var boundaryGroup = suffix is { } wholeSuffix ? groups[groups.Count - wholeSuffix.Count] : groups[0];
            Guid? boundarySplitRunId = null;
            if ((suffix is null || suffix.Value.Usage > protectedSuffixCap)
                && boundaryGroup is { Kind: ConversationCompactionProjection.RunKind, Tools.Count: > 0 })
            {
                boundarySplitRunId = boundaryGroup.SourceId;
                groups = ConversationCompactionProjection.BuildGroups(
                    projected.Messages, projected.Tools, triggerRunId, boundarySplitRunId);
                suffix = await SelectProtectedSuffixAsync();
            }
            // Recent history that would leave no room for it is summarized too: only the active run is kept.
            if (roomNeeded is { } room && (suffix is null
                || Math.Max(0L, currentUsage - await MeasureGroupsAsync(0, groups.Count)) + suffix.Value.Usage
                    + LongEventAdmission.SummaryTokens(await runtimeSettings.GetAsync(cancellationToken)) + room > contextMaximum))
            {
                protectedSuffixTarget = 1;
                suffix = await SelectProtectedSuffixAsync();
            }
            if (suffix is not { } protectedSuffix)
                return await FinishAsync(new("no_eligible_history", "The current task and protected recent iterations leave no eligible prefix.", UsageBefore: currentUsage, UsageUnit: usageUnit));
            var (retainedCount, protectedSuffixUsage) = protectedSuffix;
            var compactableGroups = groups.Take(groups.Count - retainedCount).ToArray();

            phase = "preparation";
            diagnosticProvider = null;
            var compactionProvider = await compactionService.ResolveProviderAsync(ownerUserId, cancellationToken);
            diagnosticProvider = compactionProvider;
            var compactionAdmission = await compactionService
                .GetConversationSummaryAdmissionAsync(
                    compactionProvider, cancellationToken);
            var currentRuntimeSettings = await runtimeSettings.GetAsync(cancellationToken);
            var preparedPrefix = await PreparePrefixAsync(
                compactableGroups,
                compactionProvider,
                compactionAdmission,
                currentRuntimeSettings.RecentSummaryTargetCharacters,
                cancellationToken, hint, byteAnalysis, loaded.ReplayPolicy);
            if (preparedPrefix is null) return await FinishAsync(new("no_eligible_history", "The selected historical prefix could not be admitted within the summarizer budget and bounded chunk limits; no summary was generated.", UsageBefore: currentUsage, UsageUnit: usageUnit));
            PreparedConversationSummary? preparedArchive = null;
            var preservedArchive = loaded.ActiveCompaction?.ArchiveContent ?? "";
            if (loaded.ActiveCompaction is { } active
                && (!string.IsNullOrWhiteSpace(active.ArchiveContent)
                    || !string.IsNullOrWhiteSpace(active.RecentContent)))
            {
                preparedArchive = await compactionService.TryPrepareArchiveConversationAsync(
                    compactionProvider,
                    new ArchiveConversationSummarySource(
                        active.ArchiveContent, active.RecentContent),
                    compactionAdmission,
                    currentRuntimeSettings.ArchiveSummaryTargetCharacters,
                    cancellationToken, hint);
                if (preparedArchive is null) return await FinishAsync(new("no_eligible_history", "Existing summaries do not fit the summarizer input budget.", UsageBefore: currentUsage, UsageUnit: usageUnit));
            }
            var compactedGroups = compactableGroups
                .Take(preparedPrefix.GroupCount)
                .ToArray();
            phase = "measurement";
            diagnosticProvider = contextProvider;

            var sourceMessages = compactedGroups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray();
            var sourceTools = compactedGroups.SelectMany(group => group.Tools).ToArray();
            var cutoffGroup = compactedGroups[^1];
            var sourceUsage = await MeasureGroupsAsync(0, preparedPrefix.GroupCount);
            pendingId = Guid.NewGuid();
            phase = "persistence";
            var sourceDigest = DigestSource(
                loaded.ActiveCompaction, sourceMessages, sourceTools);
            await BeginAsync(
                pendingId.Value,
                ownerUserId,
                conversationId,
                loaded.ScopeId,
                loaded.EvidenceEpoch,
                loaded.ActiveCompaction?.Id,
                triggerRunId,
                cutoffGroup,
                compactedGroups.Length,
                sourceUsage,
                sourceDigest,
                currentUsage,
                contextMaximum,
                protectedSuffixUsage,
                usageUnit,
                compactionProvider,
                cancellationToken);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);

            phase = "summarization";
            diagnosticProvider = compactionProvider;
            var usageAttribution = ProviderCallAttribution.For(ownerUserId, ProviderCallPurpose.Compaction);
            var recentResult = await compactionService.SummarizePreparedConversationAsync(
                compactionProvider, preparedPrefix.Summary, cancellationToken, usageAttribution);
            var archiveResult = preparedArchive is null
                ? new ConversationSummaryResult(preservedArchive, 0)
                : await compactionService.SummarizePreparedConversationAsync(
                    compactionProvider, preparedArchive, cancellationToken, usageAttribution);

            if (loaded.Ledger)
            {
                // A turn that is cut in two keeps its message, which the compaction that removes it lists.
                var kept = groups.Skip(preparedPrefix.GroupCount).SelectMany(group => group.Messages).Select(message => message.Id).ToHashSet();
                await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
                // A tenth of a small window, at about four characters a token. A summary that fills its column gives way to a short list.
                const int column = ProviderCompactionService.MaxConversationSummaryCharacters - 2;
                if (await TaskLedgerMessages.ListAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, conversationId, triggerRunId,
                        [.. sourceMessages.Where(message => message.Role == "user" && !kept.Contains(message.Id)).Select(message => message.Id)],
                        Math.Min(Math.Max(column - recentResult.Content.Length, TaskLedgerMessages.LeastListCharacters),
                            hasExactMetrics ? (int)Math.Min(contextMaximum * 4L / 10, int.MaxValue) : contextMaximum / 10), cancellationToken) is { } list)
                    recentResult = recentResult with { Content = $"{TextBounds.Truncate(recentResult.Content, column - list.Length)}\n\n{list}" };
            }

            // A committed compaction retains lookup receipts, not procedural bodies,
            // including lookups in its protected suffix. Measure that actual projection.
            var retainedGroups = groups.Skip(preparedPrefix.GroupCount)
                .Select(group => group with
                {
                    Tools = group.Tools.Select(tool => tool.ToolName == SkillLookupTool.Name
                    ? tool with { ResultContent = SkillLookupTool.SummaryReceipt(tool.ResultContent) } : tool).ToArray()
                }).ToArray();
            phase = "measurement";
            diagnosticProvider = contextProvider;
            var compactedTranscript = byteAnalysis
                ? CreateMaintenanceTranscript(
                    HarnessTranscript.CreateConversation(loaded.SystemPrompt,
                        archiveResult.Content, recentResult.Content, [], []), retainedGroups, replayPolicy: loaded.ReplayPolicy)
                : CreateProjectedTranscript(
                loaded.SystemPrompt,
                archiveResult.Content,
                recentResult.Content,
                retainedGroups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
                retainedGroups.SelectMany(group => group.Tools).ToArray(), replayPolicy: loaded.ReplayPolicy);
            compactedTranscript = SkillContextSession.ReserveRebuild(compactedTranscript, loaded.Skills, newWindow: true);
            var contextUsageAfter = hasExactMetrics
                ? ProviderResultContract.ValidatePromptTokenCount(
                    await CountPromptAsync(compactedTranscript))
                : HarnessTranscript.MeasureUtf8(compactedTranscript, loaded.ReplayPolicy);
            if (contextUsageAfter >= currentUsage)
            {
                await TryFailAsync(pendingId.Value, ownerUserId, conversationId,
                    "Conversation compaction did not reduce projected context usage.", requireFailureSettlement);
                return new("not_needed", "The proposed summary did not reduce context usage; the prior projection was retained.", pendingId,
                    currentUsage, contextUsageAfter, usageUnit);
            }

            // The persisted receipt describes the summary projection without its own text.
            // Admission of the actual projection must also include that deterministic receipt.
            var candidateCompaction = new ActiveConversationCompaction(pendingId.Value, cutoffGroup.Kind,
                cutoffGroup.SourceId, archiveResult.Content, recentResult.Content,
                new ConversationCompactionReceipt(currentUsage, contextUsageAfter,
                    contextMaximum, protectedSuffixUsage, usageUnit));
            var withReceipt = byteAnalysis
                ? CreateMaintenanceTranscript(
                    HarnessTranscript.CreateConversation(loaded.SystemPrompt, candidateCompaction, [], []),
                    retainedGroups, replayPolicy: loaded.ReplayPolicy)
                : CreateProjectedTranscript(
                loaded.SystemPrompt,
                candidateCompaction,
                retainedGroups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
                retainedGroups.SelectMany(group => group.Tools).ToArray(), replayPolicy: loaded.ReplayPolicy);
            withReceipt = SkillContextSession.ReserveRebuild(withReceipt, loaded.Skills, newWindow: true);
            var actualUsageAfter = hasExactMetrics
                ? ProviderResultContract.ValidatePromptTokenCount(
                    await CountPromptAsync(withReceipt))
                : HarnessTranscript.MeasureUtf8(withReceipt, loaded.ReplayPolicy);
            var aggregateContentBytes = 0;
            var fitsAggregateContent = true;
            if (byteAnalysis)
            {
                foreach (var message in withReceipt)
                {
                    if (message.Content is not null
                        && !HarnessTranscript.TryAddContextContentBytes(ref aggregateContentBytes, message.Content, contextMaximum))
                    {
                        fitsAggregateContent = false;
                        break;
                    }
                }
            }
            if (!fitsAggregateContent)
            {
                await TryFailAsync(pendingId.Value, ownerUserId, conversationId,
                    "Conversation compaction still exceeded the provider aggregate content limit.", requireFailureSettlement);
                return new("not_needed", "Protected history still exceeds the provider content limit; the prior projection was retained.",
                    pendingId, currentUsage, actualUsageAfter, usageUnit);
            }
            if (actualUsageAfter >= currentUsage)
            {
                await TryFailAsync(pendingId.Value, ownerUserId, conversationId,
                    "Conversation compaction did not reduce context usage including its receipt.", requireFailureSettlement);
                return new("not_needed", "Receipt overhead eliminated the proposed savings; the prior projection was retained.", pendingId,
                    currentUsage, actualUsageAfter, usageUnit);
            }

            phase = "persistence";
            await CompleteAsync(
                pendingId.Value,
                ownerUserId,
                conversationId,
                loaded.ActiveCompaction?.Id,
                archiveResult.Content,
                recentResult.Content,
                checked(archiveResult.CompletionTokens + recentResult.CompletionTokens),
                contextUsageAfter,
                triggerRunId,
                boundarySplitRunId,
                compactedGroups.Length,
                sourceDigest,
                contextProvider, configurationFingerprint, countedContextFingerprint,
                CompactionPublicationGuard.SettingsFingerprint(currentRuntimeSettings), byteAnalysis,
                cancellationToken);
            committedOutcome = new("compacted", "Compaction committed; rebuild the provider context before resuming generation. Usage after includes the receipt.",
                pendingId, currentUsage, actualUsageAfter, usageUnit, cutoffGroup.Kind,
                cutoffGroup.SourceId, protectedSuffixUsage, compactableGroups.Length - preparedPrefix.GroupCount);
            await ConversationMaintenanceFailures.ResolveAsync(_connectionString, ownerUserId,
                conversationId, loaded.ScopeId, "conversation", previousFailure, cancellationToken);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            return committedOutcome;
        }
        catch (OperationCanceledException cancelled) when (cancellationToken.IsCancellationRequested)
        {
            if (pendingId.HasValue)
                await TryFailAsync(pendingId.Value, ownerUserId, conversationId,
                    InterruptedError, requireFailureSettlement, cancelled);
            throw;
        }
        catch (Exception exception)
        {
            // Required settlement already failed; do not replay that possibly
            // committed write or hide it inside an ordinary provider outcome.
            if (exception is CompactionFailureSettlementException) throw;
            if (committedOutcome is not null)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Compaction {CompactionId} committed but its diagnostic resolution was unavailable", pendingId);
                deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
                return committedOutcome with
                {
                    Reason = committedOutcome.Reason
                    + " Maintenance diagnostics could not be resolved; refresh durable state before interpreting an older warning."
                };
            }
            var reported = phase == "persistence" && exception is PostgresException
            { SqlState: "40001" or "40P01" or "55P03" }
                ? new CompactionContextChangedException(exception) : exception;
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                reported,
                "Conversation {ConversationId} could not be compacted; verbatim context was retained",
                conversationId);
            var failure = "Conversation compaction failed; verbatim context was retained. "
                + ProviderCompactionService.FailureReason(reported);
            if (pendingId.HasValue)
            {
                await TryFailAsync(
                    pendingId.Value, ownerUserId, conversationId, failure, requireFailureSettlement, reported);
            }
            if (scopeId is Guid scope)
            {
                await ConversationMaintenanceFailures.RecordPreservingFailureAsync(_connectionString, ownerUserId,
                    conversationId, scope, "conversation", phase, diagnosticProvider, reported, cancellationToken);
                deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
            }
            return new("failed", failure, pendingId);
        }
    }

    // omitCompactedPayloads: the caller's CompactedHistoryPayload.OmitSql choice (or a compaction just
    // adopted); then compacted-prefix payloads are omitted. Otherwise the original full load (the tests' equivalence oracle).
    internal async Task<LoadedConversation?> LoadAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid? triggerRunId,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null, ProviderConfig? contextProvider = null,
        bool omitCompactedPayloads = false)
    {
        var scopeSelection = triggerRunId.HasValue
            ? ExecutionScopes.ContextSelectionSql
            : "(SELECT id FROM execution_scopes WHERE owner_user_id=@owner_user_id "
              + "AND conversation_id=@conversation_id AND kind='ordinary')";
        var runJoin = triggerRunId.HasValue
            ? "INNER JOIN runs r ON r.id = @run_id AND r.conversation_id = c.id "
              + "AND r.owner_user_id = c.owner_user_id AND r.status = 'running'"
            : "";
        // A run's null/default control is still its immutable selected mode.
        // Idle maintenance instead measures the next current conversation request.
        var effortExpression = triggerRunId.HasValue
            ? "r.provider_reasoning_effort" : "c.reasoning_effort";
        var replayPolicy = ProviderReasoningReplayPolicy.Unknown;
        if (contextProvider is not null
            && !providerAdapters.GetDescriptor(contextProvider.Type).Supports(ProviderCapabilities.NativeContinuation)
            && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(contextProvider.Type, out var metrics))
            replayPolicy = HarnessProviderModelSupport.Validate(await metrics!.GetModelSupportAsync(contextProvider, cancellationToken)).ReplayPolicy;
        var sql = $"""
            SELECT a.system_prompt,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content,
                   cc.context_tokens_before, cc.context_tokens_after,
                   cc.context_maximum_tokens, cc.protected_suffix_rendered_tokens,
                   cc.context_usage_unit,
                   cc.completed_at,
                   -- A member's delegates flag (its depth class); NULL for a conversation that is no member.
                   (SELECT task.delegates FROM team_members task
                       WHERE task.conversation_id=c.id AND task.owner_user_id=c.owner_user_id),
                   scope.id, {effortExpression}, c.agent_id, scope.evidence_epoch
            FROM conversations c
            INNER JOIN execution_scopes scope
                ON scope.id={scopeSelection} AND scope.kind<>'legacy_unknown'
               AND scope.owner_user_id=c.owner_user_id AND scope.conversation_id=c.id
            INNER JOIN agents a ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            {runJoin}
            LEFT JOIN conversation_compactions cc
                ON cc.id = scope.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT m.id, m.run_id, m.run_sequence, m.role,
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, AttachmentSql.MessageContent)},
                   m.created_at, {HarnessReasoningReplaySql.MessageContent},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, HarnessReasoningReplaySql.MessageReference)},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, DeliveredInput.VisiblePartsSql)}{CompactedHistoryPayload.FlagColumn(omitCompactedPayloads)}
            FROM messages m
            {CompactedHistoryPayload.Join("m", omitCompactedPayloads ? scopeSelection : null, isMessage: true)}
            WHERE m.conversation_id = @conversation_id AND m.owner_user_id = @owner_user_id
              AND m.execution_scope_id={scopeSelection}
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at, m.id;

            SELECT id, run_id, run_sequence, provider_call_id, provider_tool_name,
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_arguments_json")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_result_content")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_pair_summary")},
                   provider_turn_id, assistant_message_id, requested_at, completed_at,
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_received_tool_name")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_received_arguments_json")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_correction_note")},
                   {HarnessReasoningReplaySql.ToolContent},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, HarnessReasoningReplaySql.ToolReference("tool_executions"))}{CompactedHistoryPayload.FlagColumn(omitCompactedPayloads)}
            FROM tool_executions
            {CompactedHistoryPayload.Join("tool_executions", omitCompactedPayloads ? scopeSelection : null, isMessage: false)}
            WHERE EXISTS (SELECT 1 FROM runs source_run WHERE source_run.id=tool_executions.run_id
                  AND source_run.execution_scope_id={scopeSelection})
              AND {TranscriptVisibility.ToolSql("tool_executions")}
              AND conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND status NOT IN ('pending', 'running')
              AND provider_tool_name IS NOT NULL
              AND (provider_arguments_json IS NOT NULL OR raw_payload_retired_at IS NOT NULL)
              AND (provider_result_content IS NOT NULL OR provider_pair_summary IS NOT NULL)
              AND provider_turn_id IS NOT NULL
            ORDER BY requested_at, id;
            """;
        // A caller's transaction supplies the fence; otherwise one snapshot of its own.
        await using var ownedTransaction = transaction is null
            ? await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken, System.Data.IsolationLevel.RepeatableRead) : null;
        var connection = ownedTransaction?.Connection ?? transaction!.Connection!;
        var snapshot = ownedTransaction?.Transaction ?? transaction!;
        var codingOverlay = await CodingOverlay.LoadAsync(connection, snapshot, conversationId, triggerRunId, cancellationToken);
        var mcpInstructions = await McpRunCatalog.LoadInstructionsAsync(connection, snapshot, ownerUserId, conversationId,
            triggerRunId, cancellationToken);
        var multiUserChannel = await MultiUserChannel.LoadAsync(connection, snapshot, ownerUserId, conversationId,
            triggerRunId, cancellationToken);
        var voiceBinding = await VoiceChannel.LoadAsync(connection, snapshot, ownerUserId, conversationId, false, cancellationToken);
        var subagents = await SubagentNumber.LoadAsync(connection, snapshot, ownerUserId, conversationId, triggerRunId, cancellationToken);
        var chatLedger = await TaskLedgerStore.InChatAsync(connection, snapshot, ownerUserId, conversationId, triggerRunId, codingOverlay, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, snapshot);
        command.Parameters.Add("run_id", NpgsqlDbType.Uuid).Value = (object?)triggerRunId ?? DBNull.Value;
        command.Parameters.AddWithValue("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)triggerRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("include_reasoning", replayPolicy != ProviderReasoningReplayPolicy.Unknown);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var isSubagent = !reader.IsDBNull(12);
        var delegates = isSubagent && reader.GetBoolean(12);
        var scopeId = reader.GetGuid(13);
        var effort = reader.IsDBNull(14) ? null : reader.GetString(14);
        var agentId = reader.GetGuid(15);
        var evidenceEpoch = reader.GetInt64(16);
        var systemPrompt = CodingOverlay.EffectiveSystemPrompt(reader.GetString(0), isSubagent, codingOverlay, mcpInstructions,
            multiUserChannel, delegates, voiceBinding && !isSubagent, subagents?.InPrompt ?? SubagentNumber.Automatic, chatLedger);
        var active = ActiveConversationCompaction.Read(reader, 1);

        var messages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            messages.Add(HarnessDurableMessage.Read(reader, omitCompactedPayloads ? 9 : null));

        var tools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tools.Add(HarnessDurableToolExecution.Read(reader, active?.CompletedAt, omitCompactedPayloads ? 17 : null));
        }
        var replayHistory = HarnessReasoningReplay.Project(messages, tools, replayPolicy);
        messages = replayHistory.Messages.ToList();
        tools = replayHistory.Tools.ToList();
        await reader.DisposeAsync();
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> skills = [];
        IReadOnlyList<RuntimeStatusFrame> statusFrames = [];
        if (contextProvider is not null)
        {
            var window = SkillContextSession.WindowKey(active?.Id, contextProvider, effort);
            skills = await SkillContextSession.LoadRetainedAsync(_connectionString,
                ownerUserId, agentId, scopeId, window,
                cancellationToken, connection, snapshot,
                providerAdapters.GetDescriptor(contextProvider.Type).Supports(ProviderCapabilities.NativeContinuation));
            statusFrames = await RuntimeStatusFrames.LoadAsync(connection, snapshot, scopeId, window, cancellationToken);
        }
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(cancellationToken);
        return new LoadedConversation(systemPrompt, active, messages, tools, isSubagent, effort, skills, scopeId, evidenceEpoch, replayPolicy,
            statusFrames, delegates, Ledger: !isSubagent && (chatLedger || codingOverlay is { Ledger: true } && !multiUserChannel));
    }

    // Analysis only: validate each indivisible group with the normal builder,
    // but admit a bounded concatenation so old history can be reduced after a
    // completed iteration crosses the aggregate request limit. This transcript
    // never goes directly to a provider; summary admission bounds every chunk.
    // Its bound keeps the serialized-request ratio: four times the text bound.
    private static List<HarnessMessage> CreateMaintenanceTranscript(
        IReadOnlyList<HarnessMessage> prefix,
        IReadOnlyList<ConversationHistoryGroup> groups,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)>? skills = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown,
        IReadOnlyList<RuntimeStatusFrame>? statusFrames = null)
    {
        foreach (var group in groups) HarnessTranscript.Create("", group.Messages, group.Tools, replayPolicy: replayPolicy);
        // Together, for the groups split from one run share its input message and what was delivered during the run.
        var result = prefix.ToList();
        result.AddRange(HarnessTranscript.Create("",
            groups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
            groups.SelectMany(group => group.Tools).ToArray(),
            maximumContentBytes: int.MaxValue, replayPolicy: replayPolicy).Skip(1)); // Without its empty instruction.
        result = RuntimeStatusFrames.Project(result, statusFrames ?? []);
        result = SkillContextSession.Project(result, skills ?? []);
        if (HarnessTranscript.MeasureUtf8(result, replayPolicy) > HarnessProviderLimits.MaxConversationRequestBytes)
            throw new ProviderContextUnavailableException(
                "Conversation maintenance analysis exceeded its bounded transcript limit.");
        return result;
    }

    private static List<HarnessMessage> CreateProjectedTranscript(
        string systemPrompt,
        ActiveConversationCompaction? compaction,
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)>? skills = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown,
        IReadOnlyList<RuntimeStatusFrame>? statusFrames = null)
    {
        var transcript = RuntimeStatusFrames.Project(HarnessTranscript.CreateConversation(
            systemPrompt, compaction, messages, tools, replayPolicy: replayPolicy), statusFrames ?? []);
        var projected = SkillContextSession.Project(transcript, skills ?? []);
        if (HarnessTranscript.MeasureUtf8(projected, replayPolicy) > HarnessProviderLimits.MaxConversationContextContentBytes)
            throw new ProviderContextUnavailableException("Skill guidance exceeded the provider transcript limit.");
        return projected;
    }

    private static List<HarnessMessage> CreateProjectedTranscript(
        string systemPrompt,
        string archiveContent,
        string recentContent,
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)>? skills = null,
        ProviderReasoningReplayPolicy replayPolicy = ProviderReasoningReplayPolicy.Unknown)
    {
        var transcript = HarnessTranscript.CreateConversation(
            systemPrompt, archiveContent, recentContent, messages, tools, replayPolicy: replayPolicy);
        var projected = SkillContextSession.Project(transcript, skills ?? []);
        if (HarnessTranscript.MeasureUtf8(projected, replayPolicy) > HarnessProviderLimits.MaxConversationContextContentBytes)
            throw new ProviderContextUnavailableException("Skill guidance exceeded the provider transcript limit.");
        return projected;
    }

    private async Task BeginAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        Guid scopeId,
        long loadedEvidenceEpoch,
        Guid? parentId,
        Guid? triggerRunId,
        ConversationHistoryGroup cutoff,
        int sourceUnitCount,
        int sourceUsage,
        string sourceDigest,
        int beforeTokens,
        int contextMaximum,
        int protectedSuffixUsage,
        string usageUnit,
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'failed', completed_at = clock_timestamp(),
                error = 'Conversation compaction was interrupted before it completed.'
            WHERE owner_user_id = @owner AND conversation_id = @conversation
              AND ((@run IS NULL AND trigger_run_id IS NULL) OR trigger_run_id IN
                  (SELECT id FROM runs WHERE execution_scope_id=
                      (SELECT execution_scope_id FROM runs WHERE id=@run)))
              AND status = 'pending';

            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, parent_compaction_id, trigger_run_id,
                status, cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                model, context_tokens_before, context_maximum_tokens,
                protected_suffix_rendered_tokens, context_usage_unit,
                provider_id, provider_name, provider_type, provider_base_url,
                provider_model, provider_configuration, provider_request_timeout_seconds)
            VALUES (
                @id, @owner, @conversation, @parent, @run,
                'pending', @cutoff_kind, @cutoff_source_id, @cutoff_created_at,
                @source_unit_count, @source_rendered_tokens, @source_digest,
                @model, @before_tokens, @context_maximum,
                @protected_suffix_usage, @usage_unit,
                @provider_id, @provider_name, @provider_type, @provider_base_url,
                @provider_model, @provider_configuration::jsonb, @provider_timeout);
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Under the conversation lock turn admission takes: once this row is pending, admission
        // refuses, so no rewind or edit can hide the loaded source while it is summarized. One
        // applied since the load (a new evidence epoch) refuses the compaction before any provider
        // sees the now-hidden content; CompleteAsync's fence alone would only reject the result.
        await using (var fence = new NpgsqlCommand("""
            SELECT 1 FROM conversations WHERE id = @conversation AND owner_user_id = @owner FOR UPDATE;
            SELECT evidence_epoch FROM execution_scopes WHERE id = @scope AND owner_user_id = @owner;
            """, connection, transaction))
        {
            fence.Parameters.AddWithValue("conversation", conversationId);
            fence.Parameters.AddWithValue("owner", ownerUserId);
            fence.Parameters.AddWithValue("scope", scopeId);
            await using var reader = await fence.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new CompactionContextChangedException();
            await reader.NextResultAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != loadedEvidenceEpoch)
                throw new CompactionContextChangedException();
        }
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("parent", (object?)parentId ?? DBNull.Value);
        command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)triggerRunId ?? DBNull.Value;
        command.Parameters.AddWithValue("cutoff_kind", cutoff.Kind);
        command.Parameters.AddWithValue("cutoff_source_id", cutoff.SourceId);
        command.Parameters.AddWithValue("cutoff_created_at", cutoff.CreatedAt);
        command.Parameters.AddWithValue("source_unit_count", sourceUnitCount);
        command.Parameters.AddWithValue("source_rendered_tokens", sourceUsage);
        command.Parameters.AddWithValue("source_digest", sourceDigest);
        command.Parameters.AddWithValue("model", provider.Model);
        command.Parameters.AddWithValue("before_tokens", beforeTokens);
        command.Parameters.AddWithValue("context_maximum", contextMaximum);
        command.Parameters.AddWithValue("protected_suffix_usage", protectedSuffixUsage);
        command.Parameters.AddWithValue("usage_unit", usageUnit);
        command.Parameters.AddWithValue("provider_id", provider.Id);
        command.Parameters.AddWithValue("provider_name", provider.Name);
        command.Parameters.AddWithValue("provider_type", provider.Type);
        command.Parameters.AddWithValue("provider_base_url", (object?)provider.BaseUrl?.AbsoluteUri ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_model", provider.Model);
        command.Parameters.Add(new NpgsqlParameter("provider_configuration", NpgsqlDbType.Jsonb)
        {
            Value = (object?)provider.ConfigurationJson ?? DBNull.Value
        });
        command.Parameters.AddWithValue("provider_timeout", (int)provider.RequestTimeout.TotalSeconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task CompleteAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        Guid? expectedParentId,
        string archiveSummary,
        string recentSummary,
        int outputUsage,
        int contextUsageAfter,
        Guid? triggerRunId,
        Guid? boundarySplitRunId,
        int sourceGroupCount,
        string expectedSourceDigest,
        ProviderConfig contextProvider, string expectedConfiguration, string expectedContext,
        string expectedSettings, bool byteAnalysis,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'succeeded', content = @archive_summary,
                recent_content = @recent_summary,
                output_rendered_tokens = @output_tokens,
                context_tokens_after = @context_usage_after,
                completed_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'pending';

            UPDATE execution_scopes
            SET active_compaction_id = @id,
                provider_continuation_id = NULL,
                provider_continuation_fingerprint = NULL
            WHERE conversation_id = @conversation AND owner_user_id = @owner
              AND id=COALESCE(
                  (SELECT execution_scope_id FROM runs WHERE id=@run),
                  (SELECT id FROM execution_scopes WHERE owner_user_id=@owner
                     AND conversation_id=@conversation AND kind='ordinary'))
              AND active_compaction_id IS NOT DISTINCT FROM @parent;
            """;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken, System.Data.IsolationLevel.Serializable);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var fence = new NpgsqlCommand("SET LOCAL lock_timeout='5s'", connection, transaction))
            await fence.ExecuteNonQueryAsync(cancellationToken);
        await CompactionPublicationGuard.LockCloakCatalogAsync(connection, transaction,
            ownerUserId, conversationId, cancellationToken);
        await using (var lockConversation = new NpgsqlCommand(
            "SELECT id FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            lockConversation.Parameters.AddWithValue("conversation", conversationId);
            lockConversation.Parameters.AddWithValue("owner", ownerUserId);
            if (await lockConversation.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("The conversation disappeared before compaction completed.");
        }
        await using (var scopeFence = new NpgsqlCommand("""
            SELECT id FROM execution_scopes WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND id=COALESCE((SELECT execution_scope_id FROM runs WHERE id=@run AND owner_user_id=@owner),
                  (SELECT id FROM execution_scopes WHERE conversation_id=@conversation
                    AND owner_user_id=@owner AND kind='ordinary')) FOR UPDATE;
            """, connection, transaction))
        {
            scopeFence.Parameters.AddWithValue("owner", ownerUserId);
            scopeFence.Parameters.AddWithValue("conversation", conversationId);
            scopeFence.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)triggerRunId ?? DBNull.Value;
            if (await scopeFence.ExecuteScalarAsync(cancellationToken) is null) throw new CompactionContextChangedException();
        }
        var current = await LoadAsync(ownerUserId, conversationId, triggerRunId,
            cancellationToken, transaction, contextProvider, omitCompactedPayloads: expectedParentId is not null);
        if (current is null || current.ActiveCompaction?.Id != expectedParentId)
            throw new InvalidOperationException("The active run or compaction changed before completion.");
        var projected = ConversationCompactionProjection.Apply(current.Messages, current.Tools, current.ActiveCompaction);
        var configuration = await CompactionPublicationGuard.ConfigurationAsync(_connectionString,
            ownerUserId, conversationId, contextProvider.Id, cancellationToken, transaction, triggerRunId);
        // Instance settings, on their own connection: no private row, and the fingerprint above holds them FOR SHARE.
        var settings = await runtimeSettings.GetAsync(cancellationToken);
        var currentGroups = ConversationCompactionProjection.BuildGroups(projected.Messages, projected.Tools, triggerRunId);
        var canonicalCurrent = byteAnalysis
            ? CreateMaintenanceTranscript(HarnessTranscript.CreateConversation(current.SystemPrompt,
                current.ActiveCompaction, [], []), currentGroups, current.Skills, current.ReplayPolicy,
                current.StatusFrames)
            : CreateProjectedTranscript(current.SystemPrompt, current.ActiveCompaction,
                projected.Messages, projected.Tools, current.Skills, current.ReplayPolicy,
                current.StatusFrames);
        if (configuration.Fingerprint != expectedConfiguration
            || CompactionPublicationGuard.SettingsFingerprint(settings) != expectedSettings
            || CompactionPublicationGuard.PromptFingerprint(canonicalCurrent,
                current.EvidenceEpoch, current.ReasoningEffort) != expectedContext)
            throw new CompactionContextChangedException();
        var sourceGroups = ConversationCompactionProjection.BuildGroups(
                projected.Messages, projected.Tools, triggerRunId, boundarySplitRunId)
            .Take(sourceGroupCount).ToArray();
        if (sourceGroups.Length != sourceGroupCount || DigestSource(current.ActiveCompaction,
                sourceGroups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
                sourceGroups.SelectMany(group => group.Tools).ToArray()) != expectedSourceDigest)
            throw new InvalidOperationException("Conversation compaction source changed before completion.");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("parent", (object?)expectedParentId ?? DBNull.Value);
        command.Parameters.AddWithValue("archive_summary", archiveSummary);
        command.Parameters.AddWithValue("recent_summary", recentSummary);
        command.Parameters.AddWithValue("output_tokens", outputUsage);
        command.Parameters.AddWithValue("context_usage_after", contextUsageAfter);
        command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)triggerRunId ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 2)
            throw new InvalidOperationException(
                "Conversation compaction was no longer current when it completed.");
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task FailAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        string error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'failed', error = @error, completed_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'pending';
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("error", error);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task TryFailAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        string error, bool required = false, Exception? primary = null)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await FailAsync(id, ownerUserId, conversationId, error, timeout.Token);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        }
        catch (Exception exception)
        {
            if (required)
                throw new CompactionFailureSettlementException(primary ?? new InvalidOperationException(error), exception);
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception,
                "Could not mark conversation compaction {CompactionId} failed", id);
        }
    }

    private async Task<PreparedPrefix?> PreparePrefixAsync(
        IReadOnlyList<ConversationHistoryGroup> groups,
        ProviderConfig provider,
        ConversationSummaryAdmission admission,
        int targetCharacters,
        CancellationToken cancellationToken,
        string? hint,
        bool byteAnalysis,
        ProviderReasoningReplayPolicy replayPolicy)
    {
        if (groups.Count == 0) return null;

        var sourceTranscript = byteAnalysis
            ? CreateMaintenanceTranscript(HarnessTranscript.Create("", []), groups, replayPolicy: replayPolicy)
            : HarnessTranscript.Create("", groups.SelectMany(group => group.Messages).DistinctBy(message => message.Id).ToArray(),
                groups.SelectMany(group => group.Tools).ToArray(), replayPolicy: replayPolicy);
        var source = new RecentConversationSummarySource(sourceTranscript);
        var full = await compactionService.TryPrepareRecentConversationAsync(
            provider, source, admission, targetCharacters, cancellationToken, hint);
        if (full is not null) return new PreparedPrefix(groups.Count, full);

        var chunked = await compactionService.TryPrepareChunkedRecentConversationAsync(provider,
            source,
            admission, targetCharacters, cancellationToken, hint);
        // Do not fall back to the same tiny prefix before an oversized run:
        // its receipt can consume all savings on every subsequent maintenance pass.
        return chunked is null ? null : new PreparedPrefix(groups.Count, chunked);
    }

    private static string DigestSource(
        ActiveConversationCompaction? active,
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            parent = active is null ? null : new
            {
                active.Id,
                active.ArchiveContent,
                active.RecentContent
            },
            messages = messages.Select(message => new
            {
                message.Id,
                message.RunId,
                message.RunSequence,
                message.Role,
                message.Content,
                message.ReasoningContent
                ,
                message.ReasoningSource
            }),
            tools = tools.Select(tool => new
            {
                tool.Id,
                tool.RunId,
                tool.RunSequence,
                tool.CallId,
                tool.ToolName,
                tool.ArgumentsJson,
                tool.ResultContent,
                tool.IsSummary,
                tool.TurnGroupId,
                tool.AssistantMessageId,
                tool.ReasoningContent
                ,
                tool.ReasoningSource
            })
        });
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    internal sealed record LoadedConversation(
        string SystemPrompt,
        ActiveConversationCompaction? ActiveCompaction,
        IReadOnlyList<HarnessDurableMessage> Messages,
        IReadOnlyList<HarnessDurableToolExecution> Tools,
        bool IsSubagent, string? ReasoningEffort,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> Skills, Guid ScopeId, long EvidenceEpoch,
        ProviderReasoningReplayPolicy ReplayPolicy, IReadOnlyList<RuntimeStatusFrame> StatusFrames, bool Delegates = false,
        // The conversation keeps a task ledger, so a summary ends with the user's own messages (TaskLedgerMessages.ListAsync).
        bool Ledger = false);

    private sealed record PreparedPrefix(
        int GroupCount,
        PreparedConversationSummary Summary);
}
