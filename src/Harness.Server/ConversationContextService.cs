using Npgsql;

internal sealed class ConversationContextService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters)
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

        var adapter = providerAdapters.Resolve(loaded.Provider.Type);
        var capability = (await adapter.GetMetadataAsync(loaded.Provider, cancellationToken)).Capability;
        if (capability.ContextMaximum is not int contextMaximum)
        {
            throw new ProviderContextUnavailableException(
                capability.Status == "inconsistent"
                    ? "llama.cpp context metadata was inconsistent."
                    : "llama.cpp context metadata was unavailable.");
        }

        var currentMessages = LlamaCppRequestBuilder.CreateInitialMessages(
            loaded.SystemPrompt,
            loaded.Messages);
        var currentPromptTokens = await adapter.CountPromptTokensAsync(
            loaded.Provider,
            currentMessages,
            cancellationToken);
        var promptTokens = currentPromptTokens;
        if (candidateUserMessage is not null)
        {
            var candidateMessages = LlamaCppRequestBuilder.CreateInitialMessages(
                loaded.SystemPrompt,
                loaded.Messages,
                candidateUserMessage);
            promptTokens = await adapter.CountPromptTokensAsync(
                loaded.Provider,
                candidateMessages,
                cancellationToken);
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
                   p.request_timeout_seconds, p.enabled, p.display_order, p.embedding_dimensions
            FROM conversations c
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN providers p ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT m.role, m.content
            FROM messages m
            INNER JOIN conversations c ON c.id = m.conversation_id
            WHERE m.conversation_id = @conversation_id
              AND c.owner_user_id = @owner_user_id
            ORDER BY m.created_at, m.id;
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
        var messages = new List<(string Role, string Content)>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add((reader.GetString(0), reader.GetString(1)));
        }

        return new(systemPrompt, provider, messages);
    }

    private sealed record LoadedConversation(
        string SystemPrompt,
        ProviderConfig Provider,
        IReadOnlyList<(string Role, string Content)> Messages);
}

internal sealed record ConversationContextEstimate(
    int ContextMaximum,
    int PromptTokens,
    int CurrentPromptTokens,
    int CandidateMessageTokens,
    int AvailableTokens);
