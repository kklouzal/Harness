using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Npgsql;

/// <summary>Login, activation, recovery, own-account and administrative account routes.</summary>
internal static class AccountEndpoints
{
    private const string GenericLoginFailure = "That username and password did not work.";

    internal sealed record LoginRequest(string? Username, string? Password);
    internal sealed record ActivateRequest(string? Capability, string? Password);
    internal sealed record ResetRequest(string? Username);
    internal sealed record ResetCompleteRequest(string? Capability, string? Password);
    internal sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
    internal sealed record ReauthenticateRequest(string? Password);
    internal sealed record ProfileRequest(string? DisplayName);
    internal sealed record RecoveryEmailRequest(string? Email);
    internal sealed record RecoveryEmailVerifyRequest(string? Capability);
    internal sealed record CreateAccountRequest(string? Username, string? DisplayName, string? Role);
    internal sealed record RoleRequest(string? Role);
    internal sealed record AllowlistRequest(string[]? Ranges);
    internal sealed record MailSettingsRequest(string? Host, int? Port, string? Username, string? Password, string? FromAddress);

    internal static IEndpointRouteBuilder MapAccounts(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/state", StateAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/login", LoginAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/logout", LogoutAsync).WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/activate", ActivateAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/password-reset/request", RequestResetAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/password-reset/complete", CompleteResetAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/activity", ActivityAsync);
        app.MapPost("/api/auth/reauthenticate", ReauthenticateAsync);

        app.MapGet("/api/me", MeAsync);
        app.MapPut("/api/account/profile", UpdateProfileAsync);
        app.MapPost("/api/account/password", ChangePasswordAsync);
        app.MapGet("/api/account/sessions", ListSessionsAsync);
        app.MapDelete("/api/account/sessions/{sessionId:guid}", RevokeSessionAsync);
        app.MapPost("/api/account/sessions/revoke-others", RevokeOtherSessionsAsync);
        app.MapPut("/api/account/recovery-email", SetRecoveryEmailAsync).WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/auth/recovery-email/verify", VerifyRecoveryEmailAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());

        app.MapGet("/api/admin/accounts", ListAccountsAsync).RequireAdministrator();
        app.MapPost("/api/admin/accounts", CreateAccountAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/invitation", ReissueInvitationAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/accounts/{accountId:guid}/invitation", RevokeInvitationAsync).RequireAdministrator();
        app.MapPut("/api/admin/accounts/{accountId:guid}/role", ChangeRoleAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/disable", DisableAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/reactivate", ReactivateAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/accounts/{accountId:guid}", DeleteAccountAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/sessions/revoke", AdminRevokeSessionsAsync).RequireAdministrator();
        app.MapPut("/api/admin/accounts/{accountId:guid}/network-allowlist", SetAllowlistAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapGet("/api/admin/audit", ListAuditAsync).RequireAdministrator();
        app.MapGet("/api/admin/mail-settings", GetMailSettingsAsync).RequireAdministrator();
        app.MapPut("/api/admin/mail-settings", PutMailSettingsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/mail-settings", DeleteMailSettingsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        return app;
    }

    // What a page needs before anything private can load: whether a session exists, its context, and a token.
    private static async Task<IResult> StateAsync(HttpContext context, IAntiforgery antiforgery, AccountMailService mail, CancellationToken cancellationToken)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var authority = context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null;
        var recovery = await mail.IsConfiguredAsync(cancellationToken);
        return Results.Ok(new
        {
            authenticated = authority is not null,
            user = authority is null ? null : new { id = authority.UserId, username = authority.Username, displayName = authority.DisplayName, role = authority.Role },
            sessionContext = authority?.SessionId,
            antiforgeryToken = tokens.RequestToken,
            emailRecovery = recovery
        });
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request, HttpContext context, UserManager<HarnessAccount> users, SignInManager<HarnessAccount> signIn,
        IPasswordHasher<HarnessAccount> hasher, AccountRateLimits limits, AccountStore store, SessionTicketStore sessions,
        IOptionsMonitor<CookieAuthenticationOptions> cookieOptions, IAntiforgery antiforgery)
    {
        var username = request.Username ?? "";
        var password = request.Password ?? "";
        var normalized = AccountNames.IsValidUsername(username) ? AccountNames.NormalizeUsername(username) : null;
        if (!limits.TryAcquire(context, "login", normalized)) return RateLimited();
        if (Encoding.UTF8.GetByteCount(password) > HarnessPasswordValidator.MaximumUtf8Bytes || normalized is null)
        {
            DummyVerify(hasher, password);
            return LoginFailed();
        }

        var account = await users.FindByNameAsync(normalized);
        // Every refusal does equivalent hashing work, so timing does not separate unknown, pending, disabled or locked accounts.
        if (account is null || account.State != AccountStates.Active || account.PasswordHash is null
            || await users.IsLockedOutAsync(account))
        {
            DummyVerify(hasher, password);
            return LoginFailed();
        }
        var result = await signIn.CheckPasswordSignInAsync(account, password, lockoutOnFailure: true);
        if (!result.Succeeded) return LoginFailed();

        // Sign-in processes the request's cookie, and with a session store would renew an existing key.
        // A new login always retires the old session and gets a fresh key and context.
        await RetireRequestSessionAsync(context, cookieOptions, sessions);
        context.Request.Headers.Remove("Cookie");
        var sessionContext = Guid.NewGuid();
        var principal = AccountPrincipal.Create(account, sessionContext);
        await context.SignInAsync(AccountAuthentication.Scheme, principal);
        context.User = principal;
        await store.AuditAsync(account.Id, "session.login", account.Id, "session", "applied", null, context.RequestAborted);
        var tokens = antiforgery.GetAndStoreTokens(context);
        return Results.Ok(new
        {
            authenticated = true,
            user = new { id = account.Id, username = account.Username, displayName = account.DisplayName, role = account.Role },
            sessionContext,
            antiforgeryToken = tokens.RequestToken
        });
    }

    private static IResult LoginFailed() => Results.Json(
        new { error = GenericLoginFailure, code = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult RateLimited() => Results.Json(
        new { error = "Too many attempts. Wait a minute and try again.", code = "rate_limited" }, statusCode: StatusCodes.Status429TooManyRequests);

    private static readonly HarnessAccount DummyAccount = new() { Id = Guid.Empty };
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<HarnessAccount>().HashPassword(DummyAccount, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));

    private static void DummyVerify(IPasswordHasher<HarnessAccount> hasher, string password) =>
        hasher.VerifyHashedPassword(DummyAccount, DummyHash.Value, password.Length > 2048 ? password[..2048] : password);

    private static async Task RetireRequestSessionAsync(
        HttpContext context, IOptionsMonitor<CookieAuthenticationOptions> cookieOptions, SessionTicketStore sessions)
    {
        var options = cookieOptions.Get(AccountAuthentication.Scheme);
        var cookie = options.CookieManager.GetRequestCookie(context, AccountAuthentication.CookieName);
        if (string.IsNullOrEmpty(cookie)) return;
        var ticket = options.TicketDataFormat.Unprotect(cookie);
        var key = ticket?.Principal.Claims.FirstOrDefault(claim => claim.Type == "Microsoft.AspNetCore.Authentication.Cookies-SessionId")?.Value;
        if (key is not null) await sessions.RemoveAsync(key, context, context.RequestAborted);
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, AccountAuthorityRegistry registry)
    {
        var authority = context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null;
        await context.SignOutAsync(AccountAuthentication.Scheme);
        if (authority is not null) registry.InvalidateSession(authority.SessionId);
        return Results.NoContent();
    }

    private static async Task<IResult> ActivateAsync(
        ActivateRequest request, HttpContext context, AccountStore store, AccountRateLimits limits,
        UserManager<HarnessAccount> users, CancellationToken cancellationToken)
    {
        if (!limits.TryAcquire(context, "activate", null)) return RateLimited();
        if (request.Capability is null || request.Password is null) return Results.BadRequest(new { error = "A link and a password are required." });
        var result = await store.RedeemAsync(request.Capability, request.Password, users, cancellationToken);
        return result.Succeeded ? Results.NoContent() : IdentityErrors(result.Errors);
    }

    private static IResult IdentityErrors(IEnumerable<IdentityError> errors)
    {
        var first = errors.First();
        return Results.Json(new { error = first.Description, code = first.Code }, statusCode: StatusCodes.Status400BadRequest);
    }

    // The response never reveals whether the account exists or has a verified address, and mail
    // delivery happens after it, so timing does not reveal that either.
    private static async Task<IResult> RequestResetAsync(
        ResetRequest request, HttpContext context, AccountRateLimits limits, UserManager<HarnessAccount> users, AccountMailService mail)
    {
        var username = request.Username ?? "";
        var normalized = AccountNames.IsValidUsername(username) ? AccountNames.NormalizeUsername(username) : null;
        if (!limits.TryAcquire(context, "reset", normalized)) return RateLimited();
        if (normalized is not null && await mail.IsConfiguredAsync(context.RequestAborted))
        {
            var account = await users.FindByNameAsync(normalized);
            if (account is { State: AccountStates.Active, RecoveryEmailConfirmed: true, RecoveryEmail: not null })
            {
                var token = await users.GeneratePasswordResetTokenAsync(account);
                mail.QueuePasswordReset(account.RecoveryEmail, $"{account.Id:D}.{Base64UrlEncode(token)}");
            }
        }
        return Results.NoContent();
    }

    private static async Task<IResult> CompleteResetAsync(
        ResetCompleteRequest request, HttpContext context, AccountRateLimits limits, UserManager<HarnessAccount> users,
        AccountResetStore resets, AccountAuthorityRegistry registry)
    {
        if (!limits.TryAcquire(context, "reset-complete", null)) return RateLimited();
        var invalid = Results.Json(new { error = "This link is invalid or has expired.", code = "capability_invalid" }, statusCode: StatusCodes.Status400BadRequest);
        if (request.Capability is null || request.Password is null) return invalid;
        var separator = request.Capability.IndexOf('.', StringComparison.Ordinal);
        if (separator <= 0 || !Guid.TryParse(request.Capability[..separator], out var userId)) return invalid;
        string token;
        try { token = Base64UrlDecode(request.Capability[(separator + 1)..]); }
        catch (FormatException) { return invalid; }
        var account = await users.FindByIdAsync(userId.ToString("D"));
        if (account is null || account.State != AccountStates.Active) return invalid;
        if (!await resets.TryConsumeAsync(userId, token, context.RequestAborted)) return invalid;
        // The framework validates purpose, expiry and the security stamp; the update rotates that stamp.
        var result = await users.ResetPasswordAsync(account, token, request.Password);
        if (!result.Succeeded) return IdentityErrors(result.Errors);
        await resets.AfterCredentialChangeAsync(userId, context.RequestAborted);
        registry.InvalidateUser(userId);
        return Results.NoContent();
    }

    private static string Base64UrlEncode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private static async Task<IResult> ActivityAsync(HttpContext context, AccountStore store, CancellationToken cancellationToken)
    {
        if (context.Items[SessionTicketStore.AuthorityItem] is SessionAuthority authority)
            await store.MarkInteractiveAsync(authority.SessionId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ReauthenticateAsync(
        ReauthenticateRequest request, HttpContext context, UserManager<HarnessAccount> users, SignInManager<HarnessAccount> signIn,
        AccountRateLimits limits, AccountStore store, CancellationToken cancellationToken)
    {
        if (context.Items[SessionTicketStore.AuthorityItem] is not SessionAuthority authority) return Results.Unauthorized();
        if (!limits.TryAcquire(context, "reauthenticate", authority.UserId.ToString("N"))) return RateLimited();
        var account = await users.FindByIdAsync(authority.UserId.ToString("D"));
        if (account is null) return Results.Unauthorized();
        var check = await signIn.CheckPasswordSignInAsync(account, request.Password ?? "", lockoutOnFailure: true);
        if (!check.Succeeded) return LoginFailed();
        await store.MarkAuthenticatedAsync(authority.SessionId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken)
    {
        var summary = await store.GetAsync(identity.User.Id, cancellationToken);
        return summary is null
            ? Results.Unauthorized()
            : Results.Ok(new { id = summary.Id, username = summary.Username, displayName = summary.DisplayName, role = summary.Role, recoveryEmailConfirmed = summary.RecoveryEmailConfirmed });
    }

    private static async Task<IResult> UpdateProfileAsync(ProfileRequest request, CurrentIdentity identity, UserManager<HarnessAccount> users)
    {
        if (!AccountNames.IsValidDisplayName(request.DisplayName))
            return Results.BadRequest(new { error = $"A display name has 1 to {AccountNames.MaximumDisplayNameLength} characters." });
        var account = await users.FindByIdAsync(identity.User.Id.ToString("D"));
        if (account is null) return Results.Unauthorized();
        account.DisplayName = request.DisplayName!.Trim();
        var result = await users.UpdateAsync(account);
        return result.Succeeded ? Results.NoContent() : IdentityErrors(result.Errors);
    }

    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request, HttpContext context, CurrentIdentity identity, UserManager<HarnessAccount> users,
        AccountRateLimits limits, AccountAuthorityRegistry registry)
    {
        if (!limits.TryAcquire(context, "password", identity.User.Id.ToString("N"))) return RateLimited();
        var account = await users.FindByIdAsync(identity.User.Id.ToString("D"));
        if (account is null) return Results.Unauthorized();
        var result = await users.ChangePasswordAsync(account, request.CurrentPassword ?? "", request.NewPassword ?? "");
        if (!result.Succeeded) return IdentityErrors(result.Errors);
        // The stamp changed, so every session ended, this one included: the page signs in again.
        await context.SignOutAsync(AccountAuthentication.Scheme);
        registry.InvalidateUser(identity.User.Id);
        return Results.NoContent();
    }

    private static async Task<IResult> ListSessionsAsync(HttpContext context, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken)
    {
        var current = (context.Items[SessionTicketStore.AuthorityItem] as SessionAuthority)?.SessionId;
        return Results.Ok(await store.ListSessionsAsync(identity.User.Id, current, cancellationToken));
    }

    private static async Task<IResult> RevokeSessionAsync(Guid sessionId, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken) =>
        await store.RevokeOwnSessionAsync(identity.User.Id, sessionId, cancellationToken) ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> RevokeOtherSessionsAsync(HttpContext context, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken)
    {
        var current = (context.Items[SessionTicketStore.AuthorityItem] as SessionAuthority)?.SessionId;
        return Results.Ok(new { revoked = await store.RevokeSessionsAsync(identity.User.Id, identity.User.Id, current, cancellationToken) });
    }

    private static async Task<IResult> SetRecoveryEmailAsync(
        RecoveryEmailRequest request, CurrentIdentity identity, AccountResetStore resets, AccountMailService mail, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Length > 254 || !System.Net.Mail.MailAddress.TryCreate(request.Email, out _))
            return Results.BadRequest(new { error = "Enter a valid email address." });
        if (!await mail.IsConfiguredAsync(cancellationToken))
            return Results.Conflict(new { error = "Email recovery is not configured on this server.", code = "email_recovery_unavailable" });
        var capability = await resets.BeginEmailChangeAsync(identity.User.Id, request.Email.Trim(), cancellationToken);
        mail.QueueEmailVerification(request.Email.Trim(), capability);
        return Results.Accepted();
    }

    private static async Task<IResult> VerifyRecoveryEmailAsync(
        RecoveryEmailVerifyRequest request, HttpContext context, AccountRateLimits limits, AccountResetStore resets, CancellationToken cancellationToken)
    {
        if (!limits.TryAcquire(context, "verify-email", null)) return RateLimited();
        return request.Capability is not null && await resets.CompleteEmailChangeAsync(request.Capability, cancellationToken)
            ? Results.NoContent()
            : Results.Json(new { error = "This link is invalid or has expired.", code = "capability_invalid" }, statusCode: StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ListAccountsAsync(AccountStore store, CancellationToken cancellationToken) =>
        Results.Ok(await store.ListAsync(cancellationToken));

    private static async Task<IResult> CreateAccountAsync(
        CreateAccountRequest request, CurrentIdentity identity, AccountStore store, AccountLinks links, CancellationToken cancellationToken)
    {
        if (!AccountNames.IsValidUsername(request.Username))
            return Results.BadRequest(new { error = "A username has 3 to 64 letters, digits, dots, underscores or hyphens." });
        var display = string.IsNullOrWhiteSpace(request.DisplayName) ? request.Username! : request.DisplayName.Trim();
        if (!AccountNames.IsValidDisplayName(display))
            return Results.BadRequest(new { error = $"A display name has 1 to {AccountNames.MaximumDisplayNameLength} characters." });
        if (!AccountRoles.IsValid(request.Role)) return Results.BadRequest(new { error = "The role must be User or Administrator." });
        var issued = await store.CreatePendingAsync(identity.User.Id, request.Username!, display, request.Role!, cancellationToken);
        return issued is null
            ? Results.Conflict(new { error = "That username is taken.", code = "username_taken" })
            : Results.Json(await InvitationViewAsync(issued, links, cancellationToken), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<object> InvitationViewAsync(InvitationIssued issued, AccountLinks links, CancellationToken cancellationToken) =>
        new { accountId = issued.UserId, activationUrl = await links.ActivationAsync(issued.Capability, cancellationToken), expiresAt = issued.ExpiresAt };

    private static async Task<IResult> ReissueInvitationAsync(
        Guid accountId, CurrentIdentity identity, AccountStore store, AccountLinks links, CancellationToken cancellationToken)
    {
        var (change, issued) = await store.ReissueInvitationAsync(identity.User.Id, accountId, cancellationToken);
        return change switch
        {
            AccountChange.Applied => Results.Ok(await InvitationViewAsync(issued!, links, cancellationToken)),
            AccountChange.NotEligible => Results.Conflict(new { error = "Only an account that was never activated can get a new link.", code = "not_eligible" }),
            _ => Results.NotFound()
        };
    }

    private static async Task<IResult> RevokeInvitationAsync(Guid accountId, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken) =>
        ChangeResult(await store.RevokeInvitationAsync(identity.User.Id, accountId, cancellationToken));

    private static async Task<IResult> ChangeRoleAsync(Guid accountId, RoleRequest request, CurrentIdentity identity, AccountStore store, AccountLifecycle lifecycle, CancellationToken cancellationToken)
    {
        if (!AccountRoles.IsValid(request.Role)) return Results.BadRequest(new { error = "The role must be User or Administrator." });
        var change = await store.ChangeRoleAsync(identity.User.Id, accountId, request.Role!, cancellationToken);
        if (change == AccountChange.Applied) await lifecycle.AfterRoleChangedAsync(accountId, request.Role!);
        return ChangeResult(change);
    }

    private static async Task<IResult> DisableAsync(Guid accountId, CurrentIdentity identity, AccountStore store, AccountLifecycle lifecycle, CancellationToken cancellationToken)
    {
        var change = await store.SetDisabledAsync(identity.User.Id, accountId, disabled: true, cancellationToken);
        if (change == AccountChange.Applied) await lifecycle.AfterDisabledAsync(accountId);
        return ChangeResult(change);
    }

    private static async Task<IResult> ReactivateAsync(Guid accountId, CurrentIdentity identity, AccountStore store, AccountLifecycle lifecycle, CancellationToken cancellationToken)
    {
        var change = await store.SetDisabledAsync(identity.User.Id, accountId, disabled: false, cancellationToken);
        if (change == AccountChange.Applied) lifecycle.AfterReactivated(accountId);
        return ChangeResult(change);
    }

    // Accepted, not done: the account is denied from here on, and what remains settles and purges in the background, resuming
    // after any interruption. The account list shows how far it has got.
    private static async Task<IResult> DeleteAccountAsync(Guid accountId, CurrentIdentity identity, AccountStore store, AccountLifecycle lifecycle, CancellationToken cancellationToken)
    {
        var change = await store.RequestDeletionAsync(identity.User.Id, accountId, cancellationToken);
        if (change != AccountChange.Applied) return ChangeResult(change);
        lifecycle.AfterDeletionRequested(accountId);
        return Results.Accepted();
    }

    private static async Task<IResult> AdminRevokeSessionsAsync(Guid accountId, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken) =>
        Results.Ok(new { revoked = await store.RevokeSessionsAsync(identity.User.Id, accountId, null, cancellationToken) });

    private static async Task<IResult> SetAllowlistAsync(
        Guid accountId, AllowlistRequest request, CurrentIdentity identity, AccountStore store, IOwnerRuntimes runtimes, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var change = await store.SetNetworkAllowlistAsync(identity.User.Id, accountId, request.Ranges ?? [], cancellationToken);
        if (change != AccountChange.Applied) return ChangeResult(change);
        // Saved either way. A running environment gets it now, and the coordinator keeps trying while this reports it is not yet in force.
        try { await runtimes.ApplyNetworkAllowlistAsync(accountId, cancellationToken); }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var logger = loggers.CreateLogger(typeof(AccountEndpoints));
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "A saved network allowlist could not be applied yet.");
            return Results.Json(new { error = "The list is saved but not yet in force on this account's running environment. Harness keeps trying, and holds back new work until it applies.", code = "network_policy_pending" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        return ChangeResult(change);
    }

    private static IResult ChangeResult(AccountChange change) => change switch
    {
        AccountChange.Applied => Results.NoContent(),
        AccountChange.NotFound => Results.NotFound(),
        AccountChange.LastAdministrator => Results.Conflict(new { error = "This would leave no usable Administrator.", code = "last_administrator" }),
        AccountChange.NotEligible => Results.Conflict(new { error = "This account's state does not allow that.", code = "not_eligible" }),
        AccountChange.Invalid => Results.BadRequest(new { error = "Use public or private CIDR ranges: not 0.0.0.0/0, ::/0, loopback, link-local or multicast." }),
        _ => Results.Conflict(new { error = "The account changed. Reload and try again." })
    };

    private static async Task<IResult> ListAuditAsync(long? before, int? limit, AccountStore store, CancellationToken cancellationToken) =>
        Results.Ok(await store.ListAuditAsync(before, Math.Clamp(limit ?? 100, 1, 500), cancellationToken));

    private static async Task<IResult> GetMailSettingsAsync(AccountMailService mail, CancellationToken cancellationToken) =>
        Results.Ok(await mail.GetSettingsAsync(cancellationToken));

    private static async Task<IResult> PutMailSettingsAsync(
        MailSettingsRequest request, CurrentIdentity identity, AccountMailService mail, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Host) || request.Port is not (>= 1 and <= 65535)
            || !System.Net.Mail.MailAddress.TryCreate(request.FromAddress, out _))
            return Results.BadRequest(new { error = "A host, a port from 1 to 65535 and a valid sender address are required." });
        await mail.SaveSettingsAsync(identity.User.Id, request.Host.Trim(), request.Port.Value, request.Username, request.Password, request.FromAddress!, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteMailSettingsAsync(CurrentIdentity identity, AccountMailService mail, CancellationToken cancellationToken)
    {
        await mail.ClearSettingsAsync(identity.User.Id, cancellationToken);
        return Results.NoContent();
    }
}

/// <summary>Builds capability links from the configured public origin, never from a request's Host.</summary>
internal sealed class AccountLinks(IConfiguration configuration, IManagedHostnameSource managedHostname)
{
    internal async Task<string> OriginAsync(CancellationToken cancellationToken)
    {
        var configured = configuration[AccountAuthentication.PublicOriginSetting];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        var managed = await managedHostname.GetAsync(cancellationToken);
        return managed.Known && !string.IsNullOrEmpty(managed.Hostname)
            ? $"https://{managed.Hostname}"
            : throw new InvalidOperationException("No public origin is configured for account links. Set Accounts:PublicOrigin or configure HTTPS.");
    }

    // A fragment is never sent in a request, so it stays out of access logs and referrers.
    internal async Task<string> ActivationAsync(string capability, CancellationToken cancellationToken) =>
        $"{await OriginAsync(cancellationToken)}/#/activate/{capability}";

    internal async Task<string> PasswordResetAsync(string capability, CancellationToken cancellationToken) =>
        $"{await OriginAsync(cancellationToken)}/#/reset/{capability}";

    internal async Task<string> EmailVerificationAsync(string capability, CancellationToken cancellationToken) =>
        $"{await OriginAsync(cancellationToken)}/#/verify-email/{capability}";
}
