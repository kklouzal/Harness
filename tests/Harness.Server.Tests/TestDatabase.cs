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
    internal const string RuntimeRole = "harness_test_runtime";
    private const string RawSetting = "HARNESS_TEST_POSTGRES";
    private static readonly Lazy<string?> Shared = new(ResolveConnectionString);
    private static readonly SemaphoreSlim MigrationGate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SharedAccounts = new(StringComparer.Ordinal);
    private static bool _sharedMigrated;

    // Fixtures log in as the schema owner, which row-level security does not bind, while all application
    // code assumes the restricted serving role, as production logs in as it. So every PostgreSQL test
    // exercises the policies, and a statement with no owner context fails its test instead of passing.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void AssumeRuntimeRole() => OwnerDb.TestAssumedRole = RuntimeRole;

    /// <summary>The run's own schema: concurrent runs and old leftovers in `public` cannot affect it.</summary>
    internal static string? ConnectionString => Shared.Value;

    private static string? ResolveConnectionString()
    {
        var raw = Environment.GetEnvironmentVariable(RawSetting);
        if (string.IsNullOrEmpty(raw)) return null;
        var schema = Environment.GetEnvironmentVariable("HARNESS_TEST_SCHEMA") ?? "harness_suite";
        using (var connection = new NpgsqlConnection(raw))
        {
            connection.Open();
            // CONNECT is what the production serving role logs in with; a role assumed after login has none of
            // its own, and pg_database_size (storage status) requires it.
            using var create = new NpgsqlCommand($"""
                CREATE SCHEMA IF NOT EXISTS "{schema}";
                DO $grant$ BEGIN
                    IF NOT has_database_privilege('{RuntimeRole}', current_database(), 'CONNECT') THEN
                        EXECUTE format('GRANT CONNECT ON DATABASE %I TO {RuntimeRole}', current_database());
                    END IF;
                END $grant$;
                """, connection);
            create.ExecuteNonQuery();
        }
        return new NpgsqlConnectionStringBuilder(raw) { SearchPath = $"{schema},public" }.ConnectionString;
    }

    /// <summary>
    /// What <see cref="RowLevelSecurity.GrantsSql"/> gives the serving role, for a schema or tables a test
    /// creates itself. Call it after the tables exist; a migration on the schema grants its own.
    /// </summary>
    internal static async Task GrantRuntimeAsync(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var grant = new NpgsqlCommand($"""
            GRANT USAGE ON SCHEMA "{schema}" TO {RuntimeRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "{schema}" TO {RuntimeRole};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA "{schema}" TO {RuntimeRole};
            GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA "{schema}" TO {RuntimeRole};
            """, connection);
        await grant.ExecuteNonQueryAsync();
    }

    private static bool IsShared(string? connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString).SearchPath == new NpgsqlConnectionStringBuilder(ConnectionString).SearchPath;

    /// <summary>
    /// The shared schema migrates once: a repeat takes exclusive locks in an order that deadlocks the suite's
    /// parallel classes. A schema a test made for itself migrates on every call, because that test is restarting,
    /// repairing or refusing through the schema path.
    /// </summary>
    internal static async Task EnsureMigratedAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var shared = IsShared(configuration.GetConnectionString("Postgres"));
        await MigrationGate.WaitAsync(cancellationToken);
        try
        {
            if (shared && _sharedMigrated) return;
            await DatabaseInitializer.MigrateAsync(configuration, cancellationToken);
            if (shared) _sharedMigrated = true;
        }
        finally { MigrationGate.Release(); }
    }

    internal static async Task<CurrentUser> InitializeAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var identityKey = configuration["TrustedLan:IdentityKey"] ?? "test-user";
        var displayName = configuration["TrustedLan:DisplayName"] ?? "Test User";
        var connectionString = configuration.GetConnectionString("Postgres")!;
        if (IsShared(connectionString) && !SharedAccounts.TryAdd(identityKey, 0))
            throw new InvalidOperationException(
                $"'{identityKey}' already initialized on the shared schema, which migrates once. Use a PrivatePostgresSchema to run the schema path again.");
        await EnsureMigratedAsync(configuration, cancellationToken);
        var user = await ProvisionAsync(connectionString, identityKey, displayName, cancellationToken);
        await BootstrapProvidersAsync(connectionString, configuration, cancellationToken);
        return user;
    }

    private static Task BootstrapProvidersAsync(
        string connectionString, IConfiguration configuration, CancellationToken cancellationToken) =>
        ImportForAccountsAsync(connectionString, (connection, transaction, token) =>
            ProviderRegistryStore.BootstrapAsync(connection, transaction, configuration, token), cancellationToken);

    /// <summary>What migration gives the accounts that exist then, for a test that needs the global deny defaults.</summary>
    internal static Task SeedGlobalDenyDefaultsAsync(string connectionString, CancellationToken cancellationToken = default) =>
        ImportForAccountsAsync(connectionString, DenyRuleStore.MigrateAsync, cancellationToken);

    // These imports cover every account in the schema, and other classes' teardown deletes theirs meanwhile: a row
    // read here can be gone by the foreign-key check, or locked in the opposite order. Neither concerns this account.
    private static async Task ImportForAccountsAsync(
        string connectionString, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> import, CancellationToken cancellationToken)
    {
        await MigrationGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                    await import(connection, transaction, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return;
                }
                catch (PostgresException error) when (attempt < 5
                    && error.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.DeadlockDetected)
                {
                }
            }
        }
        finally { MigrationGate.Release(); }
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
