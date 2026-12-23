using System.Text;
using Npgsql;

internal sealed record ToolPairMaintenanceSnapshot(string ToolName, string Status,
    string ArgumentsJson, string ResultContent, string ProviderCallId, Guid RunId, Guid ScopeId);

internal sealed class CompactionContextChangedException(Exception? inner = null)
    : Exception("Maintenance source or counted context changed before publication; no stale projection was published.", inner);

internal sealed class ToolPairCompactionMaintenance(
    IConfiguration configuration,
    CompactionPolicySettings settings,
    ProviderAdapterCatalog providerAdapters,
    ProviderCompactionService compactionService,
    ILogger<ToolPairCompactionMaintenance> logger,
    GoalLedgerSettings? goalLedgerSettings = null,
    RuntimeContextStatusService? runtimeContextStatusService = null,
    AssistantDeltaBroadcaster? deltaBroadcaster = null)
{
    private readonly RuntimeContextStatusService roleSupport = runtimeContextStatusService ?? new();
    internal const int MaxSummaryAttemptsPerMaintenance = 4;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task MaintainConversationAsync(
        Guid ownerUserId,
        Guid conversationId,
        ProviderConfig contextProvider,
        DateTime asOf,
        CancellationToken cancellationToken,
        Guid? triggerRunId = null,
        bool compacted = false)
    {
        if (asOf.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The maintenance timestamp must be UTC.", nameof(asOf));
        ArgumentNullException.ThrowIfNull(contextProvider);
        if (!contextProvider.VisibleTo(ownerUserId))
            throw new ArgumentException(
                "The context provider snapshot must belong to the conversation owner.",
                nameof(contextProvider));

        Guid? scopeId = null;
        Guid? previousFailure = null;
        var phase = "preparation";
        ProviderConfig? diagnosticProvider = contextProvider;
        var hadFailure = false;
        try
        {
            await RetireExpiredRawPayloadsAsync(
                _connectionString, ownerUserId, conversationId, asOf, cancellationToken);
            var loaded = await LoadAsync(
                ownerUserId, conversationId, contextProvider, cancellationToken, triggerRunId, compacted);
            if (loaded is null) return;
            scopeId = loaded.ScopeId;
            previousFailure = await ConversationMaintenanceFailures.ReadVersionAsync(
                _connectionString, ownerUserId, conversationId, loaded.ScopeId, "toolPair", cancellationToken);
            var effectiveTools = await ConversationToolCatalog.ResolveAsync(loaded.IsSubagent, _connectionString,
                ownerUserId, conversationId, cancellationToken, triggerRunId, loaded.Delegates);
            if (loaded.GoalFrames.Count == 0 && loaded.GoalLedger is not null)
                loaded = loaded with
                {
                    GoalSystemRole = await GoalGuidance.UseSystemRoleAsync(
                    contextProvider, providerAdapters, roleSupport, cancellationToken, effectiveTools)
                };
            if (!loaded.Tools.Any(tool => tool.PairSummary is null
                                         && tool.Status is not ("pending" or "running")))
            {
                await ConversationMaintenanceFailures.ResolveAsync(_connectionString, ownerUserId,
                    conversationId, loaded.ScopeId, "toolPair", previousFailure, cancellationToken);
                return;
            }
            var messageTokens = new Dictionary<Guid, int>();
            var toolTokens = new Dictionary<Guid, (int Call, int Result)>();
            var pairWeights = new Dictionary<Guid, int>();
            MaintenancePromptMeasurement? measurement = null;
            int systemTokens;
            int contextMaximum;
            int protectedSuffix;
            if (providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                    loaded.Provider.Type, out var providerAdapter))
            {
                phase = "measurement";
                var measurementOptions = new HarnessPromptMeasurementOptions(loaded.ReasoningEffort);
                async Task<int> CountPromptAsync(IReadOnlyList<HarnessMessage> input)
                {
                    var prepared = input as List<HarnessMessage> ?? input.ToList();
                    await HarnessReasoningReplay.MaterializeAsync(prepared, loaded.ReplayPolicy,
                        _connectionString, ownerUserId, conversationId, loaded.ScopeId, cancellationToken);
                    return await providerAdapter!.CountPromptTokensAsync(
                        loaded.Provider, prepared, HarnessToolChoice.Auto, effectiveTools, measurementOptions, cancellationToken);
                }
                var metadata = ProviderResultContract.Validate(
                    await providerAdapter!.GetOrchestrationMetadataAsync(
                        loaded.Provider, cancellationToken));
                if (metadata.Capability.ContextMaximum is not int maximum) return;
                contextMaximum = maximum;
                protectedSuffix = ConversationCompactionPlanner.EffectiveProtectedSuffix(
                    settings.ProtectedSuffixTokens, contextMaximum);

                // Below the trigger nothing is summarized, so one exact count of the
                // current context decides it; per-atom weights cost one tokenizer request
                // per message and two per pair. A context beyond the request content
                // bound cannot be counted whole and is planned from those weights.
                var current = CurrentTranscript(loaded);
                if (HarnessTranscript.MeasureUtf8(current, loaded.ReplayPolicy)
                        <= HarnessProviderLimits.MaxConversationContextContentBytes
                    && ProviderResultContract.ValidatePromptTokenCount(await CountPromptAsync(current))
                        < ConversationCompactionPlanner.TriggerTokens(contextMaximum, settings.TriggerPercentage))
                {
                    await ConversationMaintenanceFailures.ResolveAsync(_connectionString, ownerUserId,
                        conversationId, loaded.ScopeId, "toolPair", previousFailure, cancellationToken);
                    deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
                    return;
                }

                measurement = await MaintenancePromptMeasurement.CreateAsync(
                    loaded.Messages.Where(message => message.Role == "user")
                        .Select(message => HarnessMessage.User(message.Content)).ToArray(), CountPromptAsync, loaded.Provider.Type, cancellationToken);
                // Archival planning uses relative valid-window weights, including a
                // conservative fixed anchor/setup charge. It does not claim an exact
                // full-context token total when durable history exceeds request bounds.
                systemTokens = SaturatingAdd(measurement.BaseWindowTokens,
                    [await measurement.WeightAsync(OccupancyBaseTranscript(loaded))]);
                foreach (var message in loaded.Messages)
                {
                    messageTokens[message.Id] = await measurement.WeightAsync(
                        [HarnessMessage.Instruction(""), HarnessMessage.FromStoredText(message.Role, message.Content, message.ReasoningContent).WithReasoningSource(message.ReasoningSource)]);
                }

                foreach (var tool in loaded.Tools)
                {
                    var callCount = await measurement.WeightAsync(ToolCallMessages(tool));
                    var pairCount = await measurement.WeightAsync(ToolPairMessages(tool));
                    pairWeights[tool.Id] = pairCount;
                    toolTokens[tool.Id] = (
                        callCount,
                        Math.Max(0, pairCount - callCount));
                }

            }
            else if (providerAdapters.GetDescriptor(loaded.Provider.Type)
                     .Supports(ProviderCapabilities.NativeContinuation))
            {
                // Native providers retain their own live context, but Core still needs a bounded,
                // reconstructable durable transcript after continuation invalidation. Use exact
                // UTF-8 storage pressure rather than pretending an unavailable tokenizer is exact.
                systemTokens = HarnessTranscript.MeasureUtf8(OccupancyBaseTranscript(loaded));
                foreach (var message in loaded.Messages)
                    messageTokens[message.Id] = Utf8Bytes(message.Content);
                foreach (var tool in loaded.Tools)
                {
                    var callBytes = HarnessTranscript.MeasureUtf8(ToolCallMessages(tool));
                    var pairBytes = HarnessTranscript.MeasureUtf8(ToolPairMessages(tool));
                    pairWeights[tool.Id] = pairBytes;
                    toolTokens[tool.Id] = (callBytes, Math.Max(0, pairBytes - callBytes));
                }
                contextMaximum = HarnessProviderLimits.MaxNativeContextContentBytes;
                protectedSuffix = ConversationCompactionPlanner.EffectiveProtectedSuffix(
                    (int)Math.Min(int.MaxValue, (long)settings.ProtectedSuffixTokens * 4),
                    contextMaximum);
            }
            else
            {
                return;
            }

            var linkedAssistantIds = loaded.Tools
                .Where(tool => tool.AssistantMessageId.HasValue)
                .Select(tool => tool.AssistantMessageId!.Value)
                .ToHashSet();
            // Linked assistant output shares a provider turn with the calls. Attach its
            // planning cost once, without treating that text as removable pair content.
            var assistantCostByTool = new Dictionary<Guid, int>();
            foreach (var group in loaded.Tools.Where(tool => tool.AssistantMessageId.HasValue)
                         .GroupBy(tool => tool.AssistantMessageId!.Value))
            {
                var first = group.OrderBy(tool => tool.RunSequence).ThenBy(tool => tool.Id).First();
                assistantCostByTool[first.Id] = messageTokens[group.Key];
            }
            var sourceMessages = loaded.Messages
                .Where(message => !linkedAssistantIds.Contains(message.Id))
                .Select(message => new ContextSourceMessage(
                    message.Id,
                    message.RunId,
                    message.RunSequence,
                    message.Role,
                    message.CreatedAt,
                    messageTokens[message.Id]))
                .ToArray();
            var sourceTools = loaded.Tools.Select(tool => new ContextSourceToolExecution(
                tool.Id,
                tool.RunId,
                tool.RunSequence,
                tool.CreatedAt,
                SaturatingAdd(toolTokens[tool.Id].Call, [assistantCostByTool.GetValueOrDefault(tool.Id)]),
                toolTokens[tool.Id].Result,
                ParseStatus(tool.Status))).ToArray();
            var units = ConversationCompactionPlanner.BuildUnits(
                sourceMessages,
                sourceTools,
                loaded.ActiveRunId);

            // Maintenance must be able to plan over history which is already larger than the
            // final provider-request content bound. Each durable atom was counted independently
            // above, so do not materialize the complete provider request merely to decide what
            // should be compacted.
            var currentTokens = SaturatingAdd(
                systemTokens,
                units.Select(unit => unit.RenderedTokens));
            var triggerTokens = ConversationCompactionPlanner.TriggerTokens(
                contextMaximum, settings.TriggerPercentage);
            var cut = ConversationCompactionPlanner.Plan(
                units,
                currentTokens,
                contextMaximum,
                settings.TriggerPercentage,
                protectedSuffix);
            var eligible = ConversationCompactionPlanner
                .SelectCompletedToolPairsForMaintenance(units, cut)
                .ToHashSet();

            var candidates = loaded.Tools
                .Where(tool => eligible.Contains(tool.Id) && tool.PairSummary is null)
                .OrderByDescending(tool => pairWeights[tool.Id])
                .ThenBy(tool => tool.CreatedAt)
                .ThenBy(tool => tool.Id)
                .Take(MaxSummaryAttemptsPerMaintenance);
            foreach (var tool in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (currentTokens < triggerTokens) break;
                var rawCost = pairWeights[tool.Id];
                if (rawCost == 0) continue;

                string summary;
                try
                {
                    phase = "summarization";
                    // The compaction service owns provider resolution. A thrown
                    // exception need not identify its selected provider snapshot.
                    diagnosticProvider = null;
                    summary = await compactionService.SummarizeToolPairAsync(
                        ownerUserId,
                        new ToolPairSummarySource(
                            tool.ToolName,
                            tool.Status,
                            tool.ReplayArgumentsJson,
                            tool.ReplayResultContent),
                        cancellationToken);
                }
                catch (CompactionProviderUnavailableException exception)
                {
                    hadFailure = true;
                    await ConversationMaintenanceFailures.RecordPreservingFailureAsync(_connectionString, ownerUserId,
                        conversationId, loaded.ScopeId, "toolPair", phase, diagnosticProvider, exception, cancellationToken);
                    deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
                    continue;
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    hadFailure = true;
                    await ConversationMaintenanceFailures.RecordPreservingFailureAsync(_connectionString, ownerUserId,
                        conversationId, loaded.ScopeId, "toolPair", phase, diagnosticProvider, exception, cancellationToken);
                    deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                        exception,
                        "Tool pair {ToolExecutionId} could not be compacted; raw payload was retained",
                        tool.Id);
                    continue;
                }

                var summarizedTool = tool with { PairSummary = summary };
                phase = "measurement";
                diagnosticProvider = contextProvider;
                int summarizedCost;
                if (measurement is not null)
                {
                    summarizedCost = await measurement.WeightAsync(ToolPairMessages(summarizedTool));
                }
                else
                {
                    summarizedCost = HarnessTranscript.MeasureUtf8(ToolPairMessages(summarizedTool));
                }

                if (!ProvidesUsefulSavings(rawCost, summarizedCost))
                {
                    if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(
                        "Tool pair {ToolExecutionId} summary was discarded because it did not reduce context enough",
                        tool.Id);
                    continue;
                }

                phase = "persistence";
                if (await PersistSummaryAndInvalidateContinuationAsync(
                        _connectionString, ownerUserId, conversationId, tool.Id, summary, asOf,
                        new(tool.ToolName, tool.Status, tool.ArgumentsJson, tool.ResultContent,
                            tool.ProviderCallId, tool.RunId, loaded.ScopeId),
                        cancellationToken))
                    currentTokens = Math.Max(0, currentTokens - (rawCost - summarizedCost));
                else
                {
                    hadFailure = true;
                    await ConversationMaintenanceFailures.RecordPreservingFailureAsync(_connectionString,
                        ownerUserId, conversationId, loaded.ScopeId, "toolPair", phase, contextProvider,
                        new CompactionContextChangedException(), cancellationToken);
                    deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
                }
            }

            await RetireExpiredRawPayloadsAsync(
                _connectionString, ownerUserId, conversationId, asOf, cancellationToken);
            if (!hadFailure)
            {
                await ConversationMaintenanceFailures.ResolveAsync(_connectionString, ownerUserId,
                    conversationId, loaded.ScopeId, "toolPair", previousFailure, cancellationToken);
                deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (scopeId is Guid scope)
            {
                await ConversationMaintenanceFailures.RecordPreservingFailureAsync(_connectionString, ownerUserId,
                    conversationId, scope, "toolPair", phase, diagnosticProvider, exception, cancellationToken);
                deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
            }
            throw;
        }
    }

    internal async Task TryMaintainConversationAsync(
        Guid ownerUserId,
        Guid conversationId,
        ProviderConfig contextProvider,
        DateTime asOf,
        CancellationToken cancellationToken,
        Guid? triggerRunId = null,
        bool compacted = false)
    {
        try
        {
            await MaintainConversationAsync(
                ownerUserId, conversationId, contextProvider, asOf, cancellationToken, triggerRunId, compacted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                exception,
                "Tool-pair maintenance failed for conversation {ConversationId}; raw payloads were retained",
                conversationId);
        }
    }

    // omitCompactedPayloads: the caller's CompactedHistoryPayload.OmitSql choice (or a compaction just
    // adopted); then compacted-prefix payloads are omitted. Otherwise the original full load (the tests' equivalence oracle).
    internal async Task<LoadedConversation?> LoadAsync(
        Guid ownerUserId,
        Guid conversationId,
        ProviderConfig contextProvider,
        CancellationToken cancellationToken,
        Guid? triggerRunId,
        bool omitCompactedPayloads = false)
    {
        var replayPolicy = ProviderReasoningReplayPolicy.Unknown;
        if (!providerAdapters.GetDescriptor(contextProvider.Type).Supports(ProviderCapabilities.NativeContinuation)
            && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(contextProvider.Type, out var metrics))
            replayPolicy = HarnessProviderModelSupport.Validate(await metrics!.GetModelSupportAsync(contextProvider, cancellationToken)).ReplayPolicy;
        var sql = $"""
            SELECT a.system_prompt,
                   (SELECT id FROM runs
                    WHERE conversation_id = c.id AND owner_user_id = c.owner_user_id
                      AND execution_scope_id=scope.id
                      AND status = 'running'
                    ORDER BY started_at, id LIMIT 1),
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content,
                   cc.context_tokens_before, cc.context_tokens_after,
                   cc.context_maximum_tokens, cc.protected_suffix_rendered_tokens,
                   cc.context_usage_unit, gl.revision, gl.ledger::text, scope.id,
                   CASE WHEN @scope_run IS NULL THEN c.reasoning_effort ELSE (
                       SELECT provider_reasoning_effort FROM runs selected_run
                       WHERE selected_run.id=@scope_run AND selected_run.owner_user_id=c.owner_user_id
                         AND selected_run.conversation_id=c.id AND selected_run.execution_scope_id=scope.id
                   ) END, c.agent_id,
                   -- A member's delegates flag (its depth class); NULL for a conversation that is no member.
                   (SELECT task.delegates FROM team_members task
                       WHERE task.conversation_id=c.id AND task.owner_user_id=c.owner_user_id)
            FROM conversations c
            INNER JOIN execution_scopes scope
                ON scope.id={ExecutionScopes.ContextSelectionSql} AND scope.kind<>'legacy_unknown'
               AND scope.owner_user_id=c.owner_user_id AND scope.conversation_id=c.id
            INNER JOIN agents a ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            LEFT JOIN conversation_compactions cc
                ON cc.id = scope.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            LEFT JOIN LATERAL (
                SELECT revision, ledger
                FROM conversation_goal_ledger_updates
                WHERE owner_user_id=c.owner_user_id AND conversation_id=c.id
                  AND status='succeeded' AND execution_scope_id=scope.id
                  AND evidence_version=scope.evidence_epoch
                  AND (observation_cursor IS NOT NULL OR source_content_sha256=(
                      SELECT sha256(convert_to(content, 'UTF8')) FROM messages
                      WHERE id=source_message_id AND owner_user_id=c.owner_user_id
                        AND conversation_id=c.id))
                ORDER BY revision DESC LIMIT 1
            ) gl ON {GoalLedgerSettings.ActiveSql}
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT m.id, m.run_id, m.run_sequence, m.role,
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, AttachmentSql.MessageContent)},
                   m.created_at, {HarnessReasoningReplaySql.MessageContent},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, HarnessReasoningReplaySql.MessageReference)}{CompactedHistoryPayload.FlagColumn(omitCompactedPayloads)}
            FROM messages m
            {CompactedHistoryPayload.Join("m", omitCompactedPayloads ? ExecutionScopes.ContextSelectionSql : null, isMessage: true)}
            WHERE m.conversation_id = @conversation_id AND m.owner_user_id = @owner_user_id
              AND m.execution_scope_id={ExecutionScopes.ContextSelectionSql}
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at, m.id;

            SELECT id, run_id, run_sequence, provider_call_id, provider_tool_name,
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_arguments_json")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_result_content")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_pair_summary")},
                   provider_turn_id, assistant_message_id, requested_at, status,
                   raw_payload_retired_at, {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_received_tool_name")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_received_arguments_json")},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, "provider_correction_note")},
                   {HarnessReasoningReplaySql.ToolContent},
                   {CompactedHistoryPayload.Column(omitCompactedPayloads, HarnessReasoningReplaySql.ToolReference("tool_executions"))}{CompactedHistoryPayload.FlagColumn(omitCompactedPayloads)}
            FROM tool_executions
            {CompactedHistoryPayload.Join("tool_executions", omitCompactedPayloads ? ExecutionScopes.ContextSelectionSql : null, isMessage: false,
                keep: "tool_executions.status IN ('pending', 'running')")}
            WHERE EXISTS (SELECT 1 FROM runs source_run WHERE source_run.id=tool_executions.run_id
                  AND source_run.execution_scope_id={ExecutionScopes.ContextSelectionSql})
              AND {TranscriptVisibility.ToolSql("tool_executions")}
              AND conversation_id = @conversation_id
              AND owner_user_id = @owner_user_id
              AND provider_tool_name IS NOT NULL
              AND provider_turn_id IS NOT NULL
              AND (provider_arguments_json IS NOT NULL OR raw_payload_retired_at IS NOT NULL)
              AND (provider_result_content IS NOT NULL OR provider_pair_summary IS NOT NULL
                   OR status IN ('pending', 'running'))
            ORDER BY requested_at, id;
            """;

        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var codingOverlay = await CodingOverlay.LoadAsync(connection, transaction, conversationId, triggerRunId, cancellationToken);
        var mcpInstructions = await McpRunCatalog.LoadInstructionsAsync(connection, transaction, ownerUserId, conversationId,
            triggerRunId, cancellationToken);
        var multiUserChannel = await MultiUserChannel.LoadAsync(connection, transaction, ownerUserId, conversationId,
            triggerRunId, cancellationToken);
        var voiceBinding = await VoiceChannel.LoadAsync(connection, transaction, ownerUserId, conversationId, false, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)triggerRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("include_reasoning", replayPolicy != ProviderReasoningReplayPolicy.Unknown);
        GoalLedgerSettings.AddActiveParameters(command, goalLedgerSettings, ownerUserId, conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var isSubagent = !reader.IsDBNull(17);
        var delegates = isSubagent && reader.GetBoolean(17);
        var systemPrompt = CodingOverlay.EffectiveSystemPrompt(reader.GetString(0), isSubagent, codingOverlay, mcpInstructions,
            multiUserChannel, delegates, voiceBinding && !isSubagent);
        var scopeId = reader.GetGuid(14);
        var effort = reader.IsDBNull(15) ? null : reader.GetString(15);
        var agentId = reader.GetGuid(16);
        var activeRunId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        var activeCompaction = ActiveConversationCompaction.Read(reader, 2);
        GoalLedgerProjection? goalLedger = null;
        if (!reader.IsDBNull(12) && !reader.IsDBNull(13))
        {
            var revision = reader.GetInt64(12);
            goalLedger = GoalLedgerProjection.From(GoalLedgerContract.ParseStored(reader.GetString(13)), revision);
        }

        var messages = new List<LoadedMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var omitted = omitCompactedPayloads && reader.GetBoolean(8);
            messages.Add(new LoadedMessage(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetString(3), omitted ? "" : reader.GetString(4), reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), omitted ? null : HarnessReasoningReference.Read(reader, 7))
            { PayloadOmitted = omitted });
        }

        var tools = new List<LoadedTool>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var pairSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
            tools.Add(new LoadedTool(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? HarnessTranscript.SummaryDerivedArguments() : reader.GetString(5),
                reader.IsDBNull(6) ? pairSummary ?? "" : reader.GetString(6),
                pairSummary, reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.GetDateTime(10),
                reader.GetString(11),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetString(16), HarnessReasoningReference.Read(reader, 17))
            { PayloadOmitted = omitCompactedPayloads && reader.GetBoolean(18) });
        }
        if (replayPolicy != ProviderReasoningReplayPolicy.Preserve
            && (messages.Any(message => message.ReasoningContent is not null || message.ReasoningSource is not null)
                || tools.Any(tool => tool.ReasoningContent is not null || tool.ReasoningSource is not null)))
        {
            var replayHistory = HarnessReasoningReplay.Project(
            messages.Select(message => new HarnessDurableMessage(message.Id, message.RunId, message.RunSequence,
                    message.Role, message.Content, message.CreatedAt, message.ReasoningContent, message.ReasoningSource)
            { PayloadOmitted = message.PayloadOmitted }).ToArray(),
            tools.Select(tool => new HarnessDurableToolExecution(tool.Id, tool.RunId, tool.RunSequence,
                tool.ProviderCallId, tool.ToolName, tool.ArgumentsJson, tool.ResultContent, false,
                    tool.TurnGroupId, tool.AssistantMessageId, tool.CreatedAt, tool.ReceivedToolName, tool.ReasoningContent, tool.ReasoningSource)
            { PayloadOmitted = tool.PayloadOmitted }).ToArray(),
            replayPolicy);
            var retainedMessageReasoning = replayHistory.Messages.ToDictionary(message => message.Id, message => message.ReasoningContent);
            var retainedToolReasoning = replayHistory.Tools.ToDictionary(tool => tool.Id, tool => tool.ReasoningContent);
            var retainedMessageSources = replayHistory.Messages.ToDictionary(message => message.Id, message => message.ReasoningSource);
            var retainedToolSources = replayHistory.Tools.ToDictionary(tool => tool.Id, tool => tool.ReasoningSource);
            for (var index = 0; index < messages.Count; index++)
                messages[index] = messages[index] with { ReasoningContent = retainedMessageReasoning[messages[index].Id], ReasoningSource = retainedMessageSources[messages[index].Id] };
            for (var index = 0; index < tools.Count; index++)
                tools[index] = tools[index] with { ReasoningContent = retainedToolReasoning[tools[index].Id], ReasoningSource = retainedToolSources[tools[index].Id] };
        }
        if (activeCompaction is not null)
        {
            var durableMessages = DurableMessages(messages);
            var durableTools = DurableTools(tools);
            var projected = ConversationCompactionProjection.Apply(
                durableMessages, durableTools, activeCompaction);
            var messageIds = projected.Messages.Select(message => message.Id).ToHashSet();
            var toolIds = projected.Tools.Select(tool => tool.Id).ToHashSet();
            messages = messages.Where(message => messageIds.Contains(message.Id)).ToList();
            tools = tools.Where(tool => toolIds.Contains(tool.Id)
                                        || tool.Status is "pending" or "running").ToList();
        }
        // Rows are omitted only below an active compaction's cutoff, and pending/running tools never.
        if (messages.Any(message => message.PayloadOmitted) || tools.Any(tool => tool.PayloadOmitted))
            throw new InvalidOperationException("Tool-pair maintenance retained a row that was loaded without its payload.");
        await reader.DisposeAsync();
        var state = await GoalGuidanceStore.ReadAsync(connection, transaction, ownerUserId, scopeId, cancellationToken);
        var frames = GoalGuidance.Retained(state, contextProvider, effort, systemPrompt, activeCompaction?.Id);
        var window = SkillContextSession.WindowKey(activeCompaction?.Id, contextProvider, effort);
        var skills = await SkillContextSession.LoadRetainedAsync(_connectionString, ownerUserId, agentId, scopeId,
            window, cancellationToken, connection, transaction,
            providerAdapters.GetDescriptor(contextProvider.Type).Supports(ProviderCapabilities.NativeContinuation));
        var statusFrames = await RuntimeStatusFrames.LoadAsync(connection, transaction, scopeId, window, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new LoadedConversation(systemPrompt, activeCompaction, contextProvider, activeRunId, messages, tools,
            goalLedger, frames, false, skills, effort, scopeId, isSubagent, replayPolicy, statusFrames, delegates);
    }

    internal static async Task<bool> PersistSummaryAndInvalidateContinuationAsync(
        string connectionString,
        Guid ownerUserId, Guid conversationId, Guid toolId, string summary, DateTime asOf,
        ToolPairMaintenanceSnapshot expected,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH compacted AS (
                UPDATE tool_executions
                SET provider_pair_summary = @summary,
                    provider_pair_summarized_at = @as_of,
                    provider_pair_compacted_at = @as_of
                WHERE id = @id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id
                  AND status NOT IN ('pending', 'running')
                  AND provider_arguments_json IS NOT NULL
                  AND provider_result_content IS NOT NULL
                  AND provider_pair_summary IS NULL
                  AND provider_pair_summarized_at IS NULL
                  AND provider_pair_compacted_at IS NULL
                  AND provider_tool_name=@expected_name AND status=@expected_status
                  AND provider_arguments_json=@expected_arguments AND provider_result_content=@expected_result
                  AND provider_call_id=@expected_call AND run_id=@expected_run
                  AND EXISTS(SELECT 1 FROM runs r WHERE r.id=tool_executions.run_id
                      AND r.owner_user_id=@owner_user_id AND r.conversation_id=@conversation_id
                      AND r.execution_scope_id=@expected_scope)
                RETURNING run_id
            )
            UPDATE execution_scopes
            SET provider_continuation_id = NULL,
                provider_continuation_fingerprint = NULL
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND id IN (SELECT r.execution_scope_id FROM runs r
                  INNER JOIN compacted ON compacted.run_id=r.id);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("summary", summary);
        command.Parameters.AddWithValue("as_of", asOf);
        command.Parameters.AddWithValue("id", toolId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("expected_name", expected.ToolName);
        command.Parameters.AddWithValue("expected_status", expected.Status);
        command.Parameters.AddWithValue("expected_arguments", expected.ArgumentsJson);
        command.Parameters.AddWithValue("expected_result", expected.ResultContent);
        command.Parameters.AddWithValue("expected_call", expected.ProviderCallId);
        command.Parameters.AddWithValue("expected_run", expected.RunId);
        command.Parameters.AddWithValue("expected_scope", expected.ScopeId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal static async Task RetireExpiredRawPayloadsAsync(
        string connectionString,
        Guid ownerUserId,
        Guid conversationId,
        DateTime asOf,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE tool_executions
            SET provider_arguments_json = NULL,
                provider_result_content = NULL,
                provider_received_arguments_json = NULL,
                provider_correction_note = NULL,
                raw_payload_retired_at = @as_of
            WHERE owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND provider_pair_summary IS NOT NULL
              AND provider_pair_compacted_at IS NOT NULL
              AND raw_payload_retired_at IS NULL
              AND @as_of >= provider_pair_compacted_at + interval '120 days'
              -- Keep a partially consumed tool representation stable until the
              -- observer finishes it. At most one event per ledger scope is pinned.
              AND NOT EXISTS (
                  SELECT 1 FROM conversation_goal_ledger_updates gl
                  WHERE gl.owner_user_id=@owner_user_id AND gl.conversation_id=@conversation_id
                    AND gl.status='pending'
                    AND gl.observation_cursor->>'Id'=tool_executions.id::text
                    AND (gl.observation_cursor->>'Kind')::int=1
                    AND gl.execution_scope_id=(SELECT execution_scope_id FROM runs WHERE id=tool_executions.run_id)
                    AND gl.evidence_version=(SELECT evidence_epoch FROM execution_scopes
                        WHERE id=gl.execution_scope_id AND owner_user_id=@owner_user_id)
                    AND (gl.observation_cursor->>'Offset')::int
                        < (gl.observation_cursor->>'TotalCharacters')::int)
              AND NOT EXISTS (
                  SELECT 1 FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                  WHERE scope.id=(SELECT execution_scope_id FROM runs WHERE id=tool_executions.run_id)
                    AND scope.owner_user_id=@owner_user_id AND ledger.accepted_epoch=scope.evidence_epoch
                    AND ledger.observation_cursor->>'Id'=tool_executions.id::text
                    AND (ledger.observation_cursor->>'Kind')::int=1
                    AND (ledger.observation_cursor->>'Offset')::int
                        < (ledger.observation_cursor->>'TotalCharacters')::int);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("as_of", asOf);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static List<HarnessMessage> ToolCallMessages(LoadedTool tool)
        => ToolPairMessages(tool, "");

    private static List<HarnessMessage> ToolPairMessages(LoadedTool tool)
        => ToolPairMessages(
            tool,
            tool.PairSummary is null
                ? tool.ReplayResultContent
                : HarnessTranscript.SummaryResultContent(tool.PairSummary));

    private static List<HarnessMessage> ToolPairMessages(
        LoadedTool tool,
        string resultContent)
    {
        var argumentsJson = tool.PairSummary is null
            ? tool.ReplayArgumentsJson
            : HarnessTranscript.SummaryDerivedArguments();
        var replay = ToolCallReplay.Create(new HarnessToolCall(
            tool.ProviderCallId, tool.ReceivedToolName ?? tool.ToolName, argumentsJson)
        { ExecutedName = tool.ReceivedToolName is null ? null : tool.ToolName });
        return
        [
            HarnessMessage.Instruction(""),
            HarnessMessage.Assistant(null,
            [
                replay.Call
            ], tool.ReasoningContent).WithReasoningSource(tool.ReasoningSource),
            HarnessMessage.ToolResult(tool.ProviderCallId, replay.ResultContent(resultContent))
        ];
    }

    private static int SaturatingAdd(int initial, IEnumerable<int> values)
    {
        var total = (long)initial;
        foreach (var value in values)
        {
            total += value;
            if (total >= int.MaxValue) return int.MaxValue;
        }
        return (int)total;
    }

    private static int Utf8Bytes(string value) =>
        (int)Math.Min(int.MaxValue, Encoding.UTF8.GetByteCount(value));

    private static HarnessDurableMessage[] DurableMessages(IEnumerable<LoadedMessage> messages) =>
        messages.Select(message => new HarnessDurableMessage(
            message.Id, message.RunId, message.RunSequence, message.Role,
            message.Content, message.CreatedAt, message.ReasoningContent, message.ReasoningSource)
        { PayloadOmitted = message.PayloadOmitted }).ToArray();

    // Completed pairs as the model sees them: a summarized pair replays its summary.
    private static HarnessDurableToolExecution[] DurableTools(IEnumerable<LoadedTool> tools) =>
        tools.Where(tool => tool.Status is not ("pending" or "running"))
            .Select(tool => new HarnessDurableToolExecution(
                tool.Id, tool.RunId, tool.RunSequence, tool.ProviderCallId,
                tool.ToolName,
                tool.PairSummary is null
                    ? tool.ReplayArgumentsJson
                    : HarnessTranscript.SummaryDerivedArguments(),
                tool.PairSummary ?? tool.ReplayResultContent,
                tool.PairSummary is not null,
                tool.TurnGroupId,
                tool.AssistantMessageId,
                tool.CreatedAt,
                tool.ReceivedToolName, tool.ReasoningContent, tool.ReasoningSource)
            { PayloadOmitted = tool.PayloadOmitted })
            .ToArray();

    // The durable context the trigger is defined over, projected as conversation
    // compaction measures it. Unbounded here: the caller applies the request bound.
    private static List<HarnessMessage> CurrentTranscript(LoadedConversation loaded) =>
        GoalGuidance.Current(SkillContextSession.Project(RuntimeStatusFrames.Project(
                HarnessTranscript.CreateConversation(loaded.SystemPrompt, loaded.ActiveCompaction,
                    DurableMessages(loaded.Messages), DurableTools(loaded.Tools),
                    maximumContentBytes: int.MaxValue, replayPolicy: loaded.ReplayPolicy),
                loaded.StatusFrames), loaded.Skills),
            loaded.GoalFrames, loaded.GoalLedger, loaded.GoalSystemRole);

    private static IReadOnlyList<HarnessMessage> OccupancyBaseTranscript(LoadedConversation loaded)
    {
        var result = HarnessTranscript.CreateConversation(loaded.SystemPrompt, loaded.ActiveCompaction, [], []);
        // Retained status frames are not removable by tool-pair summaries; charge
        // their text in the fixed base (their anchors are weighed with history).
        result.AddRange(loaded.StatusFrames.Select(frame => HarnessMessage.User(frame.Content)));
        // A planning-only user anchor keeps the late-system form valid. It is
        // counted conservatively here, not stored or sent to the summarizer.
        if (loaded.GoalFrames.Count > 0 || loaded.GoalLedger is not null || loaded.Skills.Count > 0)
        {
            result.Add(HarnessMessage.User("Continue the current task."));
            if (loaded.GoalFrames.Count > 0)
                result.AddRange(loaded.GoalFrames.Select(frame => GoalGuidance.Message(frame)));
            else result = GoalGuidance.WithSnapshot(result, loaded.GoalLedger, loaded.GoalSystemRole);
        }
        return SkillContextSession.ReserveRebuild(result, loaded.Skills);
    }

    internal static bool ProvidesUsefulSavings(
        int rawCost,
        int summarizedCost)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rawCost);
        ArgumentOutOfRangeException.ThrowIfNegative(summarizedCost);
        return rawCost > 0 && summarizedCost * 10L <= rawCost * 9L;
    }

    private static ContextToolStatus ParseStatus(string status) => status switch
    {
        "running" or "pending" => ContextToolStatus.Running,
        "succeeded" => ContextToolStatus.Succeeded,
        "failed" => ContextToolStatus.Failed,
        "timed_out" => ContextToolStatus.TimedOut,
        "malformed_arguments" => ContextToolStatus.MalformedArguments,
        "execution_failed" => ContextToolStatus.ExecutionFailed,
        _ => throw new InvalidOperationException($"Unsupported tool status '{status}'.")
    };

    internal sealed record LoadedConversation(
        string SystemPrompt, ActiveConversationCompaction? ActiveCompaction,
        ProviderConfig Provider, Guid? ActiveRunId,
        IReadOnlyList<LoadedMessage> Messages, IReadOnlyList<LoadedTool> Tools,
        GoalLedgerProjection? GoalLedger, IReadOnlyList<GoalGuidanceFrame> GoalFrames, bool GoalSystemRole,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> Skills,
        string? ReasoningEffort, Guid ScopeId, bool IsSubagent, ProviderReasoningReplayPolicy ReplayPolicy,
        IReadOnlyList<RuntimeStatusFrame> StatusFrames, bool Delegates = false);
    internal sealed record LoadedMessage(
        Guid Id, Guid? RunId, int? RunSequence, string Role, string Content, DateTime CreatedAt,
        string? ReasoningContent = null, HarnessReasoningReference? ReasoningSource = null)
    {
        internal bool PayloadOmitted { get; init; } // CompactedHistoryPayload
    }
    // ToolName/ArgumentsJson/ResultContent are the stored executed values used for
    // optimistic persistence checks; the Replay* forms are what the model saw.
    internal sealed record LoadedTool(
        Guid Id, Guid RunId, int RunSequence, string ProviderCallId, string ToolName,
        string ArgumentsJson, string ResultContent, string? PairSummary, Guid TurnGroupId,
        Guid? AssistantMessageId, DateTime CreatedAt, string Status,
        string? ReceivedToolName = null, string? ReceivedArgumentsJson = null, string? CorrectionNote = null,
        string? ReasoningContent = null, HarnessReasoningReference? ReasoningSource = null)
    {
        internal bool PayloadOmitted { get; init; } // CompactedHistoryPayload
        internal string ReplayArgumentsJson => ReceivedArgumentsJson ?? ArgumentsJson;
        internal string ReplayResultContent => CorrectionNote is null
            ? ResultContent
            : ToolCallNormalizer.WithNote(ResultContent, CorrectionNote);
    }
}
