using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// What a provider may be used for, on provider types that serve several purposes (llama.cpp, vLLM, TensorFold): any
/// combination of the three, at least one. Nothing a server reports reliably says what its models are for, so a person chooses.
/// </summary>
[Flags]
internal enum ProviderUseFor
{
    None = 0,
    Conversations = 1 << 0,
    Embeddings = 1 << 1,
    Reranking = 1 << 2
}

/// <summary>
/// The Use for setting is stored in the provider's configuration (<see cref="ConfigurationKey"/>) as an array of its
/// values and narrows its type's purposes: Conversations is the chat family (<see cref="ConversationPurposes"/>),
/// Embeddings and Reranking are the purpose of their name. A configuration without the key, which only a row from before
/// the setting has, is <see cref="Unset"/>; a type without the setting is not narrowed at all
/// (<see cref="ProviderPluginDescriptor.Supports(ProviderPurpose, ProviderUseFor)"/>).
///
/// One server can serve several models under one address, so Embeddings and Reranking may each name their own
/// (<see cref="ModelKey"/>); without one they use the provider's main model. <see cref="ProviderConfig.For"/> is the one
/// place that resolves it, and <see cref="ModelSql"/> its SQL.
///
/// None of these settings changes what the provider generates in a conversation, so they are left out of every identity
/// hash (<see cref="WithoutRouting"/>).
/// </summary>
internal static class ProviderUsage
{
    internal const string ConfigurationKey = "useFor";
    /// <summary>The refusal a person gets on choosing, for a conversation, a provider that takes none.</summary>
    internal const string NotForConversations =
        "This provider is not used for conversations (its type, or its Use for setting in Settings → Providers). Choose another provider.";
    private const string ConversationsValue = "conversations";
    private const string EmbeddingsValue = "embeddings";
    private const string RerankingValue = "reranking";
    // The single word an API client from before the setting took several values still sends for the first two.
    private const string FormerBothValue = "both";

    /// <summary>What a configuration without the setting is used for: what its type did before the setting existed.</summary>
    internal const ProviderUseFor Unset = ProviderUseFor.Conversations | ProviderUseFor.Embeddings;

    private static readonly (string Value, ProviderUseFor UseFor)[] Values =
    [
        (ConversationsValue, ProviderUseFor.Conversations), (EmbeddingsValue, ProviderUseFor.Embeddings), (RerankingValue, ProviderUseFor.Reranking)
    ];

    /// <summary>Chat and the background work that runs on a chat model.</summary>
    internal static readonly IReadOnlyList<ProviderPurpose> ConversationPurposes =
    [
        ProviderPurpose.Chat, ProviderPurpose.Compaction, ProviderPurpose.MemoryCurator,
        ProviderPurpose.SkillLearning, ProviderPurpose.FeedbackCuration
    ];

    /// <summary>The setting, on a type that serves several of the three purposes.</summary>
    internal static readonly ProviderConfigurationFieldDescriptor Field = new(
        ConfigurationKey, "Use for", ProviderConfigurationFieldType.Choices,
        HelpText: "Conversations: chats, and the background work on a chat model (compaction, memory curation, skill learning, feedback curation). "
            + "Embeddings: turns text into vectors for memory search. Reranking: scores what active memory and memory search find.",
        Projection: ProviderConfigurationProjection.UseFor,
        Options: [new(ConversationsValue, "Conversations"), new(EmbeddingsValue, "Embeddings"), new(RerankingValue, "Reranking")]);

    /// <summary>What a llama.cpp server needs for them; Settings shows it under the field.</summary>
    internal static readonly ProviderConfigurationFieldDescriptor LlamaCppField = Field with
    {
        HelpText = Field.HelpText + " A llama.cpp server must be started with --embeddings or --reranking for the last two."
    };

    /// <summary>The model of one purpose; empty means the provider's main model.</summary>
    internal static readonly ProviderConfigurationFieldDescriptor EmbeddingModelField = new(
        "embeddingModel", "Embedding model", ProviderConfigurationFieldType.String,
        HelpText: "The model this server uses for embeddings. Leave empty to use the same as Model. Another one makes every memory vector again.",
        MaximumLength: ProviderConfig.MaxModelLength, Projection: ProviderConfigurationProjection.EmbeddingModel);

    /// <inheritdoc cref="EmbeddingModelField"/>
    internal static readonly ProviderConfigurationFieldDescriptor RerankingModelField = new(
        "rerankingModel", "Reranking model", ProviderConfigurationFieldType.String,
        HelpText: "The model this server uses for reranking. Leave empty to use the same as Model.",
        MaximumLength: ProviderConfig.MaxModelLength, Projection: ProviderConfigurationProjection.RerankingModel);

    /// <summary>The configuration key that names a purpose's own model; null where the main model is the only one.</summary>
    internal static string? ModelKey(ProviderPurpose purpose) => purpose switch
    {
        ProviderPurpose.Embedding => EmbeddingModelField.Key,
        ProviderPurpose.Reranking => RerankingModelField.Key,
        _ => null
    };

