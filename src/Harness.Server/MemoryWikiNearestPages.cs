using Npgsql;
using NpgsqlTypes;

internal sealed partial class MemoryWikiStore
{
    // Every vector of a cited message against every passage of the same agent made with the same embedding profile; a page
    // stands where its nearest passage does. Passages of an older revision count too: they only order pages, whose text is
    // read here as it is now, and a page edited a minute ago must not drop out until its passages are made again.
    internal static readonly string NearestPagesSql = $"""
        WITH evidence AS MATERIALIZED (
            SELECT cited.position, am.source_message_id, am.embedding_provider_fingerprint AS fingerprint,
                   am.embedding_dimensions AS dimensions, am.embedding
            FROM unnest(@positions, @messages) AS cited(position, message_id)
            JOIN messages m ON m.id = cited.message_id
            JOIN agent_memories am ON am.source_message_id = m.id
                AND am.owner_user_id = @owner_user_id AND am.agent_id = @agent_id
            WHERE {MemoryStore.RecallableSql("m")}
        ), vectors AS (
            SELECT position, fingerprint, dimensions, embedding FROM evidence
            UNION ALL
            SELECT evidence.position, chunk.provider_fingerprint, chunk.dimensions, chunk.embedding
            FROM evidence
            JOIN agent_memory_embedding_chunks chunk ON chunk.source_message_id = evidence.source_message_id
                AND chunk.owner_user_id = @owner_user_id AND chunk.agent_id = @agent_id
        ), ranked AS (
            SELECT position, page_id, row_number() OVER (PARTITION BY position ORDER BY distance, page_id) AS place
            FROM (SELECT vectors.position, passage.page_id,
                         min(passage.embedding OPERATOR(public.<=>) vectors.embedding) AS distance
                  FROM vectors
                  JOIN memory_wiki_passages passage
                    ON passage.owner_user_id = @owner_user_id AND passage.agent_id = @agent_id
                   AND passage.embedding_fingerprint = vectors.fingerprint
                   AND passage.embedding_dimensions = vectors.dimensions
                  GROUP BY vectors.position, passage.page_id) scored
            WHERE distance <> 'NaN'
        )
        SELECT page.id, page.path, page.title, page.markdown, page.created_at, page.updated_at, page.revision
        FROM ranked
        JOIN agent_memory_wiki_pages page ON page.id = ranked.page_id
            AND page.owner_user_id = @owner_user_id AND page.agent_id = @agent_id
        WHERE ranked.place <= @pages
        ORDER BY ranked.place, ranked.position;
        """;

    /// <summary>
    /// The pages whose passages lie nearest to the messages each request rests on, from stored vectors alone: every
    /// request's nearest page, then every request's second, up to <paramref name="pagesPerRequest"/>. Messages that are
    /// hidden, forgotten or of another agent do not count. Empty without vectors to compare.
    /// </summary>
    internal async Task<IReadOnlyList<WikiPage>> NearestPagesAsync(Guid ownerUserId, Guid agentId,
        IReadOnlyList<IReadOnlyList<Guid>> messagesByRequest, int pagesPerRequest, CancellationToken cancellationToken)
    {
        var cited = messagesByRequest.SelectMany((messages, position) => messages.Distinct().Select(message => (position, message))).ToArray();
        if (cited.Length == 0) return [];
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(NearestPagesSql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("positions", NpgsqlDbType.Array | NpgsqlDbType.Integer, cited.Select(item => item.position).ToArray());
        command.Parameters.AddWithValue("messages", NpgsqlDbType.Array | NpgsqlDbType.Uuid, cited.Select(item => item.message).ToArray());
        command.Parameters.AddWithValue("pages", pagesPerRequest);
        var pages = new List<WikiPage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) pages.Add(ReadPage(reader));
        return pages;
    }
}
