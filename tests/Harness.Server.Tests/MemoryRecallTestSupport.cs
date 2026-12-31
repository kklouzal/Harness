namespace Harness.Server.Tests;

/// <summary>memory_search's saved-memory results (Wiki passages, unindexed pages and explicit remembers) without an embedding.</summary>
internal static class MemoryRecallTestSupport
{
    internal sealed record Recalled(Guid Id, string Content);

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
