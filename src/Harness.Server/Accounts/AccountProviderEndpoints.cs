using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>What the owner's last explicit refresh learned about one native account; never a credential (spec 9.2.4).</summary>
internal sealed record NativeProviderStatus(
    bool? Authenticated, string? AccountType, string? DisplayIdentifier, string? PlanType,
    IReadOnlyList<NativeProviderModel> Models, bool RefreshFailed, DateTimeOffset? VerifiedAt)
{
    internal static readonly NativeProviderStatus Unknown = new(null, null, null, null, [], false, null);
}

internal sealed record NativeProviderModel(
    string Id, string? DisplayName, int? ContextMaximum, IReadOnlyList<string>? InputModalities,
    IReadOnlyList<string>? SupportedReasoningEfforts, string? DefaultReasoningEffort, bool? IsDefault)
{
    internal static NativeProviderModel From(ProviderModel model) => new(
        model.Id, model.DisplayName, model.ContextMaximum, model.InputModalities,
        model.SupportedReasoningEfforts, model.DefaultReasoningEffort, model.IsDefault);

    internal ProviderModel ToProviderModel() => new(
        Id, ContextMaximum, DisplayName: DisplayName, InputModalities: InputModalities,
        SupportedReasoningEfforts: SupportedReasoningEfforts, DefaultReasoningEffort: DefaultReasoningEffort, IsDefault: IsDefault);
}

/// <summary>
/// Owner-scoped last-known native metadata. Passive reads come from here and start no process, so polling or opening a
/// page never wakes an owner's runtime; only an explicit refresh or real inference reaches the native client.
/// </summary>
internal sealed class NativeProviderStatusStore(IConfiguration configuration)
{
    internal const int MaximumModels = 100;
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    internal async Task<NativeProviderStatus> ReadAsync(Guid owner, string kind, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT authenticated, account_type, display_identifier, plan_type, models::text, refresh_failed, verified_at
            FROM native_provider_status WHERE owner_user_id=@owner AND kind=@kind
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return NativeProviderStatus.Unknown;
        return new(
            reader.IsDBNull(0) ? null : reader.GetBoolean(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            JsonSerializer.Deserialize<NativeProviderModel[]>(reader.GetString(4), JsonOptions) ?? [],
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero));
    }

