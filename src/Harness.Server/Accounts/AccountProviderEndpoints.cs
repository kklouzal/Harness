using System.Text.Json;
using Npgsql;

/// <summary>Account → Providers (spec 9.1): Codex and Claude Code only, for the signed-in owner, whatever their role.</summary>
internal static class AccountProviderEndpoints
{
    internal sealed record ConfigurationView(Guid Id, string Name, string Model, int RequestTimeoutSeconds, bool Enabled, int DisplayOrder, JsonElement Configuration, bool IsPersonalDefaultChat);
    internal sealed record StatusView(string State, string? AccountType, string? DisplayIdentifier, string? PlanType, bool RefreshFailed, DateTimeOffset? VerifiedAt);
    internal sealed record KindView(string Kind, string DisplayName, StatusView Status, IReadOnlyList<ProviderModel> Models, IReadOnlyList<ConfigurationView> Configurations);
    internal sealed record ChatOptionView(Guid Id, string Name, string Type, string Model, string Scope);
    /// <param name="PersonalUnavailable">
    /// The personal preference when it cannot start a conversation and so is not among <paramref name="Options"/>: a shared
    /// service an Administrator disabled or set to another use after it was chosen. New conversations still take it
    /// (harness_effective_chat_provider) and are refused, so the page must show it and let the person choose again.
    /// </param>
    internal sealed record DefaultChatView(Guid? PersonalProviderId, ChatOptionView? InstanceDefault, IReadOnlyList<ChatOptionView> Options,
        ChatOptionView? PersonalUnavailable = null);

    internal static IEndpointRouteBuilder MapAccountProviders(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/account/providers", GetAsync).AddEndpointFilter(NoStore);
        app.MapPost("/api/account/providers/{kind}/refresh", RefreshAsync).AddEndpointFilter(NoStore);
        // Erasing established credentials needs a recently confirmed password, for every role alike (spec 9.2.3).
        app.MapPost("/api/account/providers/{kind}/erase", EraseAsync).AddEndpointFilter(NoStore).WithMetadata(new RequireFreshAuthenticationAttribute());
        return app;
    }

