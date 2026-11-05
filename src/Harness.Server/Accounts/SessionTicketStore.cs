using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

/// <summary>What the current request's session established, for gates that need more than claims.</summary>
internal sealed record SessionAuthority(
    Guid SessionId, Guid UserId, string Username, string DisplayName, string Role,
    long AuthorizationRevision, DateTimeOffset LastAuthenticatedAt, long InvalidationSequence);

/// <summary>The credentials or authorization a login verified changed before its session was stored: the login gets nothing.</summary>
internal sealed class AccountSessionRefusedException() : Exception("The account changed while it signed in.");

internal static class AccountSessionLimits
{
    internal static readonly TimeSpan IdleLifetime = TimeSpan.FromHours(12);
    internal static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromDays(7);
    internal static readonly TimeSpan FreshAuthenticationWindow = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan InteractiveTouchInterval = TimeSpan.FromMinutes(5);
}

/// <summary>
/// The server-side browser session. The cookie holds only a protected reference; PostgreSQL holds a
/// hash of that reference plus the protected ticket, so a database copy alone cannot authenticate.
/// <see cref="RetrieveAsync(string, HttpContext, CancellationToken)"/> runs on every authenticated
/// request and is the one place current authority is checked: revocation, both expiries, the captured
/// credential and authorization revisions, and the account's state. Renewal never creates or revives a
/// row and never extends the original absolute deadline.
/// </summary>
internal sealed class SessionTicketStore(
    IConfiguration configuration, IDataProtectionProvider dataProtection, TimeProvider timeProvider,
    AccountAuthorityRegistry authorityRegistry) : ITicketStore
{
    internal const string AuthorityItem = "Harness.SessionAuthority";
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Harness.UserSessions.Ticket.v1");
    private static readonly TicketSerializer Serializer = TicketSerializer.Default;

    public Task<string> StoreAsync(AuthenticationTicket ticket) =>
        StoreAsync(ticket, CancellationToken.None);

    public Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken) =>
        StoreAsync(ticket, null!, cancellationToken);

    public async Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var userId = Guid.Parse(ticket.Principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var sessionId = Guid.Parse(ticket.Principal.FindFirstValue(AccountClaims.SessionContext)!);
        // The values the password was verified against, never what the rows hold now: a reset or role change committing during
        // the login must leave it without a session, not with one carrying the new values (AC77).
        var stamp = TakeClaim(ticket.Principal, AccountClaims.VerifiedSecurityStamp);
        var revision = long.Parse(TakeClaim(ticket.Principal, AccountClaims.VerifiedAuthorizationRevision), System.Globalization.CultureInfo.InvariantCulture);
        var key = AccountCapability.Create();
        var now = timeProvider.GetUtcNow();
        var absolute = now + AccountSessionLimits.AbsoluteLifetime;
        ticket.Properties.IssuedUtc = now;
        ticket.Properties.ExpiresUtc = absolute;
        ticket.Properties.IsPersistent = true;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO user_sessions (id, key_hash, user_id, ticket, security_stamp, authorization_revision,
                created_at, absolute_expires_at, last_interactive_at, last_authenticated_at, client_label)
            SELECT @id, @key_hash, u.id, @ticket, c.security_stamp, u.authorization_revision, @now, @absolute, @now, @now, @label
            FROM users u JOIN user_credentials c ON c.user_id = u.id
            WHERE u.id = @user AND u.state = 'active' AND c.security_stamp = @stamp AND u.authorization_revision = @revision
            """, connection);
        command.Parameters.AddWithValue("id", sessionId);
        command.Parameters.AddWithValue("stamp", stamp);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("key_hash", AccountCapability.Hash(key));
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("ticket", _protector.Protect(Serializer.Serialize(ticket)));
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("absolute", absolute);
        command.Parameters.AddWithValue("label", (object?)ClientLabel(httpContext) ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new AccountSessionRefusedException();
        return key;
    }

    // Removed before the ticket is serialized, so the stored ticket never holds the stamp.
    private static string TakeClaim(ClaimsPrincipal principal, string type)
    {
        foreach (var identity in principal.Identities)
            if (identity.FindFirst(type) is { } claim)
            {
                identity.RemoveClaim(claim);
                return claim.Value;
            }
        throw new AccountSessionRefusedException();
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) => RenewAsync(key, ticket, CancellationToken.None);

    public Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken) =>
        RenewAsync(key, ticket, null!, cancellationToken);

    // A conditional update of a live row of the ticket's own account: a response finishing after logout or a
    // security change finds nothing to update. The absolute deadline is a separate column this statement never writes.
    public async Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE user_sessions s SET ticket = @ticket
            FROM users u JOIN user_credentials c ON c.user_id = u.id
            WHERE s.key_hash = @key_hash AND s.user_id = u.id AND s.user_id = @ticket_user AND s.revoked_at IS NULL
              AND s.absolute_expires_at > @now
              AND s.security_stamp = c.security_stamp AND s.authorization_revision = u.authorization_revision
            """, connection);
        command.Parameters.AddWithValue("key_hash", AccountCapability.Hash(key));
        command.Parameters.AddWithValue("ticket_user", Guid.Parse(ticket.Principal.FindFirstValue(ClaimTypes.NameIdentifier)!));
        command.Parameters.AddWithValue("ticket", _protector.Protect(Serializer.Serialize(ticket)));
        command.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveAsync(key, CancellationToken.None);

    public Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken) =>
        RetrieveAsync(key, null!, cancellationToken);

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        // Before the read: see AccountAuthorityRegistry.InvalidationSequence.
        var sequence = authorityRegistry.InvalidationSequence;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT s.ticket, s.id, u.id, u.username, u.display_name, u.role, u.authorization_revision, s.last_authenticated_at
            FROM user_sessions s
            JOIN users u ON u.id = s.user_id
            JOIN user_credentials c ON c.user_id = u.id
            WHERE s.key_hash = @key_hash AND s.revoked_at IS NULL
              AND s.absolute_expires_at > @now AND s.last_interactive_at > @idle_floor
              AND s.security_stamp = c.security_stamp AND s.authorization_revision = u.authorization_revision
              AND u.state = 'active'
            """, connection);
        command.Parameters.AddWithValue("key_hash", AccountCapability.Hash(key));
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("idle_floor", now - AccountSessionLimits.IdleLifetime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var protectedTicket = reader.GetFieldValue<byte[]>(0);
        var authority = new SessionAuthority(reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetInt64(6), reader.GetFieldValue<DateTimeOffset>(7), sequence);
        byte[] serialized;
        try { serialized = _protector.Unprotect(protectedTicket); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
        var ticket = Serializer.Deserialize(serialized);
        if (ticket is null) return null;
        // The role is read here, not from the ticket: the ticket's claims are never authority.
        var identity = new ClaimsIdentity(ticket.Principal.Identity, null, AccountAuthentication.Scheme, ClaimTypes.NameIdentifier, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Role, authority.Role));
        httpContext?.Items[AuthorityItem] = authority;
        return new AuthenticationTicket(new ClaimsPrincipal(identity), ticket.Properties, ticket.AuthenticationScheme);
    }

    public Task RemoveAsync(string key) => RemoveAsync(key, CancellationToken.None);

    public Task RemoveAsync(string key, CancellationToken cancellationToken) => RemoveAsync(key, null!, cancellationToken);

    public async Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE user_sessions SET revoked_at = clock_timestamp() WHERE key_hash = @key_hash AND revoked_at IS NULL", connection);
        command.Parameters.AddWithValue("key_hash", AccountCapability.Hash(key));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? ClientLabel(HttpContext? context)
    {
        var agent = context?.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrEmpty(agent)) return null;
        var sanitized = new string(agent.Where(ch => !char.IsControl(ch)).Take(128).ToArray());
        return sanitized.Length == 0 ? null : sanitized;
    }
}

/// <summary>Adapts the store's cookie options: the store needs DI, the cookie handler only needs the instance.</summary>
internal sealed class ConfigureSessionCookie(SessionTicketStore store)
    : Microsoft.Extensions.Options.IPostConfigureOptions<CookieAuthenticationOptions>
{
    public void PostConfigure(string? name, CookieAuthenticationOptions options)
    {
        if (name == AccountAuthentication.Scheme) options.SessionStore = store;
    }
}
