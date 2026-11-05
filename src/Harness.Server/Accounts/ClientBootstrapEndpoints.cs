using Npgsql;

/// <summary>
/// The safe projection every signed-in section loads instead of administrative routes (spec 17.1, 18):
/// the instance's identity, what chat's context estimate depends on, the installed language packs, public
/// HTTPS and root-transition facts, and how far the caller's own devices have followed a transition. It
/// carries no credential, private path, raw provider configuration or another owner's device details.
/// </summary>
internal static class ClientBootstrapEndpoints
{
    private static readonly TimeSpan HttpsStatusBound = TimeSpan.FromSeconds(3);

    // Cookies stay: this entry is not a sign-out, and the session cookie never held another account's data.
    internal const string UpgradeClearSiteData = "\"cache\", \"storage\"";
    internal const int UpgradeGeneration = 1;

    internal sealed record ContextSettingsView(long Revision, string GoalLedgerMode);
    internal sealed record LanguagePackView(string Id, string Language);
    internal sealed record RootView(int Generation, string Sha256);
    internal sealed record TrustView(
        int Generation, string Phase, int? TransitionGeneration, DateTimeOffset? TransitionCutoverAt, DateTimeOffset? RootNotAfter,
        IReadOnlyList<int> DownloadableGenerations, string? Failure);
    internal sealed record HttpsView(string? Hostname, string? HttpsUrl, TrustView? Trust, IReadOnlyList<RootView> Roots);
    internal sealed record DevicesView(int Registered, int OnTransitionRoot);
    /// <summary>Whether Chat can start: a usable default the caller may use, and whether a shared service offers one. Never a credential or endpoint.</summary>
    internal sealed record ProvidersView(Guid? DefaultChatProviderId, string? DefaultChatProviderScope, bool DefaultChatEnabled, bool SharedChatAvailable);

    internal static IEndpointRouteBuilder MapClientBootstrap(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/client/bootstrap", GetAsync);
        // Spec 17.3: the network-fetched entry that retires what a single-owner client cached, before any account is
        // admitted. It reads no session, and a browser that ignores the header (no secure context) loses nothing else.
        app.MapGet("/api/client/upgrade", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            response.Headers["Clear-Site-Data"] = UpgradeClearSiteData;
            return Results.Ok(new { retired = UpgradeGeneration });
        }).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        return app;
    }

    private static async Task<IResult> GetAsync(
        CurrentIdentity identity, IConfiguration configuration, IRuntimeSettingsStore settings, GoalLedgerSettings goalLedger,
        LanguagePackManager languagePacks, IHttpsAutomation https, CompanionTrustView trust, CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var current = await settings.GetAsync(cancellationToken);
        var roots = (trust.Document?.Generations ?? [])
            .OrderBy(item => item.Generation)
            .Select(item => new RootView(item.Generation, TrustBundleDocument.RootFingerprint(item.RootPem)))
            .ToArray();
        // Every sign-in waits for this response, so it never waits out a slow dependency: language packs report what
        // is installed so far, and HTTPS facts are simply absent when the cluster does not answer in time.
        HttpsView? httpsView = null;
        using var httpsBound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        httpsBound.CancelAfter(HttpsStatusBound);
        try
        {
            httpsView = ProjectHttps(await https.GetStatusAsync(httpsBound.Token), roots, identity.User.Role == AccountRoles.Administrator);
        }
        catch (HttpsAutomationUnavailableException)
        {
            // Nothing to announce without the status; Settings reports this read's failure to an Administrator.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The same, for a status read that outlasted its bound.
        }
        return Results.Ok(new
        {
            instanceId = await ReadInstanceIdAsync(connectionString, cancellationToken),
            contextSettings = new ContextSettingsView(current.Revision, goalLedger.Resolve(current).WireMode),
            languagePacks = languagePacks.Catalog.Packs
                .Where(pack => languagePacks.Installed.Any(installed => installed.Id == pack.Manifest.Id))
                .Select(pack => new LanguagePackView(pack.Manifest.Id, pack.Manifest.Language))
                .OrderBy(pack => pack.Id, StringComparer.Ordinal)
                .ToArray(),
            https = httpsView,
            devices = await ReadOwnDevicesAsync(connectionString, identity.User.Id, httpsView?.Trust?.TransitionGeneration, cancellationToken),
            providers = await ReadProvidersAsync(connectionString, identity.User.Id, cancellationToken)
        });
    }

    // The whole administrative status stays behind /api/https: addresses, certificates and rotator state are not here,
    // and a blocked transition's reason, which can name internals, reaches only an Administrator.
    internal static HttpsView ProjectHttps(HttpsAutomationStatus status, IReadOnlyList<RootView> roots, bool administrator) => new(
        status.Hostname,
        status.HttpsUrl,
        status.Trust is not { } trust ? null : new TrustView(
            trust.Generation, trust.Phase, trust.TransitionGeneration, trust.TransitionCutoverAt, trust.RootNotAfter,
            trust.DownloadableGenerations, administrator ? trust.Failure : null),
        roots);

    private static async Task<Guid> ReadInstanceIdAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT instance_id FROM harness_instance", connection);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The Harness instance record is missing."));
    }

    private static async Task<ProvidersView> ReadProvidersAsync(string connectionString, Guid owner, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT p.id, p.owner_user_id IS NULL, p.enabled,
                   EXISTS (SELECT 1 FROM provider_defaults d JOIN providers shared ON shared.id=d.default_chat_provider_id
                       WHERE d.owner_user_id IS NULL AND shared.enabled)
            FROM (SELECT 1) one
            LEFT JOIN providers p ON p.id=harness_effective_chat_provider(@owner) AND (p.owner_user_id IS NULL OR p.owner_user_id=@owner)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.IsDBNull(0)
            ? new(null, null, false, reader.GetBoolean(3))
            : new(reader.GetGuid(0), reader.GetBoolean(1) ? ProviderScope.Instance : ProviderScope.Personal, reader.GetBoolean(2), reader.GetBoolean(3));
    }

    private static async Task<DevicesView> ReadOwnDevicesAsync(
        string connectionString, Guid owner, int? transitionGeneration, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)::int, count(*) FILTER (WHERE trust_generation_ack >= @generation OR successor_root_ack >= @generation)::int
            FROM companion_devices WHERE owner_user_id = @owner AND state = 'active' AND registered_at IS NOT NULL
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add(new NpgsqlParameter<int?>("generation", NpgsqlTypes.NpgsqlDbType.Integer) { TypedValue = transitionGeneration });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new DevicesView(reader.GetInt32(0), reader.GetInt32(1));
    }
}
