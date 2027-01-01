namespace Harness.Server.Tests;

/// <summary>Each side of memory_search by itself.</summary>
internal static class MemoryRecallTestSupport
{
    internal sealed record Recalled(Guid Id, string Content);

    /// <summary>The messages by meaning.</summary>
    internal static async Task<IReadOnlyList<MemoryStore.MemorySearchResult>> SearchAsync(this MemoryStore store, Guid owner, Guid agent, string query,
        int limit, CancellationToken token) =>
        MemoryStore.Diverse(await store.CandidatesAsync(owner, agent, query, limit, token, await store.EmbedQueryAsync(owner, query, token)), limit, null);

    /// <summary>The saved memories (Wiki passages, unindexed pages and explicit remembers) without an embedding.</summary>
    internal static async Task<IReadOnlyList<Recalled>> RecallAsync(string connectionString, Guid owner, Guid agent, string query, int limit,
        CancellationToken token)
    {
        var (words, literal) = ActiveMemoryText.SearchWords(query);
        var search = await new MemoryRecallSearch(connectionString).SearchAsync(owner, agent, words, null,
            new(Transcripts: false, ExcludeConversation: null, ExplicitRemembers: true, WholePageFallback: true, literal), MemoryRecallSearch.ListSize, token);
        return MemoryRecallSearch.ToolResults(search.Candidates, limit, RecallWords.Parse(query), new HashSet<string>(StringComparer.Ordinal))
            .Select(result => new Recalled(result.Id, result.Snippet)).ToArray();
    }
}
