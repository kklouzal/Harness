using System.Globalization;
using Npgsql;
using NpgsqlTypes;

internal enum EmbeddingSpaceVerdict { Same, Changed, Inconclusive }

// A provider record cannot prove which model its endpoint serves: llama.cpp echoes
// any requested model name, and an operator can replace the model behind an
// unchanged URL. Vectors from different models are incomparable even at equal
// width, so mixing them silently corrupts recall. The guard re-embeds a few
// retained index inputs and compares the result with their stored vectors. A
// confirmed different space adopts the served width and advances the provider's
// embedding_space_generation. That changes the index fingerprint, so the existing
// backfill and Wiki consolidation paths rebuild every derived vector, and search
// only ever compares vectors from one space.
//
// The provider is one shared service, the vectors each owner's private data (spec 11.2).
// Samples are read and compared only in that owner's transaction, and what any owner's
// samples prove advances the one shared generation; every owner's fingerprint changes
// with it, and the backfill rotation rebuilds them fairly.
internal sealed class EmbeddingSpaceGuard
{
    internal const double SameSpaceMinimumSimilarity = 0.95;
    internal const int SampleCount = 3;
    // A sample is compared only when both its stored and its fresh embedding are a
    // single window over the whole input: then both vectors cover exactly the same
    // tokens whatever the server's context size was or is (a small-context model can
    // split even a short input). The byte bound only limits verification cost.
    internal const int MaxSampleBytes = 4096;
    internal const string ProbeInput = "Harness embedding space probe.";
    internal static readonly TimeSpan VerificationInterval = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MinimumRequestedInterval = TimeSpan.FromMinutes(1);
    private const int MaxOwnersPerPass = 100;

    private readonly string _connectionString;
    private readonly ProviderAdapterCatalog _providerAdapters;
    private readonly ILogger<EmbeddingSpaceGuard> _logger;
    private readonly TimeProvider _clock;
    private DateTimeOffset _lastRun = DateTimeOffset.MinValue;
    private DateTimeOffset _nextDue = DateTimeOffset.MinValue;
    // Owner keyset cursor of the global pass: each pass verifies at most OwnersPerPass owners after
    // the previous pass's last one and wraps at the end, so every owner is verified once per cycle.
    private Guid? _ownerCursor;
    internal int OwnersPerPass { get; init; } = MaxOwnersPerPass;

