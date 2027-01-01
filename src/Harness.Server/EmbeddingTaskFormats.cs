using System.Text.Json;

/// <summary>
/// Task prefixes for embedding models trained with them (docs/memory.md#embedding-task-formats). A query is embedded as
/// the provider's query format and every stored document (messages, Wiki passages, Wiki pages) as its document format.
/// Without a configured format the default is EmbeddingGemma's retrieval prompts (the model card of
/// google/embeddinggemma-2): <see cref="DefaultQueryFormat"/> and <see cref="DefaultDocumentFormat"/>, with
/// <see cref="NoTitle"/> for a document without a title.
///
/// The formats change every document vector, so they belong to the embedding-space identity: a configured format is part
/// of the provider configuration (hashed into <see cref="EmbeddingIndexProfile.Fingerprint"/>), and the defaults are
/// fixed by <see cref="EmbeddingIndexProfile.PolicyVersion"/>. Changing either rebuilds every vector through the existing
/// backfill, and search only ever compares vectors of the current fingerprint.
/// </summary>
internal static class EmbeddingTaskFormats
{
    internal const string QueryKey = "embeddingQueryFormat";
    internal const string DocumentKey = "embeddingDocumentFormat";
    internal const string TextPlaceholder = "{text}";
    internal const string TitlePlaceholder = "{title}";
    internal const string DefaultQueryFormat = "task: search result | query: {text}";
    internal const string DefaultDocumentFormat = "title: {title} | text: {text}";
    internal const string NoTitle = "none";
    internal const int MaximumLength = 512;

    internal static readonly ProviderConfigurationFieldDescriptor QueryField = new(
        QueryKey, "Embedding query format", ProviderConfigurationFieldType.String,
        HelpText: "How memory searches are embedded; {text} is the search. Blank: EmbeddingGemma's \"task: search result | query: {text}\". Use {text} alone for a model without task prefixes. Changing it rebuilds every memory vector.",
        MaximumLength: MaximumLength);

    internal static readonly ProviderConfigurationFieldDescriptor DocumentField = new(
        DocumentKey, "Embedding document format", ProviderConfigurationFieldType.String,
        HelpText: "How stored memories are embedded; {text} is the memory and {title} its Wiki page title (\"none\" without one). Blank: EmbeddingGemma's \"title: {title} | text: {text}\". Changing it rebuilds every memory vector.",
        MaximumLength: MaximumLength);

    /// <summary>The two fields, on the provider types that embed (llama.cpp, vLLM, TensorFold).</summary>
    internal static readonly ProviderConfigurationFieldDescriptor[] Fields = [QueryField, DocumentField];

    /// <summary>A configured format must contain {text} exactly once; only a document format may contain {title}, once.</summary>
    internal static bool Validate(JsonElement configuration, out string? error)
    {
        error = null;
        foreach (var (key, title) in new[] { (QueryKey, false), (DocumentKey, true) })
        {
            if (!configuration.TryGetProperty(key, out var raw) || raw.ValueKind == JsonValueKind.Null) continue;
            if (raw.ValueKind != JsonValueKind.String) { error = $"{key} must be text."; return false; }
            var format = raw.GetString()!;
            if (format.Length == 0) continue;
            if (Count(format, TextPlaceholder) != 1)
            {
                error = $"{(title ? "The embedding document format" : "The embedding query format")} must contain {TextPlaceholder} exactly once.";
                return false;
            }
            if (Count(format, TitlePlaceholder) > (title ? 1 : 0))
            {
                error = title ? $"The embedding document format may contain {TitlePlaceholder} at most once."
                    : $"The embedding query format cannot contain {TitlePlaceholder}.";
                return false;
            }
        }
        return true;
    }

    internal static string Query(ProviderConfig provider, string text) =>
        Configured(provider, QueryKey, DefaultQueryFormat).Replace(TextPlaceholder, text, StringComparison.Ordinal);

    /// <summary>The document text; the title is substituted first, so text that happens to contain {title} stays as it is.</summary>
    internal static string Document(ProviderConfig provider, string? title, string text) => DocumentFormat(provider, title)(text);

    /// <summary>
    /// <see cref="Document"/> for a text that may have to be split: <see cref="IProviderEmbeddingCapability.EmbedChunksAsync"/>
    /// gives every part this format, not only the first.
    /// </summary>
    internal static Func<string, string> DocumentFormat(ProviderConfig provider, string? title)
    {
        var format = Configured(provider, DocumentKey, DefaultDocumentFormat);
        var at = format.IndexOf(TextPlaceholder, StringComparison.Ordinal);
        var before = format[..at].Replace(TitlePlaceholder, string.IsNullOrWhiteSpace(title) ? NoTitle : title.Trim(), StringComparison.Ordinal);
        var after = format[(at + TextPlaceholder.Length)..].Replace(TitlePlaceholder, string.IsNullOrWhiteSpace(title) ? NoTitle : title.Trim(), StringComparison.Ordinal);
        return text => before + text + after;
    }

    private static string Configured(ProviderConfig provider, string key, string fallback)
    {
        if (!provider.ConfigurationJson.Contains(key, StringComparison.Ordinal)) return fallback;
        using var document = JsonDocument.Parse(provider.ConfigurationJson);
        return document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } format ? format : fallback;
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
