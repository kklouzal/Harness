using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Harness.Server.Tests;

/// <summary>
/// Deterministic stand-ins for the embedding, reranking and summarizing providers, registered under their own types, so
/// active memory runs end to end on the test database without a model. The embedding is a hashed bag of content words
/// (shared words mean a higher cosine); the reranker scores query-word coverage.
/// </summary>
internal static class ActiveMemoryTestSupport
{
    internal const string EmbeddingType = "test-active-embedding";
    internal const string RerankerType = "test-active-reranker";
    internal const string SummarizerType = "test-active-summarizer";
    internal const int Dimensions = 64;

    internal sealed class Embedding : IProviderPlugin, IProviderEmbeddingCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(EmbeddingType, "Test embedding", ProviderCapabilities.Embeddings, []);
        internal List<string> Inputs { get; } = [];
        internal int Calls;
        internal TimeSpan Delay = TimeSpan.Zero;
        internal Exception? Failure;
        internal Func<Task>? Before;
        public int GetDimensions(ProviderConfig provider) => Dimensions;

        public async Task<float[]> EmbedAsync(ProviderConfig provider, string input, int expectedDimensions, CancellationToken token)
        {
            await Gate(input, token);
            return Vector(input);
        }

        public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(ProviderConfig provider, IReadOnlyList<string> inputs, int expectedDimensions,
            CancellationToken token)
        {
            var vectors = new List<float[]>();
            foreach (var input in inputs) { await Gate(input, token); vectors.Add(Vector(input)); }
            return vectors;
        }

