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

    internal sealed record ContextSettingsView(long Revision, string GoalLedgerMode);
    internal sealed record LanguagePackView(string Id, string Language);
    internal sealed record RootView(int Generation, string Sha256);
    internal sealed record TrustView(
        int Generation, string Phase, int? TransitionGeneration, DateTimeOffset? TransitionCutoverAt, DateTimeOffset? RootNotAfter,
        IReadOnlyList<int> DownloadableGenerations, string? Failure);
    internal sealed record HttpsView(string? Hostname, string? HttpsUrl, TrustView? Trust, IReadOnlyList<RootView> Roots);
    internal sealed record DevicesView(int Registered, int OnTransitionRoot);

    internal static IEndpointRouteBuilder MapClientBootstrap(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/client/bootstrap", GetAsync);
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
            devices = await ReadOwnDevicesAsync(connectionString, identity.User.Id, httpsView?.Trust?.TransitionGeneration, cancellationToken)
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
