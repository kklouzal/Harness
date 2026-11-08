using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// A provider's Use for setting, on provider types that serve both conversations and embeddings (llama.cpp, vLLM):
/// a llama.cpp server started with <c>--embeddings</c> serves only vectors, and nothing it reports says so.
/// </summary>
internal enum ProviderUseFor
{
    Conversations,
    Embeddings,
    Both
}

/// <summary>
/// The Use for setting is stored in the provider's configuration (<see cref="ConfigurationKey"/>) and narrows its type's
/// purposes: Conversations is the chat family (<see cref="ConversationPurposes"/>), Embeddings the embedding one. A
/// configuration without the key, which only a row from before the setting or a type without it has, imposes nothing.
/// It never changes what a provider generates, so it is left out of every identity hash (<see cref="WithoutUseFor"/>).
/// </summary>
internal static class ProviderUsage
{
    internal const string ConfigurationKey = "useFor";
    private const string ConversationsValue = "conversations";
    private const string EmbeddingsValue = "embeddings";
    private const string BothValue = "both";

    /// <summary>Chat and the background work that runs on a chat model.</summary>
    internal static readonly IReadOnlyList<ProviderPurpose> ConversationPurposes =
    [
        ProviderPurpose.Chat, ProviderPurpose.Compaction, ProviderPurpose.MemoryCurator,
        ProviderPurpose.GoalLedger, ProviderPurpose.SkillLearning
    ];

    internal static readonly ProviderConfigurationFieldDescriptor Field = new(
        ConfigurationKey, "Use for", ProviderConfigurationFieldType.Choice,
        HelpText: "Conversations: chat and its background work (compaction, memory curation, goals, skill learning). Embeddings: memory search vectors only, for a server started with --embeddings.",
        Projection: ProviderConfigurationProjection.UseFor,
        Options:
        [
            new(ConversationsValue, "Conversations"),
            new(EmbeddingsValue, "Embeddings"),
            new(BothValue, "Both")
        ]);

    /// <summary>The installed types that offer the setting (ProviderUsageTests checks this against the catalog).</summary>
    internal static readonly string[] SettingTypes = [ProviderTypes.LlamaCpp, ProviderTypes.Vllm];

    /// <summary>
    /// The migration job's backfill of a row without the setting, once: a provider that has embedding dimensions or is the
    /// embedding default starts as Embeddings, or as Both while anything selects it for conversation work (a default of
    /// that family, a personal Chat preference, a conversation, which channel bindings and cron jobs run through, a project,
    /// or queued and running work); any other starts as Conversations. A row that has the key is never touched.
    /// </summary>
    internal const string BackfillSql = """
        UPDATE providers p
        SET configuration = p.configuration || jsonb_build_object('useFor', CASE
            WHEN NOT (p.embedding_dimensions IS NOT NULL
                OR EXISTS (SELECT 1 FROM provider_defaults d WHERE d.default_embedding_provider_id = p.id))
                THEN 'conversations'
            WHEN EXISTS (SELECT 1 FROM provider_defaults d WHERE p.id IN (d.default_chat_provider_id,
                    d.default_compaction_provider_id, d.default_memory_curator_provider_id,
                    d.default_goal_ledger_provider_id, d.default_skill_learning_provider_id))
                OR EXISTS (SELECT 1 FROM conversations c WHERE c.provider_id = p.id)
                OR EXISTS (SELECT 1 FROM projects project WHERE project.default_provider_id = p.id)
                OR EXISTS (SELECT 1 FROM runs r WHERE r.provider_id = p.id AND r.status IN ('queued', 'running'))
                OR EXISTS (SELECT 1 FROM conversation_compactions cc WHERE cc.provider_id = p.id AND cc.status = 'pending')
                OR EXISTS (SELECT 1 FROM conversation_goal_ledger_updates gl WHERE gl.status = 'pending'
                    AND (gl.provider_id = p.id OR EXISTS (SELECT 1 FROM jsonb_array_elements(gl.summary_requests) summary
                        WHERE summary->>'state' = 'running' AND summary->>'providerId' = p.id::text)))
                OR EXISTS (SELECT 1 FROM skill_learning_calls call WHERE call.provider_id = p.id AND call.status = 'started')
                OR EXISTS (SELECT 1 FROM side_question_calls side WHERE side.provider_id = p.id AND side.status = 'started')
                THEN 'both'
            ELSE 'embeddings' END)
        WHERE p.type = ANY(@types) AND NOT p.configuration ? 'useFor';
        """;

    /// <summary>
    /// <see cref="Allows"/> for Chat as SQL, for a worker that selects conversation work in bulk on a provider whose type
    /// already chats (a conversation's): such work is held while the provider is not for conversations, as it is while
    /// the provider is disabled, instead of being queued to fail.
    /// </summary>
    internal static string ServesConversationsSql(string provider) =>
        $"{provider}.configuration->>'{ConfigurationKey}' IS DISTINCT FROM '{EmbeddingsValue}'";

