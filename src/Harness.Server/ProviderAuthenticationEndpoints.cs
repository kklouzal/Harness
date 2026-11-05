using System.Text.Json;

internal static class ProviderAuthenticationEndpoints
{
    internal const int MaxPollWaitSeconds = 25;
    internal const int SuggestedPollIntervalSeconds = 2;
    internal const int MaxAuthorizationCodeLength = 4_096;
    internal const int MaxAuthorizationCodeBodyBytes = 16 * 1_024;

    internal static IEndpointRouteBuilder MapProviderAuthentication(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/provider-plugins/{providerType}/authentication", ReadAsync);
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/refresh", RefreshAsync);
        // Starting or replacing a sign-in needs a recently confirmed password, for every role alike (spec 9.2.3).
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/login", StartAsync)
            .WithMetadata(new RequireFreshAuthenticationAttribute());
        endpoints.MapGet("/api/provider-plugins/{providerType}/authentication/login/{loginId}", PollAsync);
        endpoints.MapDelete("/api/provider-plugins/{providerType}/authentication/login/{loginId}", CancelAsync);
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/login/{loginId}/code", SubmitCodeAsync);
        return endpoints;
    }

    private static ProviderAuthenticationActor Actor(HttpContext context, CurrentIdentity identity) => new(
        identity.User.Id, (context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null)?.SessionId);

    private static IResult Status(ProviderAuthenticationStatus status) => Results.Ok(new
    {
        authenticated = status.Authenticated,
        known = status.Known,
        unresolved = status.Unresolved,
        accountType = status.AccountType,
        displayIdentifier = status.DisplayIdentifier,
        planType = status.PlanType,
        verifiedAt = status.VerifiedAt,
        runtimeState = status.RuntimeState
    });

