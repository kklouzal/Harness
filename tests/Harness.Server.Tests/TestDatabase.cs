using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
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
    private static readonly HashSet<string> Migrated = new(StringComparer.Ordinal);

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
            using var create = new NpgsqlCommand($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"", connection);
            create.ExecuteNonQuery();
        }
        return new NpgsqlConnectionStringBuilder(raw) { SearchPath = $"{schema},public" }.ConnectionString;
    }

    internal static async Task<CurrentUser> InitializeAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var identityKey = configuration["TrustedLan:IdentityKey"] ?? "test-user";
        var displayName = configuration["TrustedLan:DisplayName"] ?? "Test User";
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var instanceScoped = connectionString == InstanceScope.ConnectionString;
        await EnsureMigratedAsync(configuration, connectionString, cancellationToken);
        if (instanceScoped) await InstanceScope.ResetForCurrentTestAsync(connectionString, cancellationToken);
        var user = await ProvisionAsync(connectionString, identityKey, displayName, cancellationToken);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (instanceScoped)
            await ProviderRegistryStore.ImportConfiguredServicesAsync(connection, transaction, configuration, cancellationToken);
        else
            await PreferOwnSharedChatProviderAsync(connection, transaction, user.Id, configuration, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return user;
    }

    /// <summary>
    /// The migration runs once per schema with the provider sections left out, because its one import belongs to no test.
    /// The shared schema is then marked imported: classes run there in parallel, so none may hold the instance's defaults.
    /// </summary>
    internal static async Task EnsureMigratedAsync(IConfiguration configuration, string connectionString, CancellationToken cancellationToken)
    {
        // A repeated migration takes exclusive locks the suite's parallel classes would wait on, so one per schema.
        await MigrationGate.WaitAsync(cancellationToken);
        try
        {
            if (!Migrated.Add(connectionString)) return;
            await DatabaseInitializer.MigrateAsync(WithoutProviderSections(configuration), cancellationToken);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var imported = new NpgsqlCommand(
                "UPDATE provider_registry_imports SET chat_imported=TRUE, goal_ledger_imported=TRUE, compaction_imported=TRUE, embedding_imported=TRUE", connection);
            await imported.ExecuteNonQueryAsync(cancellationToken);
        }
        finally { MigrationGate.Release(); }
    }

    private static readonly string[] ProviderSections = ["LlamaCpp:", "Compaction:", "Embeddings:", "GoalLedger:BaseUrl", "GoalLedger:Model", "GoalLedger:RequestTimeoutSeconds", "GoalLedger:ProviderType"];

    internal static IConfiguration WithoutProviderSections(IConfiguration configuration) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(configuration.AsEnumerable().Where(item =>
                !ProviderSections.Any(section => item.Key.StartsWith(section, StringComparison.OrdinalIgnoreCase))))
            .Build();

    // A test's chat configuration becomes a shared provider row, as the import would make it, reached through this owner's
    // private preference. So owners running in parallel each get their own, and the instance row stays untouched.
    private static async Task PreferOwnSharedChatProviderAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, IConfiguration configuration, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration["LlamaCpp:BaseUrl"]) || string.IsNullOrWhiteSpace(configuration["LlamaCpp:Model"])
            || string.IsNullOrWhiteSpace(configuration["LlamaCpp:RequestTimeoutSeconds"])) return;
        await using (var existing = new NpgsqlCommand("SELECT 1 FROM provider_defaults WHERE owner_user_id=@owner", connection, transaction))
        {
            existing.Parameters.AddWithValue("owner", owner);
            if (await existing.ExecuteScalarAsync(cancellationToken) is not null) return;
        }
        var chat = LlamaCppSettings.FromConfiguration(configuration);
        var id = Guid.NewGuid();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@id, NULL, 'Default llama.cpp', 'llama.cpp', @base_url, @model, @timeout, TRUE, 0, jsonb_build_object('baseUrl', @base_url::text));
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id) VALUES (@owner, @id);
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("owner", owner);
        insert.Parameters.AddWithValue("base_url", chat.BaseUrl.AbsoluteUri);
        insert.Parameters.AddWithValue("model", chat.Model);
        insert.Parameters.AddWithValue("timeout", (int)chat.RequestTimeout.TotalSeconds);
        await insert.ExecuteNonQueryAsync(cancellationToken);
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

/// <summary>
/// Tests of what exists once per instance: the defaults row, the shared catalog as a whole, global rules and templates.
/// They need a schema nothing else writes to, and one test at a time in it, so they join this collection and use
/// <see cref="ConnectionString"/>. Each test starts from an empty instance and its own configuration lands through the
/// real import, the way a deployment's does. Tests elsewhere still reach a shared provider through a private preference.
/// </summary>
[Xunit.CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InstanceScope
{
    internal const string Name = "Instance-scoped configuration";
    private static readonly Lazy<string?> Schema = new(() =>
    {
        if (TestDatabase.ConnectionString is not { } shared) return null;
        var builder = new NpgsqlConnectionStringBuilder(shared);
        var name = builder.SearchPath!.Split(',')[0].Trim('"') + "_instance";
        using (var connection = new NpgsqlConnection(shared))
        {
            connection.Open();
            using var create = new NpgsqlCommand($"CREATE SCHEMA IF NOT EXISTS \"{name}\"", connection);
            create.ExecuteNonQuery();
        }
        builder.SearchPath = $"{name},public";
        return builder.ConnectionString;
    });

    private static string? _resetFor;

    internal static string? ConnectionString => Schema.Value;

    internal static async Task ResetForCurrentTestAsync(string connectionString, CancellationToken cancellationToken)
    {
        var test = TestContext.Current.Test?.UniqueID;
        if (test is null || test == _resetFor) return;
        _resetFor = test;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var reset = new NpgsqlCommand("""
            TRUNCATE users, providers, provider_defaults, provider_retirements, provider_maintenance_requests,
                command_templates, deny_rules, deny_rule_seeds, managed_attachment_retirements CASCADE;
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL);
            UPDATE provider_registry_imports SET chat_imported=FALSE, goal_ledger_imported=FALSE, compaction_imported=FALSE, embedding_imported=FALSE;
            """, connection, transaction))
            await reset.ExecuteNonQueryAsync(cancellationToken);
        await DenyRuleStore.MigrateAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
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
