internal static class GoalLedgerEndpoints
{
    internal static void MapGoalLedger(this WebApplication app)
    {
        app.MapGet("/api/goal-ledger/status", GetStatusAsync).RequireAdministrator();
    }

    private static async Task<IResult> GetStatusAsync(
        GoalLedgerSettings settings,
        IRuntimeSettingsAccessor runtimeSettings,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        settings = settings.Resolve(await runtimeSettings.GetAsync(cancellationToken));
        var provider = await providerRegistry.GetDefaultGoalLedgerAsync(
            currentIdentity.User.Id, cancellationToken);
        var eligible = provider is not null
            && provider.Enabled
            && providerAdapters.TryGetDescriptor(provider.Type, out var descriptor)
            && descriptor.Supports(ProviderPurpose.GoalLedger, provider.UseFor);
        return Results.Ok(new
        {
            mode = settings.WireMode,
            observes = settings.Observes,
            activeForAll = settings.Mode == GoalLedgerRolloutMode.Active,
            canaryOwnerCount = settings.CanaryOwnerIds.Count,
            canaryConversationCount = settings.CanaryConversationIds.Count,
            providerConfigured = provider is not null,
            providerEligible = eligible,
            providerId = provider?.Id,
            providerName = provider?.Name,
            providerModel = provider?.Model
        });
    }
}
