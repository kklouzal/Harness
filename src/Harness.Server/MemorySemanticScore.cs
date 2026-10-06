// Persisted rows can predate the provider's current numeric boundary. Never
// turn an undefined native cosine result into ranking, JSON or curation proof.
internal static class MemorySemanticScore
{
    internal static void RequireFinite(double score, Guid sourceId, string sourceKind)
    {
        if (!double.IsFinite(score))
            throw new ProviderProtocolException($"Stored memory embedding produced an invalid cosine score for {sourceKind} source {sourceId:D}.");
    }
}
