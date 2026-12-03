using Npgsql;
using System.Text.Json;

internal interface ICodexProviderReconciler
{
    // Native discovery has finished before the registry transaction begins.
    Task ReconcileAsync(
        Guid ownerUserId,
        NativeAccountMetadata observation,
        CancellationToken cancellationToken = default);
}

internal sealed class CodexProviderReconciler(IConfiguration configuration) : ICodexProviderReconciler
{
    internal const string ManagedProviderName = "Codex subscription";
    internal const int ManagedProviderTimeoutSeconds = 120;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task ReconcileAsync(
        Guid ownerUserId,
        NativeAccountMetadata observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.CatalogAuthGeneration is not { } generation || observation.CatalogVerifiedAt is not { } at)
            return;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;

        // The owner row is the registry mutex shared with ordinary provider mutations.
        await using (var ownerLock = new NpgsqlCommand(
                         "SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", ownerUserId);
            if (await ownerLock.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("The provider owner does not exist.");
        }

        // The verified snapshot can change before this request takes the owner
        // lock. Hold the exact current catalog until the preset update commits.
        await using var catalog = new NpgsqlCommand("""
            SELECT models::text FROM native_provider_metadata
            WHERE owner_user_id=@owner AND native_kind=@kind AND authenticated AND NOT auth_unresolved AND NOT refresh_failed
                AND auth_generation=@generation AND catalog_auth_generation=@generation AND catalog_verified_at=@at
                AND catalog_image IS NOT DISTINCT FROM @image
            FOR SHARE;
            """, connection, transaction);
        catalog.Parameters.AddWithValue("owner", ownerUserId);
        catalog.Parameters.AddWithValue("kind", ProviderTypes.Codex);
        catalog.Parameters.AddWithValue("generation", generation);
        catalog.Parameters.AddWithValue("at", at);
        catalog.Parameters.Add(new NpgsqlParameter<string?>("image", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = observation.CatalogImage });
        if (await catalog.ExecuteScalarAsync(cancellationToken) is not string storedCatalog
            || JsonSerializer.Deserialize<ProviderModel[]>(storedCatalog, NativeBridgeJson.Options) is not { Length: > 0 } visibleModels)
            return;
        var preferredModel = visibleModels.FirstOrDefault(model => model.IsDefault == true) ?? visibleModels[0];
        var availableIds = visibleModels.Select(model => model.Id).ToHashSet(StringComparer.Ordinal);

        Guid providerId;
        string? existingModel = null;
        bool existingEnabled = false;
        const string existingSql = """
            SELECT id, model, enabled
            FROM providers
            WHERE owner_user_id=@owner AND type=@type
            ORDER BY display_order, id
            LIMIT 1;
            """;
        await using (var existing = new NpgsqlCommand(existingSql, connection, transaction))
        {
            existing.Parameters.AddWithValue("owner", ownerUserId);
            existing.Parameters.AddWithValue("type", ProviderTypes.Codex);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                providerId = reader.GetGuid(0);
                existingModel = reader.GetString(1);
                existingEnabled = reader.GetBoolean(2);
            }
            else
            {
                providerId = Guid.Empty;
            }
        }

        if (providerId == Guid.Empty)
        {
            providerId = Guid.NewGuid();
            const string insertSql = """
                INSERT INTO providers (
                    id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order, embedding_dimensions)
                VALUES (
                    @id, @owner, @name, @type, NULL, @model,
                    @timeout, TRUE,
                    (SELECT count(*)::integer FROM providers WHERE owner_user_id=@owner), NULL);
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("id", providerId);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("name", ManagedProviderName);
            insert.Parameters.AddWithValue("type", ProviderTypes.Codex);
            insert.Parameters.AddWithValue("model", preferredModel.Id);
            insert.Parameters.AddWithValue("timeout", ManagedProviderTimeoutSeconds);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (!existingEnabled || !availableIds.Contains(existingModel!))
        {
            const string updateSql = """
                UPDATE providers
                SET model=@model, enabled=TRUE
                WHERE id=@id AND owner_user_id=@owner;
                """;
            await using var update = new NpgsqlCommand(updateSql, connection, transaction);
            update.Parameters.AddWithValue("id", providerId);
            update.Parameters.AddWithValue("owner", ownerUserId);
            update.Parameters.AddWithValue(
                "model", availableIds.Contains(existingModel!) ? existingModel! : preferredModel.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        // An owner with no usable default becomes usable for chat. A personal preference, an
        // instance default and every conversation selection are intentionally untouched.
        const string defaultSql = """
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id)
            SELECT @owner, @provider WHERE harness_effective_chat_provider(@owner) IS NULL
            ON CONFLICT (owner_user_id) DO NOTHING;
            """;
        await using (var defaults = new NpgsqlCommand(defaultSql, connection, transaction))
        {
            defaults.Parameters.AddWithValue("owner", ownerUserId);
            defaults.Parameters.AddWithValue("provider", providerId);
            await defaults.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}

internal sealed class CodexAuthenticationReconciler(
    ICodexProviderReconciler reconciler,
    CodexWorkerProviderAdapter adapter) : IProviderAuthenticationReconciler
{
    public string ProviderType => ProviderTypes.Codex;

    public async Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        // Sign-in and explicit refresh publish their observations before calling
        // this reconciler. Missing catalog data must not relaunch the worker or
        // turn a successful sign-in into a sign-in failure.
        var (known, models) = await adapter.ReadLastKnownAsync(ownerUserId, cancellationToken);
        if (known is { RefreshFailed: false } && models is not null)
            await reconciler.ReconcileAsync(ownerUserId, known, cancellationToken);
    }
}
