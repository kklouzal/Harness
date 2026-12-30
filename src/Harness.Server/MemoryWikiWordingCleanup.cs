using Npgsql;

internal static partial class MemoryWikiWording
{
    /// <summary>
    /// The one-time cleanup of the pages stored before schema 65, in the migration's transaction. Each page keeps its blocks'
    /// provenance, its earlier version in the page history (restorable) and its consolidation state: the same knowledge in other
    /// words needs no new model review. Only its changed search passages are embedded again.
    /// </summary>
    internal static async Task CleanStoredPagesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var scopes = new List<(Guid Owner, Guid Agent)>();
        await using (var command = new NpgsqlCommand(
            "SELECT DISTINCT owner_user_id, agent_id FROM agent_memory_wiki_pages ORDER BY owner_user_id, agent_id;", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) scopes.Add((reader.GetGuid(0), reader.GetGuid(1)));
        foreach (var (owner, agent) in scopes)
        {
            await MemoryWikiEditorial.AcquireAsync(connection, transaction, owner, agent, token);
            var pages = new List<(Guid Id, long Revision, Page Page)>();
            await using (var command = new NpgsqlCommand("""
                SELECT id, revision, markdown FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent
                ORDER BY id FOR UPDATE;
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("agent", agent);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    if (Rewrite(reader.GetString(2)) is { } page) pages.Add((reader.GetGuid(0), reader.GetInt64(1), page));
            }
            if (pages.Count == 0) continue;
            var provenance = await MemoryWikiProvenance.LoadAsync(connection, transaction, owner, agent, pages.Select(page => page.Id).ToArray(), token);
            await MemoryWikiHistory.SetWriteContextAsync(connection, transaction, WikiWriteCause.Wording, token);
            foreach (var (id, revision, page) in pages)
            {
                var sources = page.Kept.Select(index => provenance[id].Blocks[index]).ToArray();
                var stored = MemoryWikiProvenance.Carry(MemoryWikiProvenance.Pairs(page.Markdown, sources), page.Markdown, sources[0]);
                // The smallest step of updated_at: a page being curated now is seen as changed, while its date stays its content's.
                await using var write = new NpgsqlCommand("""
                    WITH written AS (
                        UPDATE agent_memory_wiki_pages SET markdown=@markdown, block_provenance=@provenance::jsonb,
                            updated_at=updated_at + interval '1 microsecond'
                        WHERE id=@id RETURNING id, revision, path, title, markdown),
                    state AS (UPDATE memory_consolidation_page_state state SET
                        indexed_revision=written.revision,
                        embedding_revision=CASE WHEN state.embedding_revision=@revision THEN written.revision ELSE state.embedding_revision END,
                        last_reviewed_revision=CASE WHEN state.last_reviewed_revision>=@revision THEN written.revision ELSE state.last_reviewed_revision END,
                        content_hash=sha256(convert_to(written.path || chr(31) || written.title || chr(31) || written.markdown, 'UTF8')),
                        normalized_hash=sha256(convert_to(upper(btrim(written.title)) || chr(31)
                            || btrim(replace(replace(written.markdown, E'\r\n', E'\n'), E'\r', E'\n')), 'UTF8')),
                        routing_text=left(written.path || E'\n' || written.title || E'\n' || written.markdown, 16000),
                        search_vector=to_tsvector('simple', left(written.path || E'\n' || written.title || E'\n' || written.markdown, 16000)),
                        updated_at=clock_timestamp()
                    FROM written
                    WHERE state.page_id=written.id AND state.indexed_revision=@revision AND state.chunk_offset=0
                    RETURNING state.page_id, state.embedding_revision)
                    -- A long page's further vectors name the revision of its first (their foreign key).
                    UPDATE memory_consolidation_embedding_chunks chunk SET revision=state.embedding_revision
                    FROM state WHERE chunk.page_id=state.page_id AND chunk.revision=@revision;
                    """, connection, transaction);
                write.Parameters.AddWithValue("id", id);
                write.Parameters.AddWithValue("revision", revision);
                write.Parameters.AddWithValue("markdown", page.Markdown);
                write.Parameters.AddWithValue("provenance", MemoryWikiProvenance.Serialize(stored));
                await write.ExecuteNonQueryAsync(token);
            }
        }
    }
}