    internal static bool Allows(ProviderUseFor useFor, ProviderPurpose purpose) => useFor switch
    {
        ProviderUseFor.Both => true,
        ProviderUseFor.Conversations => purpose != ProviderPurpose.Embedding,
        ProviderUseFor.Embeddings => !ConversationPurposes.Contains(purpose),
        _ => throw new ArgumentOutOfRangeException(nameof(useFor))
    };

    internal static string Value(ProviderUseFor useFor) => useFor switch
    {
        ProviderUseFor.Conversations => ConversationsValue,
        ProviderUseFor.Embeddings => EmbeddingsValue,
        ProviderUseFor.Both => BothValue,
        _ => throw new ArgumentOutOfRangeException(nameof(useFor))
    };

    internal static bool TryParse(string? value, out ProviderUseFor useFor)
    {
        switch (value)
        {
            case ConversationsValue: useFor = ProviderUseFor.Conversations; return true;
            case EmbeddingsValue: useFor = ProviderUseFor.Embeddings; return true;
            case BothValue: useFor = ProviderUseFor.Both; return true;
            default: useFor = default; return false;
        }
    }

    /// <summary>A new configuration that does not choose: the backfill's rule for a provider nothing references yet.</summary>
    internal static ProviderUseFor DefaultFor(int? embeddingDimensions) =>
        embeddingDimensions is null ? ProviderUseFor.Conversations : ProviderUseFor.Embeddings;

    /// <summary>The stored value (<c>configuration-&gt;&gt;'useFor'</c>); absent imposes nothing.</summary>
    internal static ProviderUseFor FromStored(string? value) =>
        value is null ? ProviderUseFor.Both
        : TryParse(value, out var useFor) ? useFor
        : throw new InvalidOperationException("Stored provider Use for setting is invalid.");

    internal static ProviderUseFor Read(string configurationJson)
    {
        if (!configurationJson.Contains(ConfigurationKey, StringComparison.Ordinal)) return ProviderUseFor.Both;
        using var document = JsonDocument.Parse(configurationJson);
        return document.RootElement.TryGetProperty(ConfigurationKey, out var value)
            ? FromStored(value.ValueKind == JsonValueKind.String ? value.GetString()
                : throw new InvalidOperationException("Stored provider Use for setting is invalid."))
            : ProviderUseFor.Both;
    }

    /// <summary>The API's <c>useFor</c>: the effective setting, or null for a type without one.</summary>
    internal static string? ApiValue(ProviderPluginDescriptor? descriptor, string configurationJson) =>
        descriptor?.OffersUseFor == true ? Value(Read(configurationJson)) : null;

    /// <summary>
    /// A stored configuration as the API returns it: a row from before the setting reports the <see cref="ProviderUseFor.Both"/>
    /// it behaves as, so a form saved back unchanged keeps it.
    /// </summary>
    internal static JsonElement ApiConfiguration(ProviderPluginDescriptor? descriptor, string configurationJson)
    {
        var configuration = ProviderConfiguration.Parse(configurationJson);
        if (descriptor?.OffersUseFor != true || configuration.TryGetProperty(ConfigurationKey, out _)) return configuration;
        var filled = JsonNode.Parse(configurationJson)!.AsObject();
        filled[ConfigurationKey] = BothValue;
        return JsonSerializer.SerializeToElement(filled);
    }

    /// <summary>
    /// The configuration text without the top-level Use for property and its separator, byte for byte otherwise, so it
    /// equals PostgreSQL's <c>(configuration - 'useFor')::text</c> for stored text and is unchanged when the key is absent.
    /// </summary>
    internal static string WithoutUseFor(string configurationJson)
    {
        if (!configurationJson.Contains(ConfigurationKey, StringComparison.Ordinal)) return configurationJson;
        var bytes = Encoding.UTF8.GetBytes(configurationJson);
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Provider configuration must be a JSON object.");
        var properties = new List<(long Start, long End)>();
        var index = -1;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var start = reader.TokenStartIndex;
            if (reader.ValueTextEquals(ConfigurationKey)) index = properties.Count;
            reader.Read();
            reader.Skip();
            properties.Add((start, reader.BytesConsumed));
        }
        if (index < 0) return configurationJson;
        // Up to the next property, taking the separator after it; the last property takes the one before it instead.
        var (from, to) = index < properties.Count - 1 ? (properties[index].Start, properties[index + 1].Start)
            : index > 0 ? (properties[index - 1].End, properties[index].End)
            : properties[index];
        return Encoding.UTF8.GetString(bytes, 0, (int)from) + Encoding.UTF8.GetString(bytes, (int)to, bytes.Length - (int)to);
    }
}
