using Npgsql;
using NpgsqlTypes;

internal sealed record ConsolidationVectorProof(Guid PageId, long Revision, byte[] ContentHash, byte[] ProviderFingerprint);

internal sealed class WikiEmbeddingCorruptionException(IReadOnlyList<ConsolidationVectorProof> proofs)
    : ProviderProtocolException("Stored Wiki embedding produced an invalid cosine score for owned page sources "
        + string.Join(",", proofs.Select(proof => proof.PageId.ToString("D"))) + ".")
{
    internal IReadOnlyList<ConsolidationVectorProof> Proofs { get; } = proofs;
}

internal sealed partial class MemoryMaintenanceStore
{
    // One failed comparison supplies only its target/candidate. Pairwise NaN is
    // not proof of which source is bad: independently check current self-distance
    // under the original revision/profile/lease, then evict complete bad PAGE sets.
    // Nothing edits Wiki text or reviews/completes the original failed result.
    internal async Task<bool> RepairMalformedConsolidationCacheAsync(MaintenanceRun run,
        IReadOnlyList<ConsolidationVectorProof> proofs, CancellationToken token = default)
    {
        if (run.Kind != MaintenanceKind.Consolidate || run.TargetRevision is null
            || proofs.Count is < 1 or > 2 || proofs.Select(proof => proof.PageId).Distinct().Count() != proofs.Count
            || proofs.Any(proof => proof.PageId == Guid.Empty || proof.Revision < 1 || proof.Revision > run.TargetRevision
                || proof.ContentHash.Length != 32 || proof.ProviderFingerprint.Length != 32))
            throw new ArgumentException("Invalid consolidation cache recovery proof.", nameof(proofs));
        var fingerprint = proofs[0].ProviderFingerprint;
        if (proofs.Any(proof => !proof.ProviderFingerprint.AsSpan().SequenceEqual(fingerprint)))
            throw new ConsolidationProjectionChangedException();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockLeaseAsync(connection, transaction, run, token)) return false;
        if (!await EmbeddingIndexProfile.LockCurrentAsync(connection, transaction, run.OwnerUserId, fingerprint, token))
            throw new ConsolidationProjectionChangedException();
        var expected = proofs.ToDictionary(proof => proof.PageId);
        var matched = 0;
        await using (var sources = new NpgsqlCommand("""
            SELECT id,revision,sha256(convert_to(path || chr(31) || title || chr(31) || markdown,'UTF8'))
            FROM agent_memory_wiki_pages WHERE owner_user_id=@owner AND agent_id=@agent AND id=ANY(@ids)
            ORDER BY id FOR SHARE;
            """, connection, transaction))
        {
            sources.Parameters.AddWithValue("owner", run.OwnerUserId); sources.Parameters.AddWithValue("agent", run.AgentId);
            sources.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, expected.Keys.ToArray());
            await using var reader = await sources.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var proof = expected[reader.GetGuid(0)];
                if (reader.GetInt64(1) != proof.Revision || !reader.GetFieldValue<byte[]>(2).AsSpan().SequenceEqual(proof.ContentHash))
                    throw new ConsolidationProjectionChangedException();
                matched++;
            }
        }
        if (matched != expected.Count) throw new ConsolidationProjectionChangedException();
        var malformed = new List<Guid>(); matched = 0;
        await using (var caches = new NpgsqlCommand("""
            SELECT state.page_id,state.indexed_revision,state.embedding_revision,state.content_hash,state.embedding_provider_fingerprint,
                state.embedding OPERATOR(public.<=>) state.embedding='NaN'::double precision
                OR EXISTS(SELECT 1 FROM memory_consolidation_embedding_chunks chunk WHERE chunk.page_id=state.page_id
                    AND chunk.embedding OPERATOR(public.<=>) chunk.embedding='NaN'::double precision) AS malformed
            FROM memory_consolidation_page_state state WHERE owner_user_id=@owner AND agent_id=@agent AND page_id=ANY(@ids)
                AND embedding IS NOT NULL
            ORDER BY page_id FOR UPDATE;
            """, connection, transaction))
        {
            caches.Parameters.AddWithValue("owner", run.OwnerUserId); caches.Parameters.AddWithValue("agent", run.AgentId);
            caches.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, expected.Keys.ToArray());
            await using var reader = await caches.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var proof = expected[reader.GetGuid(0)];
                if (reader.GetInt64(1) != proof.Revision || reader.IsDBNull(2) || reader.GetInt64(2) != proof.Revision
                    || !reader.GetFieldValue<byte[]>(3).AsSpan().SequenceEqual(proof.ContentHash) || reader.IsDBNull(4)
                    || !reader.GetFieldValue<byte[]>(4).AsSpan().SequenceEqual(fingerprint))
                    throw new ConsolidationProjectionChangedException();
                if (reader.GetBoolean(5)) malformed.Add(proof.PageId);
                matched++;
            }
        }
        if (matched != expected.Count) throw new ConsolidationProjectionChangedException();
        if (malformed.Count == 0)
            throw new ProviderProtocolException("Native Wiki cosine comparison was invalid without a currently malformed self-distance; no cache was removed.");
        await using (var budget = new NpgsqlCommand("SELECT database_pages FROM memory_maintenance_runs WHERE id=@id", connection, transaction))
        {
            budget.Parameters.AddWithValue("id", run.Id);
            if (await budget.ExecuteScalarAsync(token) is not int used || used > MaxConsolidationDatabasePagesPerDay - malformed.Count)
                throw new ProviderContextUnavailableException("Consolidation cache recovery exceeds this window's remaining database-page budget.");
        }
        await using (var clear = new NpgsqlCommand("""
            DELETE FROM memory_consolidation_embedding_chunks WHERE page_id=ANY(@ids);
            UPDATE memory_consolidation_page_state SET embedding=NULL,embedding_provider=NULL,embedding_model=NULL,
                embedding_dimensions=NULL,embedding_revision=NULL,embedding_provider_fingerprint=NULL,
                updated_at=clock_timestamp() WHERE page_id=ANY(@ids);
            """, connection, transaction))
        {
            clear.Parameters.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, malformed.ToArray());
            await clear.ExecuteNonQueryAsync(token);
        }
        // The existing daily IO budget and lease transition remain authoritative.
        if (!await AdvanceConsolidationUnitAsync(connection, transaction, run, 0, malformed.Count, 0, 0, 0, token))
            return false;
        await transaction.CommitAsync(token);
        return true;
    }
}
