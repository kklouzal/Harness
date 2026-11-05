using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace Harness.Server.Tests;

/// <summary>
/// Applies the one schema path and provisions the test's account. A test names its owner with
/// <c>TrustedLan:IdentityKey</c>; the key maps to a stable username, so a repeat call finds the same row.
/// </summary>
internal static class TestDatabase
{
    internal static async Task<CurrentUser> InitializeAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var identityKey = configuration["TrustedLan:IdentityKey"] ?? "test-user";
        var displayName = configuration["TrustedLan:DisplayName"] ?? "Test User";
        var connectionString = configuration.GetConnectionString("Postgres")!;
        // The account exists before migration, because provider import still seeds every existing user.
        await DatabaseInitializer.MigrateAsync(configuration, cancellationToken);
        var user = await ProvisionAsync(connectionString, identityKey, displayName, cancellationToken);
        await DatabaseInitializer.MigrateAsync(configuration, cancellationToken);
        return user;
    }

    internal static async Task<CurrentUser> ProvisionAsync(
        string connectionString, string identityKey, string displayName, CancellationToken cancellationToken = default)
    {
        var username = "t-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identityKey)))[..40];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid id;
        await using (var command = new NpgsqlCommand("""
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, activated_at)
            VALUES (@id, @username, @username, @display, 'Administrator', 'active', @stamp, 'invited', clock_timestamp())
            ON CONFLICT (normalized_username) DO UPDATE SET display_name = EXCLUDED.display_name
            RETURNING id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("username", username);
            command.Parameters.AddWithValue("display", displayName);
            command.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            id = (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        await using (var credentials = new NpgsqlCommand("""
            INSERT INTO user_credentials (user_id, security_stamp) VALUES (@id, @stamp)
            ON CONFLICT (user_id) DO NOTHING
            """, connection, transaction))
        {
            credentials.Parameters.AddWithValue("id", id);
            credentials.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            await credentials.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new CurrentUser(id, displayName, AccountRoles.Administrator);
    }
}

/// <summary>Stands in for login in ordinary endpoint tests: the request is the factory's fixed test account.</summary>
internal sealed class TestAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string SchemeName = "HarnessTest";
    internal static readonly Guid SessionContext = Guid.Parse("00000000-0000-4000-8000-00000000c0de");

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = Context.RequestServices.GetService(typeof(CurrentIdentity)) as CurrentIdentity;
        CurrentUser user;
        try { user = identity!.User; }
        catch (InvalidOperationException) { return Task.FromResult(AuthenticateResult.NoResult()); }
        Context.Items[SessionTicketStore.AuthorityItem] = new SessionAuthority(
            SessionContext, user.Id, user.DisplayName, user.DisplayName, user.Role, 1, DateTimeOffset.UtcNow);
        var claims = new ClaimsIdentity(SchemeName, ClaimTypes.NameIdentifier, ClaimTypes.Role);
        claims.AddClaim(new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")));
        claims.AddClaim(new Claim(ClaimTypes.Role, user.Role));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(claims), SchemeName)));
    }
}

internal sealed class NoAntiforgery : IAntiforgery
{
    public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => new("test", "test", "test", "test");
    public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => new("test", "test", "test", "test");
    public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
    public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
    public void SetCookieTokenAndHeader(HttpContext httpContext) { }
}