    [ActivatorUtilitiesConstructor]
    public EmbeddingSpaceGuard(
        IConfiguration configuration,
        ProviderAdapterCatalog providerAdapters,
        ILogger<EmbeddingSpaceGuard> logger)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty."),
            providerAdapters, logger, TimeProvider.System)
    {
    }

    internal EmbeddingSpaceGuard(
        string connectionString,
        ProviderAdapterCatalog providerAdapters,
        ILogger<EmbeddingSpaceGuard> logger,
        TimeProvider clock)
    {
        _connectionString = connectionString;
        _providerAdapters = providerAdapters;
        _logger = logger;
        _clock = clock;
    }

    // Single-consumer state: only MemoryIndexWorker's loop calls these members.
    internal bool IsDue => _clock.GetUtcNow() >= _nextDue;
    internal TimeSpan UntilDue => _nextDue - _clock.GetUtcNow();

    // An observed width mismatch is direct evidence; check soon, but never in a busy loop.
    internal void Request()
    {
        var soonest = _lastRun + MinimumRequestedInterval;
        if (soonest < _nextDue) _nextDue = soonest;
    }

    internal static EmbeddingSpaceVerdict Classify(
        int configuredDimensions, int observedDimensions, IReadOnlyList<double> similarities)
    {
        if (observedDimensions != configuredDimensions) return EmbeddingSpaceVerdict.Changed;
        if (similarities.Count == 0
            || similarities.All(similarity => similarity >= SameSpaceMinimumSimilarity))
            return EmbeddingSpaceVerdict.Same;
        return similarities.All(similarity => similarity < SameSpaceMinimumSimilarity)
            ? EmbeddingSpaceVerdict.Changed : EmbeddingSpaceVerdict.Inconclusive;
    }

    /// <summary>
    /// Verifies the instance's embedding provider against the owners' vectors (or only the given
    /// owner's) and returns how many served-space changes were adopted. One provider serves every
    /// owner, so the first conclusive verdict ends the pass; an owner whose vectors decide nothing
    /// passes the question to the next. Provider unavailability is logged and left for the next
    /// pass; storage failures propagate to the worker's retry policy.
    /// </summary>
    internal async Task<int> VerifyAsync(CancellationToken cancellationToken, Guid? ownerUserId = null)
    {
        _lastRun = _clock.GetUtcNow();
        _nextDue = _lastRun + VerificationInterval;
        var adopted = 0;
        foreach (var (owner, provider, fingerprint) in ownerUserId is null
                     ? await NextOwnerPageAsync(cancellationToken)
                     : await ReadDefaultProviderAsync(ownerUserId.Value, cancellationToken))
        {
            try
            {
                var outcome = await VerifyProviderAsync(owner, provider, fingerprint, cancellationToken);
                if (outcome == VerificationOutcome.Adopted) adopted++;
                // A verdict about the provider holds for every owner's vectors under this fingerprint, and an adoption
                // just retired it: either way the rest of the page would only ask again.
                if (outcome != VerificationOutcome.Undecided) break;
            }
            // This owner's content, not the provider: another owner's samples may still decide.
            catch (ProviderProtocolException exception)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation(
                        "Embedding space verification for provider {ProviderId} could not use one account's samples ({ExceptionType}); another account's are tried.",
                        provider.Id, exception.GetType().Name);
            }
            catch (Exception exception) when (exception is ProviderUnavailableException
                or HttpRequestException or IOException or TimeoutException or UnsupportedProviderCapabilityException
                || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // The one provider is unavailable for every owner alike: asking it again for each would only multiply the wait.
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation(
                        "Embedding space verification for provider {ProviderId} was unavailable ({ExceptionType}); it will be retried.",
                        provider.Id, exception.GetType().Name);
                break;
            }
        }
        return adopted;
    }

    private enum VerificationOutcome { Undecided, Same, Adopted }

    private async Task<VerificationOutcome> VerifyProviderAsync(
        Guid owner, ProviderConfig provider, byte[] fingerprint, CancellationToken cancellationToken)
    {
        if (!_providerAdapters.TryResolveCapability<IProviderEmbeddingCapability>(provider.Type, out var capability))
            return VerificationOutcome.Same;
        var configured = provider.EmbeddingDimensions!.Value;
        var samples = await ReadSamplesAsync(owner, fingerprint, configured, cancellationToken);
        var observed = configured;
        var fresh = new List<(Guid SourceId, float[] Vector)>(samples.Count);
        try
        {
            foreach (var (sourceId, content) in samples.Count > 0 ? samples : [(Guid.Empty, ProbeInput)])
            {
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                operation.CancelAfter(provider.RequestTimeout);
                // Stored vectors embed documents, so the fresh ones use the same document format.
                var vectors = await capability!.EmbedChunksAsync(provider, EmbeddingTaskFormats.Document(provider, null, content), configured, operation.Token);
                if (vectors.Count < 1) throw new ProviderProtocolException("Embedding chunk count was invalid.");
                // A fresh split covers only part of the stored whole-input vector.
                if (sourceId != Guid.Empty && vectors.Count == 1) fresh.Add((sourceId, vectors[0]));
            }
        }
        catch (EmbeddingDimensionMismatchException mismatch)
            when (mismatch.ActualDimensions is >= 1 and <= HarnessProviderLimits.MaxEmbeddingDimensions)
        {
            observed = mismatch.ActualDimensions;
        }
        var similarities = observed == configured && fresh.Count > 0
            ? await CompareAsync(owner, fingerprint, configured, fresh, cancellationToken) : [];
        var verdict = Classify(configured, observed, similarities);
        // The width matched, and no stored vector of this owner's could be compared: nothing was learned about the space.
        if (verdict == EmbeddingSpaceVerdict.Same) return similarities.Count == 0 ? VerificationOutcome.Undecided : VerificationOutcome.Same;
        var evidence = similarities.Count == 0 ? "no comparable vectors"
            : string.Join(", ", similarities.Select(value => value.ToString("F4", CultureInfo.InvariantCulture)));
        if (verdict == EmbeddingSpaceVerdict.Inconclusive)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(
                    "Embedding space verification for provider {ProviderId} was inconclusive (similarities {Similarities}); existing vectors are unchanged.",
                    provider.Id, evidence);
            return VerificationOutcome.Undecided;
        }
        var generation = await AdoptAsync(provider, fingerprint, observed, cancellationToken);
        // Another pass adopted it first: the fingerprint this verified is retired either way.
        if (generation is null) return VerificationOutcome.Same;
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Default embedding provider {ProviderId} now serves a different embedding space ({ConfiguredDimensions} -> {ObservedDimensions} dimensions; similarities {Similarities}). Space generation {Generation} rebuilds every memory and Wiki vector.",
                provider.Id, configured, observed, evidence, generation);
        return VerificationOutcome.Adopted;
    }

    // The next page of the global pass, over active owners: verification calls the model. A short
    // page ends the cycle; an empty page after a cursor restarts it at once instead of spending a
    // whole interval on nothing.
    internal async Task<IReadOnlyList<(Guid Owner, ProviderConfig Provider, byte[] Fingerprint)>> NextOwnerPageAsync(
        CancellationToken cancellationToken)
    {
        var owners = await AccountDirectory.ActiveOwnersAsync(_connectionString, cancellationToken);
        var start = _ownerCursor is { } cursor ? owners.ToList().IndexOf(cursor) + 1 : 0;
        var page = await ReadOwnerPageAsync(owners, start, cancellationToken);
        if (page.Count == 0 && _ownerCursor is not null)
            page = await ReadOwnerPageAsync(owners, 0, cancellationToken);
        _ownerCursor = page.Count < OwnersPerPass ? null : page[^1].Owner;
        return page;
    }

    private async Task<IReadOnlyList<(Guid Owner, ProviderConfig Provider, byte[] Fingerprint)>> ReadOwnerPageAsync(
        IReadOnlyList<Guid> owners, int start, CancellationToken cancellationToken)
    {
        var page = new List<(Guid, ProviderConfig, byte[])>();
        for (var index = start; index < owners.Count && page.Count < OwnersPerPass; index++)
            page.AddRange(await ReadDefaultProviderAsync(owners[index], cancellationToken));
        return page;
    }

    private async Task<IReadOnlyList<(Guid Owner, ProviderConfig Provider, byte[] Fingerprint)>> ReadDefaultProviderAsync(
        Guid ownerUserId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model, p.request_timeout_seconds,
                   p.enabled, p.display_order, p.embedding_dimensions, p.configuration::text, p.embedding_space_generation,
                   harness_embedding_profile_fingerprint(p)
            FROM provider_defaults d
            JOIN providers p ON p.id=d.default_embedding_provider_id AND p.owner_user_id IS NULL
            WHERE p.enabled AND p.embedding_dimensions IS NOT NULL
              AND d.owner_user_id IS NULL
              -- An owner with nothing indexed or queued has no vectors to protect;
              -- its first failing index attempt requests verification instead.
              AND (EXISTS (SELECT 1 FROM agent_memories am WHERE am.owner_user_id=@owner)
                OR EXISTS (SELECT 1 FROM memory_index_jobs job WHERE job.owner_user_id=@owner));
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var providers = new List<(Guid, ProviderConfig, byte[])>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var provider = ProviderConfig.Read(reader);
            var fingerprint = reader.GetFieldValue<byte[]>(12);
            // Both formulas must agree or index writes could never commit.
            if (!fingerprint.AsSpan().SequenceEqual(EmbeddingIndexProfile.Fingerprint(provider)))
                throw new InvalidOperationException(
                    $"Embedding index fingerprint formulas disagree for provider {provider.Id:D}.");
            providers.Add((ownerUserId, provider, fingerprint));
        }
        return providers;
    }

    private async Task<IReadOnlyList<(Guid SourceId, string Content)>> ReadSamplesAsync(
        Guid ownerUserId, byte[] fingerprint, int dimensions, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT am.source_message_id, am.content
            FROM agent_memories am
            WHERE am.owner_user_id=@owner AND am.embedding_provider_fingerprint=@fingerprint
              AND am.embedding_dimensions=@dimensions AND octet_length(am.content)<=@max_bytes
              AND NOT EXISTS (SELECT 1 FROM agent_memory_embedding_chunks chunk
                              WHERE chunk.source_message_id=am.source_message_id)
            ORDER BY am.embedded_at DESC, am.source_message_id
            LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
        command.Parameters.AddWithValue("dimensions", dimensions);
        command.Parameters.AddWithValue("max_bytes", MaxSampleBytes);
        command.Parameters.AddWithValue("limit", SampleCount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var samples = new List<(Guid, string)>();
        while (await reader.ReadAsync(cancellationToken)) samples.Add((reader.GetGuid(0), reader.GetString(1)));
        return samples;
    }

    private async Task<IReadOnlyList<double>> CompareAsync(
        Guid ownerUserId, byte[] fingerprint, int dimensions, IReadOnlyList<(Guid SourceId, float[] Vector)> fresh,
        CancellationToken cancellationToken)
    {
        // Sources re-embedded or retired since sampling simply drop out of the comparison.
        const string sql = """
            SELECT 1 - (am.embedding OPERATOR(public.<=>) sample.embedding::public.vector)
            FROM unnest(@sources, @embeddings) AS sample(source_message_id, embedding)
            JOIN agent_memories am ON am.source_message_id=sample.source_message_id AND am.owner_user_id=@owner
             AND am.embedding_provider_fingerprint=@fingerprint AND am.embedding_dimensions=@dimensions
            ORDER BY sample.source_message_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("sources", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            fresh.Select(sample => sample.SourceId).ToArray());
        command.Parameters.AddWithValue("embeddings", NpgsqlDbType.Array | NpgsqlDbType.Text,
            fresh.Select(sample => MemoryStore.ToVectorLiteral(sample.Vector)).ToArray());
        command.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
        command.Parameters.AddWithValue("dimensions", dimensions);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var similarities = new List<double>(fresh.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            // A zero vector has no direction; it cannot vouch for either verdict.
            if (!reader.IsDBNull(0) && reader.GetDouble(0) is var similarity && double.IsFinite(similarity))
                similarities.Add(similarity);
        }
        return similarities;
    }

    // The one transition of the shared generation. It takes the instance registry lock every shared-provider edit
    // takes, and applies only while the record still has the verified fingerprint and remains the default. A vector
    // commit holds the row in share mode and rechecks the fingerprint (EmbeddingIndexProfile.LockCurrentAsync), so a
    // commit overlapping this one either precedes it, and is rebuilt, or is rejected as stale.
    private async Task<int?> AdoptAsync(
        ProviderConfig provider, byte[] fingerprint, int dimensions, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var registryLock = new NpgsqlCommand(
            "SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction))
            await registryLock.ExecuteScalarAsync(cancellationToken);
        await using var update = new NpgsqlCommand("""
            UPDATE providers p
            SET embedding_space_generation=p.embedding_space_generation+1,
                embedding_dimensions=@dimensions,
                configuration=CASE WHEN p.configuration ? 'embeddingDimensions'
                    THEN p.configuration || jsonb_build_object('embeddingDimensions', @dimensions)
                    ELSE p.configuration END
            FROM provider_defaults d
            WHERE p.id=@provider AND p.owner_user_id IS NULL AND p.enabled
              AND d.owner_user_id IS NULL AND d.default_embedding_provider_id=p.id
              AND harness_embedding_profile_fingerprint(p)=@fingerprint
            RETURNING p.embedding_space_generation;
            """, connection, transaction);
        update.Parameters.AddWithValue("provider", provider.Id);
        update.Parameters.AddWithValue("dimensions", dimensions);
        update.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Bytea, fingerprint);
        var generation = await update.ExecuteScalarAsync(cancellationToken) as int?;
        await transaction.CommitAsync(cancellationToken);
        return generation;
    }
}
