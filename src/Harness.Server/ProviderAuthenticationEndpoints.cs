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
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/login", StartAsync)
            .WithMetadata(new RequireFreshAuthenticationAttribute());
        endpoints.MapGet("/api/provider-plugins/{providerType}/authentication/login/{loginId}", PollAsync);
        endpoints.MapDelete("/api/provider-plugins/{providerType}/authentication/login/{loginId}", CancelAsync);
        endpoints.MapPost("/api/provider-plugins/{providerType}/authentication/login/{loginId}/code", SubmitCodeAsync);
        return endpoints;
    }

    // A sign-in belongs to the browser session that started it; a stale or foreign identifier reads as absent.
    private static Guid InitiatingSession(HttpContext context) =>
        context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) && item is SessionAuthority authority
            ? authority.SessionId : Guid.Empty;

    private static async Task<IResult> ReadAsync(
        string providerType,
        HttpContext context,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!ProviderScope.IsNative(providerType)) return Unsupported();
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
        NativeSignInSessions signIns,
        CurrentIdentity identity,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!ProviderScope.IsNative(providerType)) return Unsupported();
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        try
        {
            var challenge = ProviderResultContract.Validate(
                await authentication!.StartAuthenticationAsync(cancellationToken),
                timeProvider.GetUtcNow());
            signIns.Bind(providerType, challenge.LoginId, identity.User.Id, InitiatingSession(context), challenge.ExpiresAt);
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
        NativeSignInSessions signIns,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        if (string.IsNullOrWhiteSpace(loginId)
            || !signIns.IsBoundTo(providerType, loginId, identity.User.Id, InitiatingSession(context))) return Results.NotFound();
        var boundedWait = waitSeconds ?? 0;
        if (boundedWait is < 0 or > MaxPollWaitSeconds)
            return Results.BadRequest(new { error = $"waitSeconds must be from 0 to {MaxPollWaitSeconds}." });
        try
        {
            var completion = ProviderResultContract.Validate(
                await authentication!.PollAuthenticationAsync(
                    loginId, TimeSpan.FromSeconds(boundedWait), cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.GetAuthenticationStatusAsync(cancellationToken));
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
        NativeSignInSessions signIns,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        if (string.IsNullOrWhiteSpace(loginId)
            || !signIns.IsBoundTo(providerType, loginId, identity.User.Id, InitiatingSession(context))) return Results.NotFound();
        try
        {
            var completion = ProviderResultContract.Validate(
                await authentication!.CancelAuthenticationAsync(loginId, cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.GetAuthenticationStatusAsync(cancellationToken));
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
        NativeSignInSessions signIns,
        ProviderAdapterCatalog adapters,
        ProviderAuthenticationReconcilerCatalog reconcilers,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(context);
        if (!adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(
                providerType, out var authentication))
            return Unsupported();
        if (string.IsNullOrWhiteSpace(loginId)
            || !signIns.IsBoundTo(providerType, loginId, identity.User.Id, InitiatingSession(context))) return Results.NotFound();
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
                await authentication!.SubmitAuthenticationCodeAsync(loginId, code, cancellationToken));
            if (IsSettled(completion.State))
            {
                var status = ProviderResultContract.Validate(
                    await authentication.GetAuthenticationStatusAsync(cancellationToken));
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

/// <summary>
/// Which owner and browser session started each pending native sign-in (spec 9.2.3). Only that session may poll, answer or
/// cancel it, Administrators included. In memory like the sign-in itself, and bounded: entries end with their flow's expiry.
/// </summary>
internal sealed class NativeSignInSessions(TimeProvider clock)
{
    private const int MaximumPending = 256;
    private readonly object _gate = new();
    private readonly Dictionary<(string Kind, string LoginId), (Guid Owner, Guid Session, DateTimeOffset ExpiresAt)> _pending = [];

    internal void Bind(string kind, string loginId, Guid owner, Guid session, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _pending.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToArray()) _pending.Remove(expired);
            if (_pending.Count >= MaximumPending) _pending.Remove(_pending.MinBy(item => item.Value.ExpiresAt).Key);
            _pending[(kind, loginId)] = (owner, session, expiresAt);
        }
    }

    internal bool IsBoundTo(string kind, string loginId, Guid owner, Guid session)
    {
        lock (_gate)
            return _pending.TryGetValue((kind, loginId), out var bound) && bound.Owner == owner && bound.Session == session;
    }

    /// <summary>Ends what the session started, so its follow-ups are refused from now on, and returns the flows still to cancel.</summary>
    internal IReadOnlyList<(string Kind, string LoginId)> EndSession(Guid session) => End(bound => bound.Session == session);

    internal IReadOnlyList<(string Kind, string LoginId)> EndOwner(Guid owner, Guid? exceptSession = null) =>
        End(bound => bound.Owner == owner && bound.Session != exceptSession);

    private List<(string Kind, string LoginId)> End(Func<(Guid Owner, Guid Session, DateTimeOffset ExpiresAt), bool> match)
    {
        lock (_gate)
        {
            var ended = _pending.Where(item => match(item.Value)).Select(item => item.Key).ToList();
            foreach (var key in ended) _pending.Remove(key);
            return ended;
        }
    }
}

/// <summary>
/// Settles the pending native sign-ins of an ended browser session (spec 5.3, 16.1). The binding ends at once, which is what
/// refuses further control; the vendor flow is then asked to cancel. A credential the flow already published stays: this
/// promises no rollback, and an unreachable worker's flow still ends at its own expiry.
/// </summary>
internal sealed class NativeSignInRevocation(
    NativeSignInSessions sessions, IServiceProvider services, ILogger<NativeSignInRevocation> logger) : IAccountAuthorityObserver
{
    private static readonly TimeSpan CancelDeadline = TimeSpan.FromSeconds(30);

    public void SessionEnded(Guid sessionId) => Settle(sessions.EndSession(sessionId));

    public void AccountSessionsEnded(Guid userId, Guid? exceptSession) => Settle(sessions.EndOwner(userId, exceptSession));

    private void Settle(IReadOnlyList<(string Kind, string LoginId)> flows)
    {
        if (flows.Count > 0) _ = CancelAsync(flows);
    }

    private async Task CancelAsync(IReadOnlyList<(string Kind, string LoginId)> flows)
    {
        await Task.Yield(); // An invalidation must not wait on a provider.
        using var deadline = new CancellationTokenSource(CancelDeadline);
        var adapters = services.GetRequiredService<ProviderAdapterCatalog>();
        foreach (var (kind, loginId) in flows)
        {
            try
            {
                if (adapters.TryResolveCapability<IProviderInteractiveAuthenticationCapability>(kind, out var authentication))
                    await authentication!.CancelAuthenticationAsync(loginId, deadline.Token);
            }
            catch (ProviderAuthenticationSessionNotFoundException) { /* It already ended by itself. */ }
            catch (Exception failure) when (failure is ProviderUnavailableException or ProviderProtocolException or OperationCanceledException or IOException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "A {Kind} sign-in from an ended session could not be cancelled; it ends at its own expiry.", kind);
            }
        }
    }
}