    /// <summary>A purpose's own model as configured, or null when it uses the main one.</summary>
    internal static string? OwnModel(string configurationJson, ProviderPurpose purpose)
    {
        if (ModelKey(purpose) is not { } key || !configurationJson.Contains(key, StringComparison.Ordinal)) return null;
        using var document = JsonDocument.Parse(configurationJson);
        return document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>The model of a purpose as SQL over a <c>providers</c> row (<see cref="ProviderConfig.For"/>).</summary>
    internal static string ModelSql(string provider, ProviderPurpose purpose) =>
        $"COALESCE({provider}.configuration->>'{ModelKey(purpose)}', {provider}.model)";

    /// <summary>The installed types that offer the setting (ProviderUsageTests checks this against the catalog).</summary>
    internal static readonly string[] SettingTypes = [ProviderTypes.LlamaCpp, ProviderTypes.Vllm, ProviderTypes.TensorFold];

    /// <summary>
    /// The migration job's backfill of a row without the setting, once: a provider that has embedding dimensions or is the
    /// embedding default starts as Embeddings, and as Conversations too while anything selects it for conversation work (a default of
    /// that family, a personal Chat preference, a conversation, which channel bindings and cron jobs run through, a project,
    /// or queued and running work); any other starts as Conversations. A row that has the key is never touched.
    /// </summary>
    internal const string BackfillSql = """
        UPDATE providers p
        SET configuration = p.configuration || jsonb_build_object('useFor', CASE
            WHEN NOT (p.embedding_dimensions IS NOT NULL
                OR EXISTS (SELECT 1 FROM provider_defaults d WHERE d.default_embedding_provider_id = p.id))
                THEN '["conversations"]'::jsonb
            WHEN EXISTS (SELECT 1 FROM provider_defaults d WHERE p.id IN (d.default_chat_provider_id,
                    d.default_compaction_provider_id, d.default_memory_curator_provider_id,
                    d.default_skill_learning_provider_id))
                OR EXISTS (SELECT 1 FROM conversations c WHERE c.provider_id = p.id)
                OR EXISTS (SELECT 1 FROM projects project WHERE project.default_provider_id = p.id)
                OR EXISTS (SELECT 1 FROM runs r WHERE r.provider_id = p.id AND r.status IN ('queued', 'running'))
                OR EXISTS (SELECT 1 FROM conversation_compactions cc WHERE cc.provider_id = p.id AND cc.status = 'pending')
                OR EXISTS (SELECT 1 FROM skill_learning_calls call WHERE call.provider_id = p.id AND call.status = 'started')
                OR EXISTS (SELECT 1 FROM side_question_calls side WHERE side.provider_id = p.id AND side.status = 'started')
                THEN '["conversations", "embeddings"]'::jsonb
            ELSE '["embeddings"]'::jsonb END)
        WHERE p.type = ANY(@types) AND NOT p.configuration ? 'useFor';
        """;

    /// <summary>
    /// Schema 75: the setting was one word and becomes an array, before <see cref="BackfillSql"/> settles the rows without
    /// one. A run's snapshot of its provider keeps the word (<see cref="TryRead"/>). The two columns are what
    /// <see cref="EmbeddingSpaceGuard.RecordAsync"/> notes about another model that answers under unchanged settings.
    /// </summary>
    internal const string SchemaSql = """
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS embedding_space_changed_at timestamptz;
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS embedding_previous_dimensions integer;
        UPDATE providers SET configuration = jsonb_set(configuration, '{useFor}', CASE configuration->>'useFor'
            WHEN 'both' THEN '["conversations", "embeddings"]'::jsonb
            ELSE jsonb_build_array(configuration->'useFor') END)
        WHERE jsonb_typeof(configuration->'useFor') = 'string';
        """;

    /// <summary>
    /// <see cref="Allows"/> for Chat as SQL, for a worker that selects conversation work in bulk on a provider whose type
    /// already chats (a conversation's): such work is held while the provider is not for conversations, as it is while
    /// the provider is disabled, instead of being queued to fail.
    /// </summary>
    internal static string ServesConversationsSql(string provider) =>
        $"COALESCE({provider}.configuration->'{ConfigurationKey}' ? '{ConversationsValue}', TRUE)";

    /// <summary>
    /// Whether the provider takes chat prompts: one for Embeddings or Reranking only runs no chat template, so its thinking
    /// controls and prompt metrics are never probed.
    /// </summary>
    internal static bool ServesConversations(ProviderUseFor useFor) => useFor.HasFlag(ProviderUseFor.Conversations);

    internal static bool Allows(ProviderUseFor useFor, ProviderPurpose purpose) => purpose switch
    {
        ProviderPurpose.Embedding => useFor.HasFlag(ProviderUseFor.Embeddings),
        ProviderPurpose.Reranking => useFor.HasFlag(ProviderUseFor.Reranking),
        // Speech, pictures and sound are no choice of this setting.
        _ => !ConversationPurposes.Contains(purpose) || ServesConversations(useFor)
    };

    /// <summary>The values as stored and as the API returns them, always in the same order.</summary>
    internal static string[] ToValues(ProviderUseFor useFor) =>
        [.. Values.Where(item => useFor.HasFlag(item.UseFor)).Select(item => item.Value)];

    /// <summary>
    /// The setting from JSON: an array of one or more different values, or the single word of a client or a run's
    /// snapshot from before it took several.
    /// </summary>
    internal static bool TryRead(JsonElement json, out ProviderUseFor useFor)
    {
        useFor = ProviderUseFor.None;
        if (json.ValueKind == JsonValueKind.String) return TryReadWord(json, out useFor);
        if (json.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in json.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !TryValue(item, out var value) || useFor.HasFlag(value)) return false;
            useFor |= value;
        }
        return useFor != ProviderUseFor.None;
    }