    // Passive: polled by open pages, so it reads what is known and starts nothing (spec 9.2.4).
    private static async Task<IResult> ReadAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            return Status(ProviderResultContract.Validate(
                await authentication!.GetAuthenticationStatusAsync(Actor(context, identity), cancellationToken)));
        }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    // The owner asked for current facts: this may start the owner's runtime.
    private static async Task<IResult> RefreshAsync(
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
                await authentication!.RefreshAuthenticationStatusAsync(Actor(context, identity), cancellationToken));
            if (status.Authenticated)
                await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            return Status(status);
        }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> StartAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        CurrentIdentity identity,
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
                await authentication!.StartAuthenticationAsync(Actor(context, identity), cancellationToken),
                timeProvider.GetUtcNow());
            return Results.Json(new
            {
                challenge.LoginId,
                challenge.VerificationUrl,
                challenge.UserCode,
                challenge.ExpiresAt,
                flowKind = challenge.FlowKind == ProviderAuthenticationFlowKind.DeviceCode
                    ? "deviceCode" : "browserAuthorizationCode",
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
                    Actor(context, identity), loginId, TimeSpan.FromSeconds(boundedWait), cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.RefreshAuthenticationStatusAsync(Actor(context, identity), cancellationToken));
                if (completion.State == ProviderAuthenticationCompletionState.Succeeded && !status.Authenticated)
                    return Unavailable();
                if (status.Authenticated)
                    await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            }
            return completion.State switch
            {
                ProviderAuthenticationCompletionState.Pending => Results.Ok(new { status = "pending", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Succeeded => Results.Ok(new { status = "succeeded", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Failed => Results.Ok(new { status = "failed", completion.ExpiresAt, error = "Provider authentication was not completed." }),
                ProviderAuthenticationCompletionState.Expired => Results.Json(new { status = "expired", completion.ExpiresAt }, statusCode: StatusCodes.Status410Gone),
                ProviderAuthenticationCompletionState.Cancelled => Results.Json(new { status = "cancelled", completion.ExpiresAt }, statusCode: StatusCodes.Status410Gone),
                ProviderAuthenticationCompletionState.Unavailable => Unavailable(),
                _ => throw new InvalidOperationException("Unknown provider authentication state.")
            };
        }
        catch (ProviderAuthenticationSessionNotFoundException) { return Results.NotFound(); }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> CancelAsync(
        string providerType,
        string loginId,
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
        try
        {
            var completion = ProviderResultContract.Validate(
                await authentication!.CancelAuthenticationAsync(Actor(context, identity), loginId, cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.RefreshAuthenticationStatusAsync(Actor(context, identity), cancellationToken));
                if (completion.State == ProviderAuthenticationCompletionState.Succeeded && !status.Authenticated)
                    return Unavailable();
                if (status.Authenticated)
                    await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            }
            return completion.State switch
            {
                ProviderAuthenticationCompletionState.Cancelled => Results.Ok(new { status = "cancelled", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Succeeded => Results.Ok(new { status = "succeeded", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Failed => Results.Ok(new { status = "failed", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Expired => Results.Json(new { status = "expired", completion.ExpiresAt }, statusCode: StatusCodes.Status410Gone),
                _ => Unavailable()
            };
        }
        catch (ProviderAuthenticationSessionNotFoundException) { return Results.NotFound(); }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static async Task<IResult> SubmitCodeAsync(
        string providerType,
        string loginId,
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
        try
        {
            // Bound the retained body even for chunked input; never log or persist
            // authorization codes. The native owner validates its own code/state.
            if (context.Request.ContentLength > MaxAuthorizationCodeBodyBytes)
                return InvalidCode();
            var bytes = new byte[MaxAuthorizationCodeBodyBytes + 1];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await context.Request.Body.ReadAsync(bytes.AsMemory(count), cancellationToken);
                if (read == 0) break;
                count += read;
            }
            if (count > MaxAuthorizationCodeBodyBytes) return InvalidCode();
            using var body = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 8 });
            if (body.RootElement.ValueKind != JsonValueKind.Object
                || body.RootElement.EnumerateObject().Count() != 1
                || !body.RootElement.TryGetProperty("authorizationCode", out var value)
                || value.ValueKind != JsonValueKind.String)
                return InvalidCode();
            string? code;
            try { code = value.GetString(); }
            catch (InvalidOperationException) { return InvalidCode(); }
            if (code is not { Length: > 0 and <= MaxAuthorizationCodeLength }
                || !TextBounds.IsPersistable(code) || code != code.Trim() || code.Any(char.IsControl))
                return InvalidCode();
            var completion = ProviderResultContract.Validate(
                await authentication!.SubmitAuthenticationCodeAsync(Actor(context, identity), loginId, code, cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.RefreshAuthenticationStatusAsync(Actor(context, identity), cancellationToken));
                if (completion.State == ProviderAuthenticationCompletionState.Succeeded && !status.Authenticated)
                    return Unavailable();
                if (status.Authenticated)
                    await reconcilers.ReconcileAsync(providerType, identity.User.Id, cancellationToken);
            }
            return completion.State switch
            {
                ProviderAuthenticationCompletionState.Pending => Results.Ok(new { status = "pending", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Succeeded => Results.Ok(new { status = "succeeded", completion.ExpiresAt }),
                ProviderAuthenticationCompletionState.Failed => Results.Ok(new { status = "failed", completion.ExpiresAt, error = "Provider authentication was not completed." }),
                ProviderAuthenticationCompletionState.Expired => Results.Json(new { status = "expired", completion.ExpiresAt }, statusCode: StatusCodes.Status410Gone),
                ProviderAuthenticationCompletionState.Cancelled => Results.Json(new { status = "cancelled", completion.ExpiresAt }, statusCode: StatusCodes.Status410Gone),
                _ => Unavailable()
            };
        }
        catch (JsonException) { return InvalidCode(); }
        catch (ProviderAuthenticationCodeRejectedException) { return InvalidCode(); }
        catch (UnsupportedProviderCapabilityException) { return Unsupported(); }
        catch (ProviderAuthenticationSessionNotFoundException) { return Results.NotFound(); }
        catch (Exception exception) when (IsUnavailable(exception)) { return Unavailable(); }
    }

    private static IResult InvalidCode() => Results.BadRequest(new { error = "The provider authorization code was invalid." });

    private static bool IsSettled(ProviderAuthenticationCompletionState state) => state is
        ProviderAuthenticationCompletionState.Succeeded or ProviderAuthenticationCompletionState.Cancelled
        or ProviderAuthenticationCompletionState.Expired or ProviderAuthenticationCompletionState.Failed;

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
