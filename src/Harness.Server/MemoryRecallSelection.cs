/// <summary>
/// Which hits of a memory_search a reranker may choose, and what its scores make of the list (docs/memory.md, "One list of
/// memories and messages"). The list as it is without a reranker stands first among the hits, then every other one the
/// search found, all in its order. Its first half stays, and so does each hit of it without a score of its own (just saved,
/// or not indexed yet): nothing says how near it is. The other places go to the best of the rest.
/// </summary>
internal static class MemoryRecallSelection
{
    /// <param name="Page">A Wiki page or saved request, else a message.</param>
    /// <param name="Scored">Whether the search itself knows how near it is to the query.</param>
    /// <param name="Bodies">Its texts as <see cref="MemoryRecallSearch.NormalizeBody"/> compares them.</param>
    internal readonly record struct Hit(bool Page, bool Scored, IReadOnlyList<string> Bodies);

    /// <summary>
    /// The places in <paramref name="hits"/> that compete for what is left of the list, whose first
    /// <paramref name="shown"/> hits are shown without a reranker. Empty when there is nothing to choose.
    /// </summary>
    internal static int[] Open(IReadOnlyList<Hit> hits, int shown, int limit)
    {
        if (hits.Count <= limit) return [];
        var staying = Staying(hits, shown, limit);
        var texts = Texts(hits, staying);
        int[] open = [.. Enumerable.Range(0, hits.Count).Except(staying).Where(hit => !hits[hit].Bodies.Any(texts.Contains))];
        return staying.Length >= limit || open.Length <= limit - staying.Length ? [] : open;
    }

    /// <summary>
    /// The list as places in <paramref name="hits"/>: what stays in its order, then the chosen ones of
    /// <paramref name="open"/>, the better score first and equal ones in their order. A third of the places is kept for
    /// pages and for messages as far as each has hits, and no text is there twice.
    /// </summary>
    internal static int[] Choose(IReadOnlyList<Hit> hits, int shown, int limit, IReadOnlyList<int> open, IReadOnlyList<double> scores)
    {
        var staying = Staying(hits, shown, limit);
        var texts = Texts(hits, staying);
        // OrderBy is stable, and the open places are in today's order.
        int[] ranked = [.. Enumerable.Range(0, open.Count).OrderByDescending(index => scores[index])];
        var chosen = new List<int>();
        foreach (var page in new[] { true, false })
            Take(MemoryRecallTool.KeptForEachSide(limit) - staying.Count(hit => hits[hit].Page == page), index => hits[open[index]].Page == page);
        Take(limit, _ => true);
        return [.. staying, .. ranked.Where(chosen.Contains).Select(index => open[index])];

        void Take(int count, Func<int, bool> from)
        {
            foreach (var index in ranked)
            {
                if (count <= 0 || staying.Length + chosen.Count >= limit) return;
                if (chosen.Contains(index) || !from(index) || hits[open[index]].Bodies.Any(texts.Contains)) continue;
                texts.UnionWith(hits[open[index]].Bodies);
                chosen.Add(index);
                count--;
            }
        }
    }

    private static int[] Staying(IReadOnlyList<Hit> hits, int shown, int limit) =>
        [.. Enumerable.Range(0, shown).Where(hit => hit < (limit + 1) / 2 || !hits[hit].Scored)];

    private static HashSet<string> Texts(IReadOnlyList<Hit> hits, int[] places) =>
        places.SelectMany(hit => hits[hit].Bodies).ToHashSet(StringComparer.Ordinal);
}