    internal async Task WriteAsync(Guid owner, string kind, NativeProviderStatus status, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO native_provider_status (owner_user_id, kind, authenticated, account_type, display_identifier, plan_type, models, refresh_failed, verified_at)
            VALUES (@owner, @kind, @authenticated, @account_type, @display_identifier, @plan_type, @models::jsonb, @failed, @verified)
            ON CONFLICT (owner_user_id, kind) DO UPDATE SET
                authenticated=EXCLUDED.authenticated, account_type=EXCLUDED.account_type, display_identifier=EXCLUDED.display_identifier,
                plan_type=EXCLUDED.plan_type, models=EXCLUDED.models, refresh_failed=EXCLUDED.refresh_failed, verified_at=EXCLUDED.verified_at
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.Add(new NpgsqlParameter("authenticated", NpgsqlDbType.Boolean) { Value = (object?)status.Authenticated ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("account_type", NpgsqlDbType.Text) { Value = (object?)Bound(status.AccountType, 100) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("display_identifier", NpgsqlDbType.Text) { Value = (object?)Bound(status.DisplayIdentifier, 320) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("plan_type", NpgsqlDbType.Text) { Value = (object?)Bound(status.PlanType, 100) ?? DBNull.Value });
        command.Parameters.AddWithValue("models", JsonSerializer.Serialize(status.Models.Take(MaximumModels), JsonOptions));
        command.Parameters.AddWithValue("failed", status.RefreshFailed);
        command.Parameters.Add(new NpgsqlParameter("verified", NpgsqlDbType.TimestampTz) { Value = (object?)status.VerifiedAt ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? Bound(string? value, int limit) => value is { Length: > 0 } && value.Length > limit ? value[..limit] : value;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

/// <summary>Account → Providers (spec 9.1): Codex and Claude Code only, for the signed-in owner, whatever their role.</summary>
internal static class AccountProviderEndpoints
{
    private static readonly string[] NativeKinds = [ProviderTypes.Codex, ProviderTypes.ClaudeCode];

    internal sealed record ConfigurationView(Guid Id, string Name, string Model, int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, JsonElement Configuration, bool IsPersonalDefaultChat);
    internal sealed record StatusView(string State, string? AccountType, string? DisplayIdentifier, string? PlanType, bool RefreshFailed, DateTimeOffset? VerifiedAt);
    internal sealed record KindView(string Kind, string DisplayName, StatusView Status, IReadOnlyList<NativeProviderModel> Models, IReadOnlyList<ConfigurationView> Configurations);
    internal sealed record ChatOptionView(Guid Id, string Name, string Type, string Model, string Scope);
    internal sealed record DefaultChatView(Guid? PersonalProviderId, ChatOptionView? InstanceDefault, IReadOnlyList<ChatOptionView> Options);

    internal static IEndpointRouteBuilder MapAccountProviders(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/account/providers", GetAsync);
        app.MapPost("/api/account/providers/{kind}/refresh", RefreshAsync);
        return app;
    }

    private static async Task<IResult> GetAsync(
        IConfiguration configuration, CurrentIdentity identity, NativeProviderStatusStore statuses,
        ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken) =>
        Results.Ok(await ReadAsync(configuration, identity.User.Id, statuses, plugins, cancellationToken));

    // Deliberately last-known only: this is what the Account page polls, and it wakes nothing.
    private static async Task<object> ReadAsync(
        IConfiguration configuration, Guid owner, NativeProviderStatusStore statuses, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var rows = new List<(string Type, ConfigurationView View)>();
        var options = new List<ChatOptionView>();
        Guid? personal = null;
        Guid? instanceDefault = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT p.id, p.owner_user_id IS NULL, p.name, p.type, p.model, p.request_timeout_seconds, p.enabled, p.display_order, p.configuration::text
                FROM providers p
                WHERE (p.owner_user_id=@owner OR (p.owner_user_id IS NULL AND p.enabled)) AND p.retiring_at IS NULL
                ORDER BY p.owner_user_id IS NOT NULL, p.display_order, p.id;
                SELECT (SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner),
                       (SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL);
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var (id, shared, name, type, model) = (reader.GetGuid(0), reader.GetBoolean(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
                if (reader.GetBoolean(6) && plugins.TryGet(type, out var descriptor) && descriptor.Supports(ProviderPurpose.Chat))
                    options.Add(new(id, name, type, model, shared ? ProviderScope.Instance : ProviderScope.Personal));
                if (!shared)
                    rows.Add((type, new(id, name, model, reader.GetInt32(5), reader.GetBoolean(6), reader.GetInt32(7), ProviderConfiguration.Parse(reader.GetString(8)), false)));
            }
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            personal = reader.IsDBNull(0) ? null : reader.GetGuid(0);
            instanceDefault = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        }
        var kinds = new List<KindView>();
        foreach (var kind in NativeKinds)
        {
            var status = await statuses.ReadAsync(owner, kind, cancellationToken);
            kinds.Add(new(kind, plugins.TryGet(kind, out var descriptor) ? descriptor.DisplayName : kind,
                new(status.Authenticated switch { null => "unknown", true => "signed_in", false => "signed_out" },
                    status.AccountType, status.DisplayIdentifier, status.PlanType, status.RefreshFailed, status.VerifiedAt),
                status.Models,
                rows.Where(row => row.Type == kind).Select(row => row.View with { IsPersonalDefaultChat = row.View.Id == personal }).ToArray()));
        }
        return new { kinds, defaultChat = new DefaultChatView(personal, options.FirstOrDefault(option => option.Id == instanceDefault), options) };
    }

    // The explicit live check: the one passive-free route here, and it keeps what the last good refresh learned on failure.
    private static async Task<IResult> RefreshAsync(
        string kind, IConfiguration configuration, CurrentIdentity identity, NativeProviderStatusStore statuses,
        ProviderAdapterCatalog adapters, ProviderPluginDescriptorCatalog plugins, IProviderRegistryReader registry, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!ProviderScope.IsNative(kind)) return Results.NotFound();
        var owner = identity.User.Id;
        var previous = await statuses.ReadAsync(owner, kind, cancellationToken);
        var next = previous;
        try
        {
            if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(kind, out var authentication))
                return Results.NotFound();
            var status = ProviderResultContract.Validate(await authentication!.GetAuthenticationStatusAsync(cancellationToken));
            next = new(status.Authenticated, status.AccountType, status.DisplayIdentifier, status.PlanType, previous.Models, false, clock.GetUtcNow());
            if (status.Authenticated && await ReadOwnConfigurationAsync(configuration, owner, kind, cancellationToken) is { } own
                && await registry.GetAsync(owner, own, cancellationToken) is { } provider)
            {
                var models = await adapters.ListModelsAsync(provider, cancellationToken);
                next = next with { Models = models.Take(NativeProviderStatusStore.MaximumModels).Select(NativeProviderModel.From).ToArray() };
            }
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            next = previous with { RefreshFailed = true };
        }
        await statuses.WriteAsync(owner, kind, next, cancellationToken);
        return Results.Ok(await ReadAsync(configuration, owner, statuses, plugins, cancellationToken));
    }

    private static async Task<Guid?> ReadOwnConfigurationAsync(IConfiguration configuration, Guid owner, string kind, CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id FROM providers WHERE owner_user_id=@owner AND type=@kind AND enabled ORDER BY display_order, id LIMIT 1
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}
