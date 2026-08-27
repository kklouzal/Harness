using System.ComponentModel;

internal static class CodexAuthEndpoints
{
    internal const int MaxPollWaitSeconds = 25;
    internal const int SuggestedPollIntervalSeconds = 2;

    internal static IEndpointRouteBuilder MapCodexAuth(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/codex/account", ReadAccountAsync);
        endpoints.MapPost("/api/codex/device-login", StartLoginAsync);
        endpoints.MapGet("/api/codex/device-login/{loginId}", PollLoginAsync);
        return endpoints;
    }

    private static async Task<IResult> ReadAccountAsync(
        HttpContext httpContext,
        ICodexAccountService accountService,
        ICodexProviderReconciler providerReconciler,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        try
        {
            var status = await accountService.ReadAccountAsync(cancellationToken);
            if (status.IsAuthenticated())
            {
                await providerReconciler.ReconcileAsync(
                    currentIdentity.User.Id, accountService, cancellationToken);
            }
            return Results.Ok(new
            {
                authenticated = status.IsAuthenticated(),
                accountType = status.Type,
                email = status.Email,
                planType = status.PlanType,
                usesCodexManagedCredentials = status.UsesCodexManagedCredentials,
                requiresOpenaiAuth = status.RequiresOpenaiAuth
            });
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> StartLoginAsync(
        HttpContext httpContext,
        ICodexAccountService accountService,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        try
        {
            var login = await accountService.StartDeviceCodeLoginAsync(cancellationToken);
            return Results.Json(new
            {
                loginId = login.LoginId,
                verificationUrl = login.VerificationUrl,
                userCode = login.UserCode,
                expiresAt = login.ExpiresAt,
                maxWaitSeconds = MaxPollWaitSeconds,
                pollIntervalSeconds = SuggestedPollIntervalSeconds
            }, statusCode: StatusCodes.Status201Created);
        }
        catch (CodexLoginCapacityException)
        {
            return Results.Json(
                new { error = "Too many Codex device-code login sessions are active." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> PollLoginAsync(
        string loginId,
        int? waitSeconds,
        HttpContext httpContext,
        ICodexAccountService accountService,
        ICodexProviderReconciler providerReconciler,
        CurrentIdentity currentIdentity,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        if (string.IsNullOrWhiteSpace(loginId))
            return LoginNotFound();

        var boundedWaitSeconds = waitSeconds ?? 0;
        if (boundedWaitSeconds is < 0 or > MaxPollWaitSeconds)
        {
            return Results.BadRequest(new
            {
                error = $"waitSeconds must be from 0 to {MaxPollWaitSeconds}."
            });
        }

        CodexLoginCompletion completion;
        try
        {
            completion = await accountService.PollLoginCompletionAsync(
                loginId,
                TimeSpan.FromSeconds(boundedWaitSeconds),
                cancellationToken);
        }
        catch (CodexLoginNotFoundException)
        {
            return LoginNotFound();
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            return Unavailable();
        }

        if (completion.State == CodexLoginCompletionState.Succeeded)
        {
            try
            {
                var status = await accountService.ReadAccountAsync(cancellationToken);
                if (!status.IsAuthenticated()) return Unavailable();
                await providerReconciler.ReconcileAsync(
                    currentIdentity.User.Id, accountService, cancellationToken);
            }
            catch (Exception exception) when (IsUnavailable(exception))
            {
                return Unavailable();
            }
        }

        return completion.State switch
        {
            CodexLoginCompletionState.Pending => Results.Ok(new
            {
                status = "pending",
                expiresAt = completion.ExpiresAt
            }),
            CodexLoginCompletionState.Succeeded => Results.Ok(new
            {
                status = "succeeded",
                expiresAt = completion.ExpiresAt
            }),
            CodexLoginCompletionState.Failed => Results.Ok(new
            {
                status = "failed",
                expiresAt = completion.ExpiresAt,
                error = "Codex device-code authentication was not completed."
            }),
            CodexLoginCompletionState.Expired => Results.Json(
                new { error = "The Codex device-code login session expired." },
                statusCode: StatusCodes.Status410Gone),
            CodexLoginCompletionState.Unavailable => Unavailable(),
            _ => throw new InvalidOperationException("Unknown Codex login completion state.")
        };
    }

    private static IResult LoginNotFound() =>
        Results.NotFound(new { error = "The Codex device-code login session was not found." });

    private static IResult Unavailable() => Results.Json(
        new { error = "Codex authentication is temporarily unavailable." },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    private static void PreventCaching(HttpContext httpContext) =>
        httpContext.Response.Headers.CacheControl = "no-store";

    private static bool IsUnavailable(Exception exception) => exception is
        CodexAppServerProtocolException
        or IOException
        or TimeoutException
        or InvalidOperationException
        or Npgsql.NpgsqlException
        or Win32Exception;
}
