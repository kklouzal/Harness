using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal static class EmbeddingIndexProfile
{
    // v2: documents and queries carry EmbeddingTaskFormats' default task prefixes unless the configuration sets its own.
    internal const string PolicyVersion = "exact-native-token-windows-v1;task-formats-v1";
    // What Harness can index without another vector for what it indexed before. A new version tries the texts that were given
    // up once more, and remakes nothing. v2: a text too long for ProviderOne's embedding model is split.
    internal const string AttemptVersion = "attempts-v2";
    // Registry snapshots retain PostgreSQL's canonical configuration::text.
    // Length prefixes make field boundaries unambiguous even with control text.
    // No configuration or credentials are duplicated in durable fingerprint rows.
    // A nonzero served-space generation is appended so generation 0 keeps the
    // fingerprints of vectors indexed before space verification existed.
    //
    // Fingerprint is the embedding-space identity of stored vectors: only what can
    // change a vector. The request timeout cannot, so changing it keeps every vector.
    // AttemptFingerprint, which adds the timeout and AttemptVersion, keys index attempts
    // and their failures instead, so a change of either retries quarantined work without
    // rebuilding any vector.
    internal static byte[] Fingerprint(ProviderConfig provider) => Hash(provider, attempt: false);

    internal static byte[] AttemptFingerprint(ProviderConfig provider) => Hash(provider, attempt: true);

    private static byte[] Hash(ProviderConfig provider, bool attempt)
    {
        string[] fields = [provider.Id.ToString("D"), provider.Type,
            provider.BaseUrl?.OriginalString ?? "", provider.For(ProviderPurpose.Embedding).Model,
            provider.EmbeddingDimensions?.ToString(CultureInfo.InvariantCulture) ?? "",
            // Use for, and the models of the other purposes, cannot change a vector (ProviderUsage): choosing them rebuilds nothing.
            ProviderUsage.WithoutRouting(provider.ConfigurationJson),
            .. attempt ? [((int)provider.RequestTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>(),
            PolicyVersion,
            .. attempt ? [AttemptVersion] : Array.Empty<string>(),
            .. provider.EmbeddingSpaceGeneration > 0
                ? [provider.EmbeddingSpaceGeneration.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>()];
        var value = string.Concat(fields.Select(field => Encoding.UTF8.GetByteCount(field)
            .ToString(CultureInfo.InvariantCulture) + ":" + field));
        return SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }

    // The embedding default is the instance's, so whichever owner's transaction asks, one shared row decides.
    internal static async Task<bool> LockCurrentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        byte[] fingerprint, CancellationToken token)
    {
        await using var current = new NpgsqlCommand("""
            SELECT p.id FROM provider_defaults d JOIN providers p ON p.id=d.default_embedding_provider_id
                AND p.owner_user_id IS NULL AND p.enabled
            WHERE d.owner_user_id IS NULL AND harness_embedding_profile_fingerprint(p)=@fingerprint
            FOR SHARE OF p,d;
            """, connection, transaction);
        current.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
        return await current.ExecuteScalarAsync(token) is Guid;
    }
}