        private async Task Gate(string input, CancellationToken token)
        {
            lock (Inputs) { Inputs.Add(input); Calls++; }
            if (Before is not null) await Before();
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, token);
            if (Failure is not null) throw Failure;
        }

        // Task prefixes carry no topic: only the text after the last "text: " or "query: " is hashed.
        internal static float[] Vector(string input)
        {
            var at = Math.Max(input.LastIndexOf("query: ", StringComparison.Ordinal) + 7, input.LastIndexOf("text: ", StringComparison.Ordinal) + 6);
            var text = at > 6 ? input[at..] : input;
            var vector = new float[Dimensions];
            foreach (var word in ActiveMemoryText.ContentWords(text))
                vector[BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(word)), 0) % Dimensions] += 1;
            vector[Dimensions - 1] += 0.05f;
            return vector;
        }
    }

    internal sealed class Reranker : IProviderPlugin, IProviderRerankingCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(RerankerType, "Test reranker", ProviderCapabilities.Reranking, []);
        internal int Calls;
        internal Exception? Failure;
        internal Func<string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<double>>>? Reply;

        public Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (Failure is not null) throw Failure;
            if (Reply is not null) return Reply(query, documents, token);
            var words = ActiveMemoryText.ContentWords(query).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<double>>(documents.Select(document =>
                ActiveMemoryText.ContentWords(document).Distinct(StringComparer.Ordinal).Count(words.Contains) / (double)Math.Max(1, words.Count)).ToArray());
        }
    }

    internal sealed class Summarizer : IProviderPlugin, IProviderTextCompletionCapability
    {
        public ProviderPluginDescriptor Descriptor { get; } = new(SummarizerType, "Test summarizer", ProviderCapabilities.TextCompletion, []);
        internal Func<IReadOnlyList<HarnessMessage>, CancellationToken, Task<string>> Reply { get; set; } = (_, _) => Task.FromResult("NONE");
        internal List<(IReadOnlyList<HarnessMessage> Messages, int MaxTokens, bool? Thinking)> Calls { get; } = [];

        public Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching, CancellationToken cancellationToken) =>
            CompleteNonStreamingAsync(provider, messages, maxCompletionTokens, temperature, maxResponseBytes, promptCaching,
                new HarnessTextCompletionOptions(EnableThinking: null), cancellationToken);

        public async Task<HarnessTextCompletion> CompleteNonStreamingAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            int maxCompletionTokens, double? temperature, int maxResponseBytes, HarnessPromptCaching promptCaching,
            HarnessTextCompletionOptions options, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add((messages, maxCompletionTokens, options.EnableThinking));
            var content = await Reply(messages, cancellationToken);
            return new(content, HarnessFinishReason.Completed, new HarnessTextUsage(10, 5, 15));
        }
    }

    internal sealed record Providers(Guid Embedding, Guid Reranker, Guid Summarizer);

    /// <summary>The three instance defaults in a private schema (instance defaults are global).</summary>
    internal static async Task<Providers> ConfigureAsync(string connectionString, bool reranker = true)
    {
        var ids = new Providers(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions)
            VALUES (@embedding, NULL, 'Test embedding', '{EmbeddingType}', 'http://embedding.test', 'test-embedding', 30, TRUE, 90, {Dimensions}),
                   (@reranker, NULL, 'Test reranker', '{RerankerType}', 'http://reranker.test', 'test-reranker', 30, TRUE, 91, NULL),
                   (@summarizer, NULL, 'Test summarizer', '{SummarizerType}', 'http://summarizer.test', 'test-summarizer', 30, TRUE, 92, NULL);
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
            UPDATE provider_defaults SET default_embedding_provider_id=@embedding,
                default_reranking_provider_id=CASE WHEN @with_reranker THEN @reranker END,
                default_compaction_provider_id=@summarizer
            WHERE owner_user_id IS NULL;
            """, connection);
        command.Parameters.AddWithValue("embedding", ids.Embedding);
        command.Parameters.AddWithValue("reranker", ids.Reranker);
        command.Parameters.AddWithValue("summarizer", ids.Summarizer);
        command.Parameters.AddWithValue("with_reranker", reranker);
        await command.ExecuteNonQueryAsync();
        return ids;
    }

    internal sealed record Services(MemoryStore Store, ActiveMemoryService ActiveMemory, ProviderRegistryStore Registry, Embedding Embedding,
        Reranker Reranker, Summarizer Summarizer);

    internal static Services Create(string connectionString, ProviderOutageTracker? outages = null)
    {
        var embedding = new Embedding();
        var reranker = new Reranker();
        var summarizer = new Summarizer();
        var catalog = new ProviderAdapterCatalog([embedding, reranker, summarizer]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
        var registry = new ProviderRegistryStore(configuration);
        var store = new MemoryStore(connectionString, registry, catalog, outages: outages);
        var activeMemory = new ActiveMemoryService(configuration, registry, catalog, store, NullLogger<ActiveMemoryService>.Instance, outages);
        return new(store, activeMemory, registry, embedding, reranker, summarizer);
    }

    /// <summary>Stores thresholds for the agent and the current test profile (with or without the reranker).</summary>
    internal static async Task SetThresholdsAsync(Services services, string connectionString, Guid owner, Guid agent, ActiveMemoryThresholds thresholds,
        bool reranked = true)
    {
        var embedding = (await services.Registry.GetDefaultEmbeddingAsync(owner, CancellationToken.None))!;
        var reranker = reranked ? await services.Registry.GetDefaultRerankingAsync(owner, CancellationToken.None) : null;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, CancellationToken.None);
        await ActiveMemoryThresholdStore.AppendAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent,
            ActiveMemoryProfile.Key(embedding, reranker), "override", true, thresholds, null, CancellationToken.None);
        await ownerDb.CommitAsync(CancellationToken.None);
    }

    /// <summary>Drains the passage queue (each job is one page).</summary>
    internal static async Task IndexPassagesAsync(MemoryStore store)
    {
        for (var index = 0; index < 1000 && await store.ProcessNextWikiPassageJobAsync(CancellationToken.None); index++) { }
    }

    // Permissive enough that the fake signals decide, strict enough that unrelated text never passes.
    internal static readonly ActiveMemoryThresholds Permissive = new(
        Strict: new(0.3, 0.1, 0.95), Summarize: new(0.2, 0.05, 0.95));
}
