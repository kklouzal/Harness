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
    internal sealed record CapabilityCheckRequest(string? Capability);
    internal sealed record ResetRequest(string? Username);
    internal sealed record ResetCompleteRequest(string? Capability, string? Password);
    internal sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
    internal sealed record ReauthenticateRequest(string? Password);
    internal sealed record ProfileRequest(string? DisplayName);
    internal sealed record RecoveryEmailRequest(string? Email);
    internal sealed record CloakUserIdRequest(string? CloakUserId);
    internal sealed record RecoveryEmailVerifyRequest(string? Capability);
    internal sealed record CreateAccountRequest(string? Username, string? DisplayName, string? Role);
    internal sealed record RoleRequest(string? Role);
    internal sealed record AllowlistRequest(string[]? Ranges);
    internal sealed record MailSettingsRequest(string? Host, int? Port, string? Username, string? Password, string? FromAddress);
    internal sealed record MailTestRequest(string? To);

    internal static IEndpointRouteBuilder MapAccounts(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/state", StateAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/login", LoginAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/logout", LogoutAsync);
        app.MapPost("/api/auth/activate", ActivateAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/activate/check", CheckActivationAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/password-reset/request", RequestResetAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/password-reset/complete", CompleteResetAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/password-reset/check", CheckResetAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());
        app.MapPost("/api/auth/activity", ActivityAsync);
        app.MapPost("/api/auth/reauthenticate", ReauthenticateAsync);

        app.MapGet("/api/me", MeAsync);
        app.MapGet("/api/account/execution", ExecutionAsync);
        app.MapPut("/api/account/profile", UpdateProfileAsync);
        app.MapPost("/api/account/password", ChangePasswordAsync);
        app.MapGet("/api/account/sessions", ListSessionsAsync);
        app.MapDelete("/api/account/sessions/{sessionId:guid}", RevokeSessionAsync);
        app.MapPost("/api/account/sessions/revoke-others", RevokeOtherSessionsAsync);
        app.MapPut("/api/account/recovery-email", SetRecoveryEmailAsync).WithMetadata(new RequireFreshAuthenticationAttribute());
        // It gives that Cloak user the owner's authority over memory in group channels, so it asks for the password first.
        app.MapPut("/api/account/cloak-user-id", SetCloakUserIdAsync).WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/auth/recovery-email/verify", VerifyRecoveryEmailAsync).AllowAnonymous().WithMetadata(new NoSessionContextAttribute());

        app.MapGet("/api/admin/accounts", ListAccountsAsync).RequireAdministrator();
        app.MapPost("/api/admin/accounts", CreateAccountAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/invitation", ReissueInvitationAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/accounts/{accountId:guid}/invitation", RevokeInvitationAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPut("/api/admin/accounts/{accountId:guid}/role", ChangeRoleAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/disable", DisableAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/reactivate", ReactivateAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/accounts/{accountId:guid}", DeleteAccountAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/accounts/{accountId:guid}/sessions/revoke", AdminRevokeSessionsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPut("/api/admin/accounts/{accountId:guid}/network-allowlist", SetAllowlistAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapGet("/api/admin/audit", ListAuditAsync).RequireAdministrator();
        app.MapGet("/api/admin/mail-settings", GetMailSettingsAsync).RequireAdministrator();
        app.MapPut("/api/admin/mail-settings", PutMailSettingsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapPost("/api/admin/mail-settings/test", TestMailSettingsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        app.MapDelete("/api/admin/mail-settings", DeleteMailSettingsAsync).RequireAdministrator().WithMetadata(new RequireFreshAuthenticationAttribute());
        return app;
    }

    // What a page needs before anything private can load: whether a session exists, its context, and a token.
    private static async Task<IResult> StateAsync(HttpContext context, IAntiforgery antiforgery, AccountMailService mail, AccountStore store, CancellationToken cancellationToken)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var authority = context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) ? item as SessionAuthority : null;
        var recovery = await mail.IsConfiguredAsync(cancellationToken);
        // Only asked for a visitor without a session: whether anybody could sign in at all, so the page can say that the
        // operator has to create the first Administrator instead of offering a sign-in nobody can pass.
        var setupRequired = authority is null && !await store.AnyAccountAsync(cancellationToken);
        return Results.Ok(new
        {
            setupRequired,
            authenticated = authority is not null,
            user = authority is null ? null : new { id = authority.UserId, username = authority.Username, displayName = authority.DisplayName, role = authority.Role },
            sessionContext = authority?.SessionId,
            antiforgeryToken = tokens.RequestToken,
            emailRecovery = recovery
        });
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request, HttpContext context, UserManager<HarnessAccount> users, SignInManager<HarnessAccount> signIn,
        IPasswordHasher<HarnessAccount> hasher, AccountRateLimits limits, AccountStore store, IAuthenticationSchemeProvider schemes,
        IOptionsMonitor<CookieAuthenticationOptions> cookieOptions, ILoggerFactory loggers, IAntiforgery antiforgery)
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

        // A new login always retires the request's old session and gets a fresh key and context (spec 6.1, AC77).
        if (context.Items.TryGetValue(SessionTicketStore.AuthorityItem, out var item) && item is SessionAuthority old)
        {
            // Its streams close now; this request, which carries on as the new session, is the one handle left running.
            await store.RevokeOwnSessionAsync(old.UserId, old.SessionId,
                context.Items[AccountAuthorityRegistry.HandleItem] as AccountAuthorityRegistry.Handle, context.RequestAborted);
        }
        var sessionContext = Guid.NewGuid();
        var principal = AccountPrincipal.Create(account, sessionContext);
        try
        {
            await SignInNewSessionAsync(context, principal, schemes, cookieOptions, loggers);
        }
        catch (AccountSessionRefusedException)
        {
            return LoginFailed();
        }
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

    private static IResult LockedOut() => Results.Json(
        new { error = "Too many wrong passwords. Try again later.", code = "locked_out" }, statusCode: StatusCodes.Status400BadRequest);

    private static readonly HarnessAccount DummyAccount = new() { Id = Guid.Empty };
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<HarnessAccount>().HashPassword(DummyAccount, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));

    private static void DummyVerify(IPasswordHasher<HarnessAccount> hasher, string password) =>
        hasher.VerifyHashedPassword(DummyAccount, DummyHash.Value, password.Length > 2048 ? password[..2048] : password);

    // The request's cookie handler read the old cookie's key when it authenticated, and its sign-in renews that key in place, so the
    // new login would carry a key whose row was just retired. A handler of its own, with the old cookie gone from the request,
    // stores a new session. Persistent, so the cookie lasts to the absolute deadline instead of ending with the browser.
    private static async Task SignInNewSessionAsync(
        HttpContext context, System.Security.Claims.ClaimsPrincipal principal, IAuthenticationSchemeProvider schemes,
        IOptionsMonitor<CookieAuthenticationOptions> cookieOptions, ILoggerFactory loggers)
    {
        context.Request.Headers.Remove("Cookie");
        var scheme = await schemes.GetSchemeAsync(AccountAuthentication.Scheme)
            ?? throw new InvalidOperationException("The session scheme is not registered.");
        var handler = new CookieAuthenticationHandler(cookieOptions, loggers, System.Text.Encodings.Web.UrlEncoder.Default);
        await handler.InitializeAsync(scheme, context);
        await handler.SignInAsync(principal, new AuthenticationProperties { IsPersistent = true });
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
        // The holder of the link proved it is theirs, so the page can say which name to sign in with.
        // `disabled`: the link was the operator's, so saying so tells no stranger anything, and the person learns why sign-in fails.
        return result.Succeeded ? Results.Ok(new { username = result.Username, disabled = result.Disabled }) : IdentityErrors(result.Errors);
    }

    // For the page a link opens: whether the form is worth filling in. It shares the redemption's limit, so it adds no
    // guesses, and answers only what a redemption attempt answers (AccountStore.IsRedeemableAsync).
    private static async Task<IResult> CheckActivationAsync(
        CapabilityCheckRequest request, HttpContext context, AccountStore store, AccountRateLimits limits, CancellationToken cancellationToken)
    {
        if (!limits.TryAcquire(context, "activate", null)) return RateLimited();
        if (request.Capability is null) return Results.BadRequest(new { error = "A link is required." });
        return Results.Ok(new { valid = await store.IsRedeemableAsync(request.Capability, cancellationToken) });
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
        IPasswordHasher<HarnessAccount> hasher, AccountMailService mail, AccountResetStore resets, AccountAuthorityRegistry registry)
    {
        if (!limits.TryAcquire(context, "reset-complete", null)) return RateLimited();
        var invalid = Results.Json(new { error = "This link is invalid or has expired.", code = "capability_invalid" }, statusCode: StatusCodes.Status400BadRequest);
        if (request.Password is null || await VerifiedResetAsync(request.Capability, users, mail, context.RequestAborted) is not { } verified) return invalid;
        var (account, token) = verified;
        var userId = account.Id;
        // Before the link is spent: a password the policy refuses must not cost the person their link.
        foreach (var validator in users.PasswordValidators)
            if (await validator.ValidateAsync(users, account, request.Password) is { Succeeded: false } refused) return IdentityErrors(refused.Errors);
        if (!await resets.CompleteResetAsync(userId, token, account.SecurityStamp, hasher.HashPassword(account, request.Password), context.RequestAborted))
            return invalid;
        registry.InvalidateUser(userId);
        return Results.NoContent();
    }

    // Whether a reset link can still be redeemed, without changing anything: the reset page asks on arrival, so a used
    // or expired link says so before a password is typed twice. It answers no more than a redemption attempt does, and
    // shares its rate limit.
    private static async Task<IResult> CheckResetAsync(
        CapabilityCheckRequest request, HttpContext context, AccountRateLimits limits, UserManager<HarnessAccount> users, AccountMailService mail)
    {
        if (!limits.TryAcquire(context, "reset-complete", null)) return RateLimited();
        if (request.Capability is null) return Results.BadRequest(new { error = "A link is required." });
        return Results.Ok(new { valid = await VerifiedResetAsync(request.Capability, users, mail, context.RequestAborted) is not null });
    }

    /// <summary>The account and token of a reset link that can still be redeemed, or null.</summary>
    private static async Task<(HarnessAccount Account, string Token)?> VerifiedResetAsync(
        string? capability, UserManager<HarnessAccount> users, AccountMailService mail, CancellationToken cancellationToken)
    {
        if (capability is null) return null;
        var separator = capability.IndexOf('.', StringComparison.Ordinal);
        if (separator <= 0 || !Guid.TryParse(capability[..separator], out var userId)) return null;
        string token;
        try { token = Base64UrlDecode(capability[(separator + 1)..]); }
        catch (FormatException) { return null; }
        var account = await users.FindByIdAsync(userId.ToString("D"));
        // Only what self-service recovery serves: the operator's recovery is an activation link, never this token.
        if (account is not { State: AccountStates.Active, RecoveryEmailConfirmed: true, RecoveryEmail: not null }
            || !await mail.IsConfiguredAsync(cancellationToken)) return null;
        // The framework validates purpose, expiry and the security stamp.
        return await users.VerifyUserTokenAsync(account, users.Options.Tokens.PasswordResetTokenProvider, UserManager<HarnessAccount>.ResetPasswordTokenPurpose, token)
            ? (account, token) : null;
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
        if (check.IsLockedOut) return LockedOut();
        // Only a password was asked for here, so the refusal names only that.
        if (!check.Succeeded)
            return Results.Json(new { error = "That password did not work.", code = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized);
        await store.MarkAuthenticatedAsync(authority.SessionId, cancellationToken);
        return Results.NoContent();
    }

    // Coding needs to distinguish an idle account from a deployment without execution.
    // Never start a worker for this read or expose administrative runtime diagnostics.
    private static async Task<IResult> ExecutionAsync(CurrentIdentity identity, IOwnerRuntimes runtimes, CancellationToken cancellationToken)
    {
        var status = await runtimes.GetStatusAsync(identity.User.Id, cancellationToken);
        var reason = status.ReasonCode is OwnerRuntimeUnavailableException.NoRuntime or "unclaimed_pod" ? status.ReasonCode : null;
        return Results.Ok(new
        {
            environment = new { state = status.State, reason, operator_action_required = status.OperatorActionRequired }
        });
    }

    // The recovery address is the account's own: only this route returns it, never the Administrators' list.
    private static async Task<IResult> MeAsync(CurrentIdentity identity, UserManager<HarnessAccount> users, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var account = await users.FindByIdAsync(identity.User.Id.ToString("D"));
        var cloakUserId = account is null ? null
            : await AccountCloakIdentity.GetAsync(configuration.GetConnectionString("Postgres")!, account.Id, cancellationToken);
        return account is null
            ? Results.Unauthorized()
            : Results.Ok(new
            {
                id = account.Id,
                username = account.Username,
                displayName = account.DisplayName,
                role = account.Role,
                recoveryEmailConfirmed = account.RecoveryEmailConfirmed,
                recoveryEmail = account.RecoveryEmailConfirmed ? account.RecoveryEmail : null,
                cloakUserId
            });
    }

    // Empty or absent clears it. The stored form is returned: lowercase hex without hyphens.
    private static async Task<IResult> SetCloakUserIdAsync(CloakUserIdRequest request, CurrentIdentity identity, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!AccountCloakIdentity.TryNormalize(request.CloakUserId, out var normalized))
            return Results.BadRequest(new { error = "A Cloak user id is 32 hexadecimal digits, with or without hyphens (8-4-4-4-12).", code = "cloak_user_id_invalid" });
        return await AccountCloakIdentity.SetAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, normalized, cancellationToken) switch
        {
            AccountCloakIdentity.SetOutcome.Taken => Results.Conflict(new { error = "Another account of this Harness already uses that Cloak user id.", code = "cloak_user_id_taken" }),
            AccountCloakIdentity.SetOutcome.NotFound => Results.Unauthorized(),
            _ => Results.Ok(new { cloakUserId = normalized }),
        };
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
        // The current password is a password check like a login's, so it honours and feeds the same lockout (spec 20.3).
        if (await users.IsLockedOutAsync(account)) return LockedOut();
        var result = await users.ChangePasswordAsync(account, request.CurrentPassword ?? "", request.NewPassword ?? "");
        if (!result.Succeeded)
        {
            if (result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.PasswordMismatch))) await users.AccessFailedAsync(account);
            return IdentityErrors(result.Errors);
        }
        // The stamp changed and every session's row was revoked with it, this one included: the page signs in again.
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
        await store.RevokeOwnSessionAsync(identity.User.Id, sessionId, null, cancellationToken) ? Results.NoContent() : ApiErrors.NotFound("session");

    private static async Task<IResult> RevokeOtherSessionsAsync(HttpContext context, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken)
    {
        var current = (context.Items[SessionTicketStore.AuthorityItem] as SessionAuthority)?.SessionId;
        return Results.Ok(new { revoked = await store.RevokeSessionsAsync(identity.User.Id, identity.User.Id, current, cancellationToken) });
    }

    private static async Task<IResult> SetRecoveryEmailAsync(
        RecoveryEmailRequest request, HttpContext context, CurrentIdentity identity, AccountRateLimits limits, AccountResetStore resets,
        AccountMailService mail, CancellationToken cancellationToken)
    {
        // Each one queues a mail, and the queue is shared with reset mail.
        if (!limits.TryAcquire(context, "recovery-email", identity.User.Id.ToString("N"))) return RateLimited();
        if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Length > 254 || !System.Net.Mail.MailAddress.TryCreate(request.Email, out _))
            return Results.BadRequest(new { error = "Enter a valid email address." });
        if (!await mail.IsConfiguredAsync(cancellationToken))
            return Results.Conflict(new { error = "Email recovery is not configured on this server.", code = "email_recovery_unavailable" });
        var email = request.Email.Trim();
        if (await resets.BeginEmailChangeAsync(identity.User.Id, email, cancellationToken) is not { } capability)
            return Results.Unauthorized();
        mail.QueueEmailVerification(email, capability);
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
            _ => ApiErrors.Missing("account")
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
        Guid accountId, AllowlistRequest request, CurrentIdentity identity, AccountStore store, CancellationToken cancellationToken) =>
        ChangeResult(await store.SetNetworkAllowlistAsync(identity.User.Id, accountId, request.Ranges ?? [], cancellationToken));

    private static IResult ChangeResult(AccountChange change) => change switch
    {
        AccountChange.Applied or AccountChange.Unchanged => Results.NoContent(),
        AccountChange.NotFound => ApiErrors.Missing("account"),
        AccountChange.LastAdministrator => Results.Conflict(new { error = "This would leave no usable Administrator.", code = "last_administrator" }),
        AccountChange.NotEligible => Results.Conflict(new { error = "This account's state does not allow that.", code = "not_eligible" }),
        AccountChange.Invalid => Results.BadRequest(new { error = "Use public or private CIDR ranges: not 0.0.0.0/0, ::/0, loopback, link-local or multicast." }),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

    private static async Task<IResult> ListAuditAsync(long? before, int? limit, string? area, Guid? account, AccountStore store, CancellationToken cancellationToken)
    {
        if (area is not null && (area.Length is 0 or > 64 || !area.All(character => char.IsAsciiLetterLower(character) || character is '.' or '_')))
            return Results.BadRequest(new { error = "area is an action's first part, such as account, session or mail." });
        return Results.Ok(await store.ListAuditAsync(before, Math.Clamp(limit ?? 100, 1, 500), area, account, cancellationToken));
    }

    private static async Task<IResult> GetMailSettingsAsync(AccountMailService mail, CancellationToken cancellationToken) =>
        Results.Ok(await mail.GetSettingsAsync(cancellationToken));

    private static async Task<IResult> PutMailSettingsAsync(
        MailSettingsRequest request, CurrentIdentity identity, AccountMailService mail, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Host) || request.Port is not (>= 1 and <= 65535)
            || !System.Net.Mail.MailAddress.TryCreate(request.FromAddress, out _))
            return Results.BadRequest(new { error = "A host, a port from 1 to 65535 and a valid sender address are required." });
        // What delivery can decrypt again: a longer one would be saved and then fail every message.
        if (request.Password is { } password && Encoding.UTF8.GetByteCount(password) > AccountMailService.MaximumPasswordBytes)
            return Results.BadRequest(new { error = $"The password is longer than {AccountMailService.MaximumPasswordBytes} bytes." });
        try
        {
            await mail.SaveSettingsAsync(identity.User.Id, request.Host.Trim(), request.Port.Value, request.Username, request.Password, request.FromAddress!, cancellationToken);
        }
        catch (CredentialProtectionException failure)
        {
            return Results.Json(new { error = $"The SMTP password cannot be saved. {failure.Message}", code = "credential_storage_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        return Results.NoContent();
    }

    // Recovery mail is sent after its response and a failure is only logged, so this is how an Administrator checks the settings.
    private static async Task<IResult> TestMailSettingsAsync(
        MailTestRequest request, HttpContext context, CurrentIdentity identity, AccountRateLimits limits, AccountMailService mail,
        AccountStore store, CancellationToken cancellationToken)
    {
        if (!limits.TryAcquire(context, "mail-test", identity.User.Id.ToString("N"))) return RateLimited();
        var to = request.To?.Trim();
        if (string.IsNullOrEmpty(to) || to.Length > 254 || !System.Net.Mail.MailAddress.TryCreate(to, out _))
            return Results.BadRequest(new { error = "Enter a valid email address." });
        if (!await mail.IsConfiguredAsync(cancellationToken))
            return Results.Conflict(new { error = "Save the mail settings first.", code = "email_recovery_unavailable" });
        var failure = await mail.SendTestAsync(to, cancellationToken);
        await store.AuditAsync(identity.User.Id, "mail.settings.test", null, "mail", failure is null ? "applied" : "failed", null, cancellationToken);
        return failure is null
            ? Results.NoContent()
            : Results.Json(new { error = failure, code = "mail_delivery_failed" }, statusCode: StatusCodes.Status502BadGateway);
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
        if (OwnerOriginGate.ReadPublicOrigin(configuration) is { } configured)
            return configured.GetLeftPart(UriPartial.Authority);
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