    private static bool TryReadWord(JsonElement word, out ProviderUseFor useFor)
    {
        if (!word.ValueEquals(FormerBothValue)) return TryValue(word, out useFor);
        useFor = Unset;
        return true;
    }

    private static bool TryValue(JsonElement text, out ProviderUseFor useFor)
    {
        foreach (var (value, one) in Values)
        {
            if (!text.ValueEquals(value)) continue;
            useFor = one;
            return true;
        }
        useFor = ProviderUseFor.None;
        return false;
    }

    /// <summary>A new configuration that does not choose: the backfill's rule for a provider nothing references yet.</summary>
    internal static ProviderUseFor DefaultFor(int? embeddingDimensions) =>
        embeddingDimensions is null ? ProviderUseFor.Conversations : ProviderUseFor.Embeddings;

    /// <summary>The stored JSON (<c>(configuration-&gt;'useFor')::text</c>); absent imposes nothing.</summary>
    internal static ProviderUseFor FromStored(string? json)
    {
        if (json is null) return Unset;
        using var document = JsonDocument.Parse(json);
        return FromStored(document.RootElement);
    }

    private static ProviderUseFor FromStored(JsonElement json) =>
        TryRead(json, out var useFor) ? useFor : throw new InvalidOperationException("Stored provider Use for setting is invalid.");

    internal static ProviderUseFor Read(string configurationJson)
    {
        if (!configurationJson.Contains(ConfigurationKey, StringComparison.Ordinal)) return Unset;
        using var document = JsonDocument.Parse(configurationJson);
        return document.RootElement.TryGetProperty(ConfigurationKey, out var value) ? FromStored(value) : Unset;
    }

    /// <summary>The API's <c>useFor</c>: the effective setting, or null for a type without one.</summary>
    internal static string[]? ApiValue(ProviderPluginDescriptor? descriptor, string configurationJson) =>
        descriptor?.OffersUseFor == true ? ToValues(Read(configurationJson)) : null;

    /// <summary>
    /// A stored configuration as the API returns it, with the type's fields only: a row from before the setting reports the
    /// <see cref="Unset"/> it behaves as, so a form saved back unchanged keeps it, and dimensions stored beside their
    /// column (<see cref="ProviderConfiguration.EmbeddingDimensionsKey"/>) are reported once, as the provider's own.
    /// </summary>
    internal static JsonElement ApiConfiguration(ProviderPluginDescriptor? descriptor, string configurationJson)
    {
        var configuration = ProviderConfiguration.Parse(configurationJson);
        if (descriptor?.OffersUseFor != true) return configuration;
        var chosen = configuration.TryGetProperty(ConfigurationKey, out _);
        if (chosen && !configuration.TryGetProperty(ProviderConfiguration.EmbeddingDimensionsKey, out _)) return configuration;
        var shown = JsonNode.Parse(configurationJson)!.AsObject();
        shown.Remove(ProviderConfiguration.EmbeddingDimensionsKey);
        if (!chosen) shown[ConfigurationKey] = JsonSerializer.SerializeToNode(ToValues(Unset));
        return JsonSerializer.SerializeToElement(shown);
    }

    /// <summary>
    /// The configuration text without the settings that only decide what work a provider gets and which model an
    /// embedding or reranking request names (<see cref="RoutingKeys"/>): none changes what a conversation gets. It equals
    /// PostgreSQL's <c>(<see cref="WithoutRoutingSql"/>)::text</c> for stored text and is unchanged when all are absent.
    /// </summary>
    internal static string WithoutRouting(string configurationJson) => RoutingKeys.Aggregate(configurationJson, Without);

    private static readonly string[] RoutingKeys =
        [ConfigurationKey, ProviderRequestsAtOnce.ConfigurationKey, EmbeddingModelField.Key, RerankingModelField.Key];

    internal static string WithoutRoutingSql(string provider) =>
        $"{provider}.configuration{string.Concat(RoutingKeys.Select(key => $" - '{key}'"))}";

    // Without one top-level property and its separator, byte for byte otherwise.
    private static string Without(string configurationJson, string key)
    {
        if (!configurationJson.Contains(key, StringComparison.Ordinal)) return configurationJson;
        var bytes = Encoding.UTF8.GetBytes(configurationJson);
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidOperationException("Provider configuration must be a JSON object.");
        var properties = new List<(long Start, long End)>();
        var index = -1;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var start = reader.TokenStartIndex;
            if (reader.ValueTextEquals(key)) index = properties.Count;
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
