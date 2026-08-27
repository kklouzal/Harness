using System.ComponentModel;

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
        IEnumerable<IProviderAuthenticationReconciler> reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            var status = await authentication!.GetAuthenticationStatusAsync(cancellationToken);
            if (status.Authenticated)
                await ReconcileAsync(reconcilers, providerType, identity.User.Id, cancellationToken);
            return Results.Ok(new
            {
                authenticated = status.Authenticated,
                accountType = status.AccountType,
                displayIdentifier = status.DisplayIdentifier,
                planType = status.PlanType,
                usesManagedCredentials = status.UsesManagedCredentials,
                requiresProviderAuthentication = status.RequiresProviderAuthentication
            });
        }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> StartAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            var challenge = await authentication!.StartAuthenticationAsync(cancellationToken);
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
        IEnumerable<IProviderAuthenticationReconciler> reconcilers,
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
            var completion = await authentication!.PollAuthenticationAsync(
                loginId, TimeSpan.FromSeconds(boundedWait), cancellationToken);
            if (completion.State == ProviderAuthenticationCompletionState.Succeeded)
            {
                var status = await authentication.GetAuthenticationStatusAsync(cancellationToken);
                if (!status.Authenticated) return Unavailable();
                await ReconcileAsync(reconcilers, providerType, identity.User.Id, cancellationToken);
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
    private static Task ReconcileAsync(
        IEnumerable<IProviderAuthenticationReconciler> reconcilers,
        string providerType,
        Guid ownerUserId,
        CancellationToken cancellationToken) =>
        reconcilers.SingleOrDefault(item =>
            string.Equals(item.ProviderType, providerType, StringComparison.Ordinal))
            ?.ReconcileAsync(ownerUserId, cancellationToken)
        ?? Task.CompletedTask;
    private static IResult Unsupported() => Results.Json(
        new { error = "Provider authentication capability is unsupported." },
        statusCode: StatusCodes.Status404NotFound);
    private static IResult Unavailable() => Results.Json(
        new { error = "Provider authentication is temporarily unavailable." },
        statusCode: StatusCodes.Status503ServiceUnavailable);
    private static bool IsUnavailable(Exception exception) => exception is
        CodexStartupAdmissionException or CodexAppServerProtocolException
        or IOException or TimeoutException or InvalidOperationException
        or Npgsql.NpgsqlException or Win32Exception;
}