    // These answers carry account identifiers.
    private static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }

    private static async Task<IResult> GetAsync(
        IConfiguration configuration, CurrentIdentity identity, IEnumerable<NativeWorkerProviderAdapter> natives,
        ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken) =>
        Results.Ok(await ReadAsync(configuration, identity.User.Id, natives, plugins, cancellationToken));

    // Deliberately last-known only: this is what the Account page polls, and it wakes nothing.
    private static async Task<object> ReadAsync(
        IConfiguration configuration, Guid owner, IEnumerable<NativeWorkerProviderAdapter> natives, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        var rows = new List<(string Type, ConfigurationView View)>();
        var options = new List<ChatOptionView>();
        Guid? personal = null;
        Guid? instanceDefault = null;
        ChatOptionView? preferred = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT p.id, p.owner_user_id IS NULL, p.name, p.type, p.model, p.request_timeout_seconds, p.enabled, p.display_order, p.configuration::text
                FROM providers p
                WHERE (p.owner_user_id=@owner OR (p.owner_user_id IS NULL AND p.enabled)) AND p.retiring_at IS NULL
                ORDER BY p.owner_user_id IS NOT NULL, p.display_order, p.id;
                SELECT (SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner),
                       (SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL);
                -- The preference's own row whatever its state; a retiring one no longer counts (harness_effective_chat_provider).
                SELECT p.id, p.owner_user_id IS NULL, p.name, p.type, p.model
                FROM provider_defaults d JOIN providers p ON p.id=d.default_chat_provider_id
                WHERE d.owner_user_id=@owner AND p.retiring_at IS NULL AND (p.owner_user_id=@owner OR p.owner_user_id IS NULL);
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var (id, shared, name, type, model) = (reader.GetGuid(0), reader.GetBoolean(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
                if (reader.GetBoolean(6) && plugins.TryGet(type, out var descriptor) && descriptor.Supports(ProviderPurpose.Chat, ProviderUsage.Read(reader.GetString(8))))
                    options.Add(new(id, name, type, model, shared ? ProviderScope.Instance : ProviderScope.Personal));
                if (!shared)
                    rows.Add((type, new(id, name, model, reader.GetInt32(5), reader.GetBoolean(6), reader.GetInt32(7), ProviderConfiguration.Parse(reader.GetString(8)), false)));
            }
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            personal = reader.IsDBNull(0) ? null : reader.GetGuid(0);
            instanceDefault = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            await reader.NextResultAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                preferred = new(reader.GetGuid(0), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetBoolean(1) ? ProviderScope.Instance : ProviderScope.Personal);
        }
        var kinds = new List<KindView>();
        foreach (var native in natives)
        {
            var kind = native.ProviderType;
            var (known, models) = await native.ReadLastKnownAsync(owner, cancellationToken);
            // An unresolved sign-in needs a sign-in too: only a new one continues from it.
            var state = NativeAccountMetadata.StatusOf(known);
            kinds.Add(new(kind, plugins.TryGet(kind, out var descriptor) ? descriptor.DisplayName : kind,
                new(state, known?.AccountType, known?.DisplayIdentifier, known?.PlanType, known?.RefreshFailed == true, known?.AccountVerifiedAt),
                models ?? [],
                rows.Where(row => row.Type == kind).Select(row => row.View with { IsPersonalDefaultChat = row.View.Id == personal }).ToArray()));
        }
        return new
        {
            kinds,
            defaultChat = new DefaultChatView(personal, options.FirstOrDefault(option => option.Id == instanceDefault), options,
                preferred is not null && options.All(option => option.Id != preferred.Id) ? preferred : null)
        };
    }

    private static IResult UnknownKind() =>
        Results.NotFound(new { error = "There is no personal provider of this kind. The kinds are the ones Account → Providers lists." });

    private static ProviderAuthenticationActor Actor(HttpContext context, CurrentIdentity identity) => new(
        identity.User.Id, (context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null)?.SessionId);

    // The owner's explicit live check, the one route here that may start their runtime: a POST, since no GET ever may.
    // A failure keeps what the last good check learned and says it may be out of date.
    private static async Task<IResult> RefreshAsync(
        string kind, IConfiguration configuration, CurrentIdentity identity, IEnumerable<NativeWorkerProviderAdapter> natives,
        ProviderAuthenticationReconcilerCatalog reconcilers, ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        if (natives.FirstOrDefault(native => native.ProviderType == kind) is not { } adapter) return UnknownKind();
        var owner = identity.User.Id;
        ProviderLiveRefresh? live = null;
        try
        {
            live = await adapter.RefreshOwnerAsync(owner, cancellationToken);
            if (live is { Authentication: { Authenticated: true, Unresolved: false }, Models: not null })
                await reconcilers.ReconcileAsync(kind, owner, cancellationToken);
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            if (live?.Authentication.VerifiedAt is { } verifiedAt)
                await adapter.MarkRefreshFailedAsync(owner, cancellationToken, verifiedAt);
        }
        return Results.Ok(await ReadAsync(configuration, owner, natives, plugins, cancellationToken));
    }

    // Owner only, whatever the caller's role: it acts on the caller's own account and takes no account argument.
    private static async Task<IResult> EraseAsync(
        string kind, HttpContext context, IConfiguration configuration, CurrentIdentity identity, IEnumerable<NativeWorkerProviderAdapter> natives,
        ProviderPluginDescriptorCatalog plugins, CancellationToken cancellationToken)
    {
        if (natives.FirstOrDefault(native => native.ProviderType == kind) is not { } adapter) return UnknownKind();
        try { await adapter.EraseAccountAsync(Actor(context, identity), cancellationToken); }
        catch (ProviderAuthenticationCapacityException)
        {
            return Results.Json(new { error = "This account is in use. Wait for its work or sign-in to finish, then try again." }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            return Results.Json(new { error = "The account could not be erased right now." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        return Results.Ok(await ReadAsync(configuration, identity.User.Id, natives, plugins, cancellationToken));
    }
}
