internal static class ProviderAuthenticationEndpoints
{
    internal const int MaxPollWaitSeconds = 25;
    internal const int SuggestedPollIntervalSeconds = 2;

    internal static IEndpointRouteBuilder MapProviderAuthentication(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/provider-plugins/{providerType}/authentication", ReadAsync);
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/login", StartAsync);
        endpoints.MapGet("/api/provider-plugins/{providerType}/authentication/login/{loginId}", PollAsync);
        return endpoints;
    }

    private static async Task<IResult> ReadAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            var status = ProviderResultContract.Validate(
                await authentication!.GetAuthenticationStatusAsync(cancellationToken));
            if (status.Authenticated)
                await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            return Results.Ok(new
            {
                authenticated = status.Authenticated,
                accountType = status.AccountType,
                displayIdentifier = status.DisplayIdentifier,
                planType = status.PlanType
            });
        }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> StartAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            var challenge = ProviderResultContract.Validate(
                await authentication!.StartAuthenticationAsync(cancellationToken),
                timeProvider.GetUtcNow());
            return Results.Json(new
            {
                challenge.LoginId,
                challenge.VerificationUrl,
                challenge.UserCode,
                challenge.ExpiresAt,
                maxWaitSeconds = MaxPollWaitSeconds,
                pollIntervalSeconds = SuggestedPollIntervalSeconds
            }, statusCode: StatusCodes.Status201Created);
        }
        catch (ProviderAuthenticationCapacityException)
        {
            return Results.Json(new { error = "Too many provider authentication sessions are active." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> PollAsync(
        string providerType,
        string loginId,
        int? waitSeconds,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        if (string.IsNullOrWhiteSpace(loginId)) return Results.NotFound();
        var boundedWait = waitSeconds ?? 0;
        if (boundedWait is < 0 or > MaxPollWaitSeconds)
            return Results.BadRequest(new { error = $"waitSeconds must be from 0 to {MaxPollWaitSeconds}." });
        try
        {
            var completion = ProviderResultContract.Validate(
                await authentication!.PollAuthenticationAsync(
                    loginId, TimeSpan.FromSeconds(boundedWait), cancellationToken));
            if (completion.State == ProviderAuthenticationCompletionState.Succeeded)
            {
                var status = ProviderResultContract.Validate(
                    await authentication.GetAuthenticationStatusAsync(cancellationToken));
                if (!status.Authenticated) return Unavailable();
                await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            }
            return completion.State switch
            {
                ProviderAuthenticationCompletionState.Pending => Results.Ok(new { status = "pending", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Succeeded => Results.Ok(new { status = "succeeded", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Failed => Results.Ok(new { status = "failed", completion.ExpiresAt, error = "Provider authentication was not completed." }),
                ProviderAuthenticationCompletionState.Expired => Results.Json(new { error = "The provider authentication session expired." }, statusCode: StatusCodes.Status410Gone),
                ProviderAuthenticationCompletionState.Unavailable => Unavailable(),
                _ => throw new InvalidOperationException("Unknown provider authentication state.")
            };
        }
        catch (ProviderAuthenticationSessionNotFoundException) { return Results.NotFound(); }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static void PreventCaching(HttpContext context) =>
        context.Response.Headers.CacheControl = "no-store";
    private static IResult Unsupported() => Results.Json(
        new { error = "Provider authentication capability is unsupported." },
        statusCode: StatusCodes.Status404NotFound);
    private static IResult Unavailable() => Results.Json(
        new { error = "Provider authentication is temporarily unavailable." },
        statusCode: StatusCodes.Status503ServiceUnavailable);
    private static bool IsUnavailable(Exception exception) => exception is
        ProviderUnavailableException or ProviderProtocolException
        or Npgsql.NpgsqlException;
}
