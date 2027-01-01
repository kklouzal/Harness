using Npgsql;

internal sealed class ConversationContextService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    ProviderPluginDescriptorCatalog providerPlugins,
    PromptTokenBounds? promptBounds = null)
{
    internal async Task<ConversationContextEstimate?> EstimateAsync(
        Guid conversationId,
        Guid ownerUserId,
        string? candidateUserMessage,
        CancellationToken cancellationToken,
        Guid? resumeRunId = null)
    {
        // An open conversation asks after every tool result. While its run works, the prompt of that run's latest request is what
        // the conversation holds, and asking the provider (or loading the conversation) would hold up the run.
        if (promptBounds is not null && await WorkingRunAsync(conversationId, ownerUserId, resumeRunId, cancellationToken) is { } working
            && promptBounds.LatestOf(working) is { } sent)
        {
            var draft = candidateUserMessage is null ? 0 : PromptTokenBounds.EstimateMessage(candidateUserMessage);
            return new(sent.ContextMaximum, sent.Tokens + draft, sent.Tokens, draft, Math.Max(0, sent.ContextMaximum - sent.Tokens - draft),
                sent.Estimated || candidateUserMessage is not null);
        }

        var prepared = await PrepareAsync(conversationId, ownerUserId, cancellationToken, resumeRunId);
        if (prepared is null)
        {
            return null;
        }

        var current = await ProjectAsync(prepared, null, ownerUserId, conversationId, cancellationToken);
        var identity = PromptTokenBounds.Identity.From(prepared.Loaded.ScopeId, prepared.Loaded.Provider,
            prepared.Loaded.ReasoningEffort, prepared.Loaded.ReplayPolicy);
        if (promptBounds?.Counted(identity, prepared.Tools, current) is not { } currentPromptTokens)
        {
            currentPromptTokens = await CountAsync(prepared, current, cancellationToken);
            promptBounds?.Record(identity, prepared.Tools, current, currentPromptTokens, beside: true);
        }
        var promptTokens = candidateUserMessage is null
            ? currentPromptTokens
            : await CountAsync(prepared,
                await ProjectAsync(prepared, candidateUserMessage, ownerUserId, conversationId, cancellationToken),
                cancellationToken);
        return new(
            prepared.ContextMaximum,
            promptTokens,
            currentPromptTokens,
            promptTokens - currentPromptTokens,
            Math.Max(0, prepared.ContextMaximum - promptTokens));
    }

    private async Task<Guid?> WorkingRunAsync(Guid conversationId, Guid ownerUserId, Guid? resumeRunId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id FROM runs WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND status='running'
                AND (@resume_run IS NULL OR id=@resume_run) LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("resume_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)resumeRunId ?? DBNull.Value);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>
    /// The provider request the next turn would send if <paramref name="userMessage"/> were its
    /// input: the same projection the context estimate measures (effective system prompt, visible
    /// transcript after compaction projection, retained status, instruction and coding frames, skill
    /// guidance), the conversation's effective tool catalogue, and its exact prompt size.
    /// Null when the conversation is not the owner's.
    /// </summary>
    internal async Task<ConversationNextTurnRequest?> PrepareNextTurnAsync(
        Guid conversationId,
        Guid ownerUserId,
        string userMessage,
        CancellationToken cancellationToken)
    {
        var prepared = await PrepareAsync(conversationId, ownerUserId, cancellationToken, null);
        if (prepared is null) return null;
        var messages = await ProjectAsync(prepared, userMessage, ownerUserId, conversationId, cancellationToken);
        return new(prepared.Loaded.Provider, messages, prepared.Tools, prepared.Loaded.ReasoningEffort,
            prepared.ContextMaximum, await CountAsync(prepared, messages, cancellationToken));
    }

    private async Task<PreparedContext?> PrepareAsync(
        Guid conversationId,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        Guid? resumeRunId)
    {
        var loaded = await LoadAsync(conversationId, ownerUserId, cancellationToken, resumeRunId);
        if (loaded is null)
        {
            return null;
        }

        if (!providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                loaded.Provider.Type, out var adapter))
        {
            throw new ProviderContextUnavailableException(
                "The selected provider does not expose exact prompt counting.");
        }
        var effectiveTools = await ConversationToolCatalog.ResolveAsync(loaded.IsSubagent, configuration.GetConnectionString("Postgres")!,
            ownerUserId, conversationId, cancellationToken, resumeRunId, loaded.Delegates);
        var capability = ProviderResultContract.Validate(
            // The exact count that follows is the compatibility check, so no probe of its own.
            await adapter!.GetOrchestrationMetadataAsync(loaded.Provider, cancellationToken)).Capability;
        if (capability.ContextMaximum is not int contextMaximum)
        {
            var providerLabel = providerPlugins.TryGet(loaded.Provider.Type, out var descriptor)
                ? descriptor.DisplayName
                : "Provider";
            throw new ProviderContextUnavailableException(
                capability.State == ProviderContextState.Inconsistent
                    ? $"{providerLabel} context metadata was inconsistent."
                    : $"{providerLabel} context metadata was unavailable.");
        }

        return new(loaded, adapter, effectiveTools, contextMaximum);
    }

    // Retained status frames are real context; the next run adds its own.
    private async Task<IReadOnlyList<HarnessMessage>> ProjectAsync(PreparedContext prepared, string? candidateUserMessage,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var loaded = prepared.Loaded;
        var messages = RuntimeStatusFrames.Project(HarnessTranscript.CreateConversation(
            loaded.SystemPrompt,
            loaded.Compaction,
            loaded.Messages,
            loaded.Tools,
            candidateUserMessage, replayPolicy: loaded.ReplayPolicy), loaded.StatusFrames);
        messages = SkillContextSession.Project(messages, loaded.Skills);
        await HarnessReasoningReplay.MaterializeAsync(messages, loaded.ReplayPolicy,
            configuration.GetConnectionString("Postgres")!, ownerUserId, conversationId, loaded.ScopeId, cancellationToken);
        return messages;
    }

    private static async Task<int> CountAsync(PreparedContext prepared, IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) =>
        ProviderResultContract.ValidatePromptTokenCount(
            await prepared.Metrics.CountPromptTokensAsync(
                prepared.Loaded.Provider, messages, HarnessToolChoice.Auto,
                prepared.Tools, new(prepared.Loaded.ReasoningEffort), cancellationToken));

    private sealed record PreparedContext(
        LoadedConversation Loaded,
        IProviderPromptMetricsCapability Metrics,
        IReadOnlyList<HarnessToolDefinition> Tools,
        int ContextMaximum);

    // Compacted-prefix payloads are omitted when CompactedHistoryPayload.OmitSql says so for the
    // scope (read with the scope, no extra round trip); otherwise the statement is the original full load.
    // omitCompactedPayloads=false forces the full load (the tests' equivalence oracle), true the
    // omitting form (which omits nothing without an active compaction).
    internal async Task<LoadedConversation?> LoadAsync(
        Guid conversationId,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        Guid? resumeRunId,
        bool? omitCompactedPayloads = null)
    {
        // The read has ended its snapshot and returned its pooled connection before the model-support lookup, which can be
        // a remote provider request.
        if (await ReadStoredAsync(conversationId, ownerUserId, cancellationToken, resumeRunId, omitCompactedPayloads) is not { } stored)
            return null;
        var replayPolicy = ProviderReasoningReplayPolicy.Unknown;
        if (!providerAdapters.GetDescriptor(stored.Provider.Type).Supports(ProviderCapabilities.NativeContinuation)
            && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(stored.Provider.Type, out var metrics))
            replayPolicy = HarnessProviderModelSupport.Validate(await metrics!.GetModelSupportAsync(stored.Provider, cancellationToken)).ReplayPolicy;
        var replayHistory = HarnessReasoningReplay.Project(stored.Messages, stored.Tools, replayPolicy);
        var projected = ConversationCompactionProjection.Apply(replayHistory.Messages, replayHistory.Tools, stored.Compaction);
        return stored with { Messages = projected.Messages, Tools = projected.Tools, ReplayPolicy = replayPolicy };
    }

    // Every durable input in one snapshot: the history as stored, with no replay policy or compaction applied yet.
    private async Task<LoadedConversation?> ReadStoredAsync(
        Guid conversationId,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        Guid? resumeRunId,
        bool? omitCompactedPayloads)
    {
        string Sql(bool payloadOmit)
        {
            var payloadScope = payloadOmit ? "@scope_id" : null;
            return $"""
            SELECT a.system_prompt, p.id, p.owner_user_id, p.name, p.type, p.base_url, c.selected_model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content,
                   cc.context_tokens_before, cc.context_tokens_after,
                   cc.context_maximum_tokens, cc.protected_suffix_rendered_tokens,
                   cc.context_usage_unit, cc.completed_at,
                   c.agent_id, c.reasoning_effort,
                   -- A member's delegates flag (its depth class); NULL for a conversation that is no member.
                   (SELECT task.delegates FROM team_members task
                       WHERE task.conversation_id=c.id AND task.owner_user_id=c.owner_user_id)
            FROM conversations c
            INNER JOIN execution_scopes scope
                ON scope.id=@scope_id AND scope.kind<>'legacy_unknown'
               AND scope.owner_user_id=c.owner_user_id AND scope.conversation_id=c.id
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN providers p ON p.id = c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            LEFT JOIN conversation_compactions cc
                ON cc.id = scope.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT m.id, m.run_id, m.run_sequence, m.role,
                   {CompactedHistoryPayload.Column(payloadOmit, AttachmentSql.MessageContent)},
                   m.created_at, {HarnessReasoningReplaySql.MessageContent},
                   {CompactedHistoryPayload.Column(payloadOmit, HarnessReasoningReplaySql.MessageReference)},
                   {CompactedHistoryPayload.Column(payloadOmit, DeliveredInput.VisiblePartsSql)}{CompactedHistoryPayload.FlagColumn(payloadOmit)}
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            {CompactedHistoryPayload.Join("m", payloadScope, isMessage: true)}
            WHERE m.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND m.execution_scope_id=@scope_id
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at, m.id;

            SELECT te.id, te.run_id, te.run_sequence, te.provider_call_id,
                   te.provider_tool_name, {CompactedHistoryPayload.Column(payloadOmit, "te.provider_arguments_json")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_result_content")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_pair_summary")},
                   te.provider_turn_id, te.assistant_message_id, te.requested_at, te.completed_at,
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_received_tool_name")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_received_arguments_json")},
                   {CompactedHistoryPayload.Column(payloadOmit, "te.provider_correction_note")}, {HarnessReasoningReplaySql.ToolContent},
                   {CompactedHistoryPayload.Column(payloadOmit, HarnessReasoningReplaySql.ToolReference("te"))}{CompactedHistoryPayload.FlagColumn(payloadOmit)}
            FROM tool_executions te
            INNER JOIN conversations c ON c.id = te.conversation_id
            {CompactedHistoryPayload.Join("te", payloadScope, isMessage: false)}
            WHERE te.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND EXISTS (SELECT 1 FROM runs source_run WHERE source_run.id=te.run_id
                  AND source_run.execution_scope_id=@scope_id)
              AND {TranscriptVisibility.ToolSql("te")}
              AND te.status NOT IN ('pending', 'running')
              AND te.provider_tool_name IS NOT NULL
              AND (te.provider_arguments_json IS NOT NULL OR te.raw_payload_retired_at IS NOT NULL)
              AND (te.provider_result_content IS NOT NULL OR te.provider_pair_summary IS NOT NULL)
              AND te.provider_turn_id IS NOT NULL
            ORDER BY te.requested_at, te.id;
            """;
        }

        await using var ownerDb = await OwnerDb.BeginAsync(configuration.GetConnectionString("Postgres")!, ownerUserId, cancellationToken, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Resolve once: separate result sets must not switch occurrences if a
        // run starts or finishes while the context estimate is being loaded.
        Guid scopeId;
        bool omitForScope;
        await using (var selectScope = new NpgsqlCommand($"""
            SELECT selected.id, {CompactedHistoryPayload.OmitSql("selected.id")}
            FROM (SELECT {ExecutionScopes.ContextSelectionSql} AS id OFFSET 0) selected
            """, connection, transaction))
        {
            selectScope.Parameters.AddWithValue("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)resumeRunId ?? DBNull.Value);
            selectScope.Parameters.AddWithValue("owner_user_id", ownerUserId);
            selectScope.Parameters.AddWithValue("conversation_id", conversationId);
            await using var scopeReader = await selectScope.ExecuteReaderAsync(cancellationToken);
            if (!await scopeReader.ReadAsync(cancellationToken) || scopeReader.IsDBNull(0)) return null;
            scopeId = scopeReader.GetGuid(0);
            omitForScope = scopeReader.GetBoolean(1);
        }
        var payloadOmit = omitCompactedPayloads ?? omitForScope;
        var codingOverlay = await CodingOverlay.LoadAsync(connection, transaction, conversationId, resumeRunId, cancellationToken);
        var mcpInstructions = await McpRunCatalog.LoadInstructionsAsync(connection, transaction, ownerUserId, conversationId,
            resumeRunId, cancellationToken);
        var multiUserChannel = await MultiUserChannel.LoadAsync(connection, transaction, ownerUserId, conversationId,
            resumeRunId, cancellationToken);
        var voiceBinding = await VoiceChannel.LoadAsync(connection, transaction, ownerUserId, conversationId, false, cancellationToken);
        var subagents = await SubagentNumber.LoadAsync(connection, transaction, ownerUserId, conversationId, resumeRunId, cancellationToken);
        var chatLedger = await TaskLedgerStore.InChatAsync(connection, transaction, ownerUserId, conversationId, resumeRunId, codingOverlay, cancellationToken);
        await using var command = new NpgsqlCommand(Sql(payloadOmit), connection, transaction);
        command.Parameters.AddWithValue("scope_id", scopeId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        // The provider snapshot is in the first result set; model support is
        // resolved from it before projecting/admitting the remaining history.
        command.Parameters.AddWithValue("include_reasoning", true);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var isSubagent = !reader.IsDBNull(25);
        var delegates = isSubagent && reader.GetBoolean(25);
        var systemPrompt = CodingOverlay.EffectiveSystemPrompt(reader.GetString(0), isSubagent, codingOverlay, mcpInstructions,
            multiUserChannel, delegates, voiceBinding && !isSubagent, subagents?.InPrompt ?? SubagentNumber.Automatic, chatLedger);
        var provider = ProviderConfig.Read(reader, 1);
        var compaction = ActiveConversationCompaction.Read(reader, 12);
        var agentId = reader.GetGuid(23);
        var reasoningEffort = reader.IsDBNull(24) ? null : reader.GetString(24);
        var messages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(HarnessDurableMessage.Read(reader, payloadOmit ? 9 : null));
        }

        var tools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tools.Add(HarnessDurableToolExecution.Read(reader, compaction?.CompletedAt, payloadOmit ? 17 : null));
        }

        await reader.DisposeAsync();
        var window = SkillContextSession.WindowKey(compaction?.Id, provider, reasoningEffort);
        var skills = await SkillContextSession.LoadRetainedAsync(configuration.GetConnectionString("Postgres")!,
            ownerUserId, agentId, scopeId, window,
            cancellationToken, connection, transaction,
            providerAdapters.GetDescriptor(provider.Type).Supports(ProviderCapabilities.NativeContinuation));
        var statusFrames = await RuntimeStatusFrames.LoadAsync(connection, transaction, scopeId, window, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(systemPrompt, provider, compaction, messages, tools, scopeId, agentId, reasoningEffort, isSubagent, skills,
            ProviderReasoningReplayPolicy.Unknown, statusFrames, delegates);
    }

    internal sealed record LoadedConversation(
        string SystemPrompt,
        ProviderConfig Provider,
        ActiveConversationCompaction? Compaction,
        IReadOnlyList<HarnessDurableMessage> Messages,
        IReadOnlyList<HarnessDurableToolExecution> Tools,
        Guid ScopeId, Guid AgentId, string? ReasoningEffort, bool IsSubagent,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> Skills,
        ProviderReasoningReplayPolicy ReplayPolicy, IReadOnlyList<RuntimeStatusFrame> StatusFrames,
        // A member that may delegate (its catalogue and system block); false for any other conversation.
        bool Delegates = false);
}

internal sealed record ConversationNextTurnRequest(
    ProviderConfig Provider,
    IReadOnlyList<HarnessMessage> Messages,
    IReadOnlyList<HarnessToolDefinition> Tools,
    string? ReasoningEffort,
    int ContextMaximum,
    int PromptTokens);

internal sealed record ConversationContextEstimate(
    int ContextMaximum,
    int PromptTokens,
    int CurrentPromptTokens,
    int CandidateMessageTokens,
    int AvailableTokens,
    // While a run works: from its last count and the bytes added since, not from a count of this prompt.
    bool Estimated = false);
