using Npgsql;

internal interface ICodexProviderReconciler
{
    Task ReconcileAsync(
        Guid ownerUserId,
        ICodexAccountService accountService,
        CancellationToken cancellationToken = default);
}

internal sealed class CodexProviderReconciler(IConfiguration configuration) : ICodexProviderReconciler
{
    internal const string ManagedProviderName = "Codex subscription";
    internal const int ManagedProviderTimeoutSeconds = 120;
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(30);
    private const int MaxModels = 1_000;
    private const int MaxPages = 32;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task ReconcileAsync(
        Guid ownerUserId,
        ICodexAccountService accountService,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accountService);

        // Model truth is resolved before opening a database transaction so app-server
        // latency can never hold registry locks.
        var visibleModels = await ListVisibleTextModelsAsync(accountService, cancellationToken);
        if (visibleModels.Count == 0)
            throw new CodexAppServerProtocolException("Codex app-server returned no visible text-capable models.");

        var preferredModel = visibleModels.FirstOrDefault(model => model.IsDefault) ?? visibleModels[0];
        var availableIds = visibleModels.Select(model => model.Id).ToHashSet(StringComparer.Ordinal);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The owner row is the registry mutex shared with ordinary provider mutations.
        await using (var ownerLock = new NpgsqlCommand(
                         "SELECT 1 FROM users WHERE id=@owner FOR UPDATE", connection, transaction))
        {
            ownerLock.Parameters.AddWithValue("owner", ownerUserId);
            if (await ownerLock.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("The provider owner does not exist.");
        }

        Guid providerId;
        string? existingModel = null;
        bool existingEnabled = false;
        const string existingSql = """
            SELECT id, model, enabled
            FROM providers
            WHERE owner_user_id=@owner AND type='codex'
            ORDER BY display_order, id
            LIMIT 1;
            """;
        await using (var existing = new NpgsqlCommand(existingSql, connection, transaction))
        {
            existing.Parameters.AddWithValue("owner", ownerUserId);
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
                    @id, @owner, @name, 'codex', NULL, @model,
                    @timeout, TRUE,
                    (SELECT count(*)::integer FROM providers WHERE owner_user_id=@owner), NULL);
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("id", providerId);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("name", ManagedProviderName);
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

        // A registry created without an HTTP bootstrap provider still becomes usable for
        // chat. Existing defaults and conversation selections are intentionally untouched.
        const string defaultSql = """
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id)
            VALUES (@owner, @provider)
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

    private static async Task<IReadOnlyList<CodexAppServerProtocol.Model>> ListVisibleTextModelsAsync(
        ICodexAccountService accountService,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DiscoveryTimeout);
        var models = new List<CodexAppServerProtocol.Model>();
        var modelIds = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        for (var page = 0; page < MaxPages; page++)
        {
            CodexAppServerProtocol.ModelListResponse response;
            try
            {
                response = await accountService.ListModelsAsync(
                    cursor, (uint)(MaxModels - modelIds.Count), false, timeout.Token);
            }
            catch (OperationCanceledException) when (
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Codex model discovery exceeded its configured timeout.");
            }
            if (response.Data is null)
                throw new CodexAppServerProtocolException("Codex app-server returned invalid model metadata.");

            foreach (var model in response.Data)
            {
                if (modelIds.Count >= MaxModels
                    || model is null
                    || string.IsNullOrWhiteSpace(model.Id)
                    || model.InputModalities is null
                    || !modelIds.Add(model.Id))
                    throw new CodexAppServerProtocolException("Codex app-server returned an invalid model catalog.");
                if (!model.Hidden && model.InputModalities.Contains("text", StringComparer.Ordinal))
                    models.Add(model);
            }

            if (response.NextCursor is null) return models;
            if (string.IsNullOrWhiteSpace(response.NextCursor)
                || modelIds.Count >= MaxModels
                || !cursors.Add(response.NextCursor))
                throw new CodexAppServerProtocolException("Codex app-server returned invalid model pagination.");
            cursor = response.NextCursor;
        }

        throw new CodexAppServerProtocolException("Codex app-server model catalog exceeded its page limit.");
    }
}
internal sealed class CodexAuthenticationReconciler(
    ICodexProviderReconciler reconciler,
    ICodexAccountService accountService) : IProviderAuthenticationReconciler
{
    public string ProviderType => ProviderTypes.Codex;

    public Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        reconciler.ReconcileAsync(ownerUserId, accountService, cancellationToken);
}
