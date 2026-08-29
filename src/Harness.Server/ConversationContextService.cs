using Npgsql;

internal sealed class ConversationContextService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    ProviderPluginDescriptorCatalog providerPlugins)
{
    internal async Task<ConversationContextEstimate?> EstimateAsync(
        Guid conversationId,
        Guid ownerUserId,
        string? candidateUserMessage,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(conversationId, ownerUserId, cancellationToken);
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

        var currentMessages = HarnessTranscript.CreateConversation(
            loaded.SystemPrompt,
            loaded.ArchiveSummary,
            loaded.RecentSummary,
            loaded.Messages,
            loaded.Tools);
        var currentPromptTokens = ProviderResultContract.ValidatePromptTokenCount(
            await adapter.CountPromptTokensAsync(
                loaded.Provider, currentMessages, cancellationToken));
        var promptTokens = currentPromptTokens;
        if (candidateUserMessage is not null)
        {
            var candidateMessages = HarnessTranscript.CreateConversation(
                loaded.SystemPrompt,
                loaded.ArchiveSummary,
                loaded.RecentSummary,
                loaded.Messages,
                loaded.Tools,
                candidateUserMessage);
            promptTokens = ProviderResultContract.ValidatePromptTokenCount(
                await adapter.CountPromptTokensAsync(
                    loaded.Provider, candidateMessages, cancellationToken));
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
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.system_prompt, p.id, p.owner_user_id, p.name, p.type, p.base_url, c.selected_model,
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions,
                   p.configuration::text,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content, cc.recent_content
            FROM conversations c
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN providers p ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
            LEFT JOIN conversation_compactions cc
                ON cc.id = c.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT m.id, m.run_id, m.run_sequence, m.role, m.content, m.created_at
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            WHERE m.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
            ORDER BY m.created_at, m.id;

            SELECT te.id, te.run_id, te.run_sequence, te.provider_call_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.provider_result_content, te.provider_pair_summary,
                   te.provider_turn_id, te.assistant_message_id, te.requested_at
            FROM tool_executions te
            INNER JOIN conversations c ON c.id = te.conversation_id
            WHERE te.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND te.status NOT IN ('pending', 'running')
              AND te.provider_tool_name IS NOT NULL
              AND (te.provider_arguments_json IS NOT NULL OR te.raw_payload_retired_at IS NOT NULL)
              AND (te.provider_result_content IS NOT NULL OR te.provider_pair_summary IS NOT NULL)
              AND te.provider_turn_id IS NOT NULL
            ORDER BY te.requested_at, te.id;
            """;

        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var systemPrompt = reader.GetString(0);
        var provider = ProviderConfig.Read(reader, 1);
        var compaction = reader.IsDBNull(12) ? null : new ActiveConversationCompaction(
            reader.GetGuid(12), reader.GetString(13), reader.GetGuid(14),
            reader.GetString(15), reader.GetString(16));
        var messages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new HarnessDurableMessage(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDateTime(5)));
        }

        var tools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var pairSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
            tools.Add(new HarnessDurableToolExecution(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                pairSummary is not null
                    ? HarnessTranscript.SummaryDerivedArguments()
                    : reader.GetString(5),
                pairSummary ?? reader.GetString(6),
                pairSummary is not null,
                reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.GetDateTime(10)));
        }

        var projected = ConversationCompactionProjection.Apply(messages, tools, compaction);
        return new(
            systemPrompt, provider, compaction?.ArchiveContent, compaction?.RecentContent,
            projected.Messages, projected.Tools);
    }

    private sealed record LoadedConversation(
        string SystemPrompt,
        ProviderConfig Provider,
        string? ArchiveSummary,
        string? RecentSummary,
        IReadOnlyList<HarnessDurableMessage> Messages,
        IReadOnlyList<HarnessDurableToolExecution> Tools);
}

internal sealed record ConversationContextEstimate(
    int ContextMaximum,
    int PromptTokens,
    int CurrentPromptTokens,
    int CandidateMessageTokens,
    int AvailableTokens);
