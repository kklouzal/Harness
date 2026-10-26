using Npgsql;

internal sealed class ConversationContextService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    ProviderPluginDescriptorCatalog providerPlugins,
    GoalLedgerSettings? goalLedgerSettings = null,
    RuntimeContextStatusService? runtimeContextStatusService = null)
{
    private readonly RuntimeContextStatusService roleSupport = runtimeContextStatusService ?? new();

    internal async Task<ConversationContextEstimate?> EstimateAsync(
        Guid conversationId,
        Guid ownerUserId,
        string? candidateUserMessage,
        CancellationToken cancellationToken,
        Guid? resumeRunId = null)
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
            ownerUserId, conversationId, cancellationToken);
        var capability = ProviderResultContract.Validate(
            await adapter!.GetMetadataAsync(loaded.Provider, cancellationToken)).Capability;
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

        var retainedSkills = loaded.Skills;
        var useSystem = loaded.GoalLedger is not null && await GoalGuidance.UseSystemRoleAsync(
            loaded.Provider, providerAdapters, roleSupport, cancellationToken, effectiveTools);
        var retainedGoals = GoalGuidance.Retained(loaded.GoalState, loaded.Provider,
            loaded.ReasoningEffort, loaded.SystemPrompt, loaded.Compaction?.Id);
        // Retained status frames are real context; the next run adds its own.
        var currentMessages = RuntimeStatusFrames.Project(HarnessTranscript.CreateConversation(
            loaded.SystemPrompt,
            loaded.Compaction,
            loaded.Messages,
            loaded.Tools, replayPolicy: loaded.ReplayPolicy), loaded.StatusFrames);
        currentMessages = GoalGuidance.Current(currentMessages, retainedGoals, loaded.GoalLedger, useSystem);
        currentMessages = SkillContextSession.Project(currentMessages, retainedSkills);
        await HarnessReasoningReplay.MaterializeAsync(currentMessages, loaded.ReplayPolicy,
            configuration.GetConnectionString("Postgres")!, ownerUserId, conversationId, loaded.ScopeId, cancellationToken);
        var currentPromptTokens = ProviderResultContract.ValidatePromptTokenCount(
            await adapter.CountPromptTokensAsync(
                loaded.Provider, currentMessages, HarnessToolChoice.Auto,
                effectiveTools, new(loaded.ReasoningEffort), cancellationToken));
        var promptTokens = currentPromptTokens;
        if (candidateUserMessage is not null)
        {
            var candidateMessages = RuntimeStatusFrames.Project(HarnessTranscript.CreateConversation(
                loaded.SystemPrompt,
                loaded.Compaction,
                loaded.Messages,
                loaded.Tools,
                candidateUserMessage, replayPolicy: loaded.ReplayPolicy), loaded.StatusFrames);
            candidateMessages = GoalGuidance.Current(candidateMessages, retainedGoals, loaded.GoalLedger, useSystem);
            candidateMessages = SkillContextSession.Project(candidateMessages, retainedSkills);
            await HarnessReasoningReplay.MaterializeAsync(candidateMessages, loaded.ReplayPolicy,
                configuration.GetConnectionString("Postgres")!, ownerUserId, conversationId, loaded.ScopeId, cancellationToken);
            promptTokens = ProviderResultContract.ValidatePromptTokenCount(
                await adapter.CountPromptTokensAsync(
                    loaded.Provider, candidateMessages, HarnessToolChoice.Auto,
                    effectiveTools, new(loaded.ReasoningEffort), cancellationToken));
        }

        return new(
            contextMaximum,
            promptTokens,
            currentPromptTokens,
            promptTokens - currentPromptTokens,
            Math.Max(0, contextMaximum - promptTokens));
    }

    private async Task<LoadedConversation?> LoadAsync(
        Guid conversationId,
        Guid ownerUserId,
        CancellationToken cancellationToken,
        Guid? resumeRunId)
    {
        var sql = $"""
            SELECT a.system_prompt, p.id, p.owner_user_id, p.name, p.type, p.base_url, c.selected_model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content,
                   cc.context_tokens_before, cc.context_tokens_after,
                   cc.context_maximum_tokens, cc.protected_suffix_rendered_tokens,
                   cc.context_usage_unit,
                   gl.revision, gl.ledger::text, c.agent_id, c.reasoning_effort, cc.completed_at,
                   EXISTS (SELECT 1 FROM subagent_tasks task
                       WHERE task.child_conversation_id=c.id AND task.owner_user_id=c.owner_user_id)
            FROM conversations c
            INNER JOIN execution_scopes scope
                ON scope.id=@scope_id AND scope.kind<>'legacy_unknown'
               AND scope.owner_user_id=c.owner_user_id AND scope.conversation_id=c.id
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN providers p ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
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
                   {AttachmentSql.MessageContent},
                   m.created_at, {HarnessReasoningReplaySql.MessageContent}, {HarnessReasoningReplaySql.MessageReference}
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            WHERE m.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND m.execution_scope_id=@scope_id
              AND {TranscriptVisibility.MessageSql("m")}
            ORDER BY m.created_at, m.id;

            SELECT te.id, te.run_id, te.run_sequence, te.provider_call_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.provider_result_content, te.provider_pair_summary,
                   te.provider_turn_id, te.assistant_message_id, te.requested_at, te.completed_at,
                   te.provider_received_tool_name, te.provider_received_arguments_json, te.provider_correction_note, {HarnessReasoningReplaySql.ToolContent("te")}, {HarnessReasoningReplaySql.ToolReference("te")}
            FROM tool_executions te
            INNER JOIN conversations c ON c.id = te.conversation_id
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

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        // Resolve once: separate result sets must not switch occurrences if a
        // run starts or finishes while the context estimate is being loaded.
        await using var selectScope = new NpgsqlCommand($"SELECT {ExecutionScopes.ContextSelectionSql}", connection, transaction);
        selectScope.Parameters.AddWithValue("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)resumeRunId ?? DBNull.Value);
        selectScope.Parameters.AddWithValue("owner_user_id", ownerUserId);
        selectScope.Parameters.AddWithValue("conversation_id", conversationId);
        if (await selectScope.ExecuteScalarAsync(cancellationToken) is not Guid scopeId)
            return null;
        var codingOverlay = await CodingOverlay.LoadAsync(connection, transaction, conversationId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("scope_id", scopeId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        // The provider snapshot is in the first result set; model support is
        // resolved from it before projecting/admitting the remaining history.
        command.Parameters.AddWithValue("include_reasoning", true);
        GoalLedgerSettings.AddActiveParameters(command, goalLedgerSettings, ownerUserId, conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var isSubagent = reader.GetBoolean(27);
        var systemPrompt = CodingOverlay.EffectiveSystemPrompt(reader.GetString(0), isSubagent, codingOverlay);
        var provider = ProviderConfig.Read(reader, 1);
        var compaction = ActiveConversationCompaction.Read(reader, 12);
        GoalLedgerProjection? goalLedger = null;
        if (!reader.IsDBNull(22) && !reader.IsDBNull(23))
        {
            var revision = reader.GetInt64(22);
            goalLedger = GoalLedgerProjection.From(GoalLedgerContract.ParseStored(reader.GetString(23)), revision);
        }
        var agentId = reader.GetGuid(24);
        var reasoningEffort = reader.IsDBNull(25) ? null : reader.GetString(25);
        var compactedAt = reader.IsDBNull(26) ? (DateTime?)null : reader.GetDateTime(26);
        var messages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(HarnessDurableMessage.Read(reader));
        }

        var tools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tools.Add(HarnessDurableToolExecution.Read(reader, compactedAt));
        }

        await reader.DisposeAsync();
        var goals = await GoalGuidanceStore.ReadAsync(connection, transaction, ownerUserId, scopeId, cancellationToken);
        var window = SkillContextSession.WindowKey(compaction?.Id, provider, reasoningEffort);
        var skills = await SkillContextSession.LoadRetainedAsync(configuration.GetConnectionString("Postgres")!,
            ownerUserId, agentId, scopeId, window,
            cancellationToken, connection, transaction,
            providerAdapters.GetDescriptor(provider.Type).Supports(ProviderCapabilities.NativeContinuation));
        var statusFrames = await RuntimeStatusFrames.LoadAsync(connection, transaction, scopeId, window, cancellationToken);
        var replayPolicy = ProviderReasoningReplayPolicy.Unknown;
        if (!providerAdapters.GetDescriptor(provider.Type).Supports(ProviderCapabilities.NativeContinuation)
            && providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(provider.Type, out var metrics))
            replayPolicy = HarnessProviderModelSupport.Validate(await metrics!.GetModelSupportAsync(provider, cancellationToken)).ReplayPolicy;
        var replayHistory = HarnessReasoningReplay.Project(messages, tools, replayPolicy);
        var projected = ConversationCompactionProjection.Apply(replayHistory.Messages, replayHistory.Tools, compaction);
        await transaction.CommitAsync(cancellationToken);
        return new(systemPrompt, provider, compaction, projected.Messages, projected.Tools,
            goalLedger, scopeId, agentId, reasoningEffort, isSubagent, goals, skills, replayPolicy, statusFrames);
    }

    private sealed record LoadedConversation(
        string SystemPrompt,
        ProviderConfig Provider,
        ActiveConversationCompaction? Compaction,
        IReadOnlyList<HarnessDurableMessage> Messages,
        IReadOnlyList<HarnessDurableToolExecution> Tools,
        GoalLedgerProjection? GoalLedger, Guid ScopeId, Guid AgentId, string? ReasoningEffort, bool IsSubagent,
        GoalGuidanceState? GoalState, IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> Skills,
        ProviderReasoningReplayPolicy ReplayPolicy, IReadOnlyList<RuntimeStatusFrame> StatusFrames);
}

internal sealed record ConversationContextEstimate(
    int ContextMaximum,
    int PromptTokens,
    int CurrentPromptTokens,
    int CandidateMessageTokens,
    int AvailableTokens);
