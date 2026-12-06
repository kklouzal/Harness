using Microsoft.Extensions.DependencyInjection;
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

/// <summary>Drops the run's per-class schemas when the assembly finishes.</summary>
public sealed class TestSchemaCleanup : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await TestDatabase.DropClassSchemasAsync();
}

/// <summary>
/// Applies the one schema path and provisions the test's account. A test names its owner with
/// <c>TestDatabase:IdentityKey</c>; the key maps to a stable username, so a repeat call finds the same row.
/// </summary>
internal static class TestDatabase
{
    internal const string RuntimeRole = "harness_test_runtime";
    private const string RawSetting = "HARNESS_TEST_POSTGRES";
    private static readonly Lazy<string?> Base = new(ResolveBaseConnectionString);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<string>> ClassSchemas = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SuiteSearchPaths = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim MigrationGate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Database, string SearchPath, string IdentityKey), byte> SharedAccounts = new();
    // Set by scripts/with-local-test-postgres: a database to copy, holding the extension and nothing else.
    private const string TemplateSetting = "HARNESS_TEST_TEMPLATE_DATABASE";
    private static readonly Lazy<string?> RunTemplate = new(CreateRunTemplate);
    private static readonly HashSet<string> Migrated = new(StringComparer.Ordinal);
    // scripts/with-local-test-postgres names each run lrun_<12 hex> and, on every start, drops the objects of runs
    // whose name no session holds this lock on. Held (shared: several processes may share a run) from before this
    // process creates anything until it exits, on a connection of its own; the lock ends with the session, so a killed
    // run's objects become reclaimable and a live run's never are.
    private static NpgsqlConnection? _runLease;
    internal const string RunLeaseSql = "SELECT pg_advisory_lock_shared(hashtext('harness-test-run'), hashtext(@run))";

    // Fixtures log in as the schema owner, which row-level security does not bind, while all application
    // code assumes the restricted serving role, as production logs in as it. So every PostgreSQL test
    // exercises the policies, and a statement with no owner context fails its test instead of passing.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void AssumeRuntimeRole() => OwnerDb.TestAssumedRole = RuntimeRole;

    /// <summary>
    /// The current test class's own schema, created empty the first time the class asks and migrated once on first
    /// initialization. Test classes run in parallel, and many of them test work selection across every owner
    /// (queues, workers, retention sweeps), so each class gets the instance to itself the way the serial suite gave it
    /// the whole schema; tests inside one class still run one at a time. Outside a test class (discovery) it is the
    /// run's base schema. Concurrent runs and old leftovers cannot affect either: wrappers give each run its own base.
    /// </summary>
    internal static string? ConnectionString
    {
        get
        {
            if (Base.Value is not { } baseConnection) return null;
            var testClass = TestContext.Current.TestClass?.TestClassName;
            return testClass is null ? baseConnection : ClassSchemas.GetOrAdd(testClass,
                name => new Lazy<string>(() => CreateClassSchema(baseConnection, name))).Value;
        }
    }

    /// <summary>The run's base schema: <c>HARNESS_TEST_SCHEMA</c>, or <c>harness_suite</c>.</summary>
    internal static string? BaseConnectionString => Base.Value;

    private static string? ResolveBaseConnectionString()
    {
        var raw = Environment.GetEnvironmentVariable(RawSetting);
        if (string.IsNullOrEmpty(raw)) return null;
        var schema = Environment.GetEnvironmentVariable("HARNESS_TEST_SCHEMA") ?? "harness_suite";
        // Room for the per-class suffix within PostgreSQL's 63-byte identifiers.
        if (schema.Length > 40 || !System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]*$"))
            throw new InvalidOperationException("HARNESS_TEST_SCHEMA must be a lowercase identifier of at most 40 characters.");
        if (System.Text.RegularExpressions.Regex.IsMatch(schema, "^lrun_[0-9a-f]{12}$"))
        {
            var lease = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(raw) { Pooling = false }.ConnectionString);
            lease.Open();
            using var hold = new NpgsqlCommand(RunLeaseSql, lease);
            hold.Parameters.AddWithValue("run", schema);
            hold.ExecuteNonQuery();
            _runLease = lease;
        }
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
        // Classes run in parallel, each with its own pool, so idle connections are closed soon rather than held
        // for Npgsql's default five minutes by every class that has finished.
        var builder = new NpgsqlConnectionStringBuilder(raw)
        {
            SearchPath = $"{schema},public",
            ConnectionIdleLifetime = 10,
            ConnectionPruningInterval = 5
        };
        SuiteSearchPaths.TryAdd(builder.SearchPath, 0);
        return builder.ConnectionString;
    }

    // Several test processes can share one base name: parallel loops inside one wrapper, or runs without a wrapper,
    // which all use harness_suite. Each class name and template is also this process's, or one process's start (which
    // drops a same-named leftover) and end would drop the copies another process is still using.
    private static readonly string ProcessTag = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    /// <summary>
    /// This process's per-class schema names: the base, this process's tag, and a digest of the class name, each
    /// after an underscore (at most 60 bytes).
    /// </summary>
    internal static string ClassSchemaName(string baseSchema, string testClass) =>
        baseSchema + "_" + ProcessTag + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(testClass)))[..12];

    private static string CreateClassSchema(string baseConnection, string testClass)
    {
        var builder = new NpgsqlConnectionStringBuilder(baseConnection);
        var baseSchema = builder.SearchPath!.Split(',')[0];
        var name = ClassSchemaName(baseSchema, testClass);
        if (RunTemplate.Value is { } template)
        {
            // A copy of the run's migrated template, as its own database: the base schema name in it is the class's.
            using (var connection = new NpgsqlConnection(baseConnection))
            {
                connection.Open();
                // A leftover of an interrupted run: its sessions ended with it.
                using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{name}" """, connection);
                drop.ExecuteNonQuery();
                using var create = new NpgsqlCommand($"""CREATE DATABASE "{name}" TEMPLATE "{template}" """, connection);
                create.ExecuteNonQuery();
            }
            builder.Database = name;
            builder.ApplicationName = name;
            var copy = builder.ConnectionString;
            MigrationGate.Wait();
            try { Migrated.Add(copy); }
            finally { MigrationGate.Release(); }
            return copy;
        }
        using (var connection = new NpgsqlConnection(baseConnection))
        {
            connection.Open();
            // A leftover of an interrupted run with the same base starts over, so no class sees another run's rows.
            using var create = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{name}" CASCADE; CREATE SCHEMA "{name}";""", connection);
            create.ExecuteNonQuery();
        }
        builder.SearchPath = $"{name},public";
        // The class's sessions carry its schema name, so a test that waits for "some session blocked on X" can tell
        // its own sessions from other classes' running at the same time: application_name = current_setting('application_name').
        builder.ApplicationName = name;
        SuiteSearchPaths.TryAdd(builder.SearchPath, 0);
        return builder.ConnectionString;
    }

    /// <summary>
    /// With <c>HARNESS_TEST_TEMPLATE_DATABASE</c> (local runs only: it needs CREATEDB), each class gets a copy of one
    /// database whose base schema this run migrated once, instead of a schema it migrates itself: the copy takes tens of
    /// milliseconds, a migration about a second under the product's one migration lock. The copy is exactly what the
    /// migration leaves (provider imports marked done, as <see cref="EnsureMigratedAsync"/> marks them). The migration
    /// path itself stays tested by every test that migrates a schema of its own (PrivatePostgresSchema, instance schemas).
    /// </summary>
    private static string? CreateRunTemplate()
    {
        if (Environment.GetEnvironmentVariable(TemplateSetting) is not { Length: > 0 } source || Base.Value is not { } baseConnection)
            return null;
        var builder = new NpgsqlConnectionStringBuilder(baseConnection);
        var schema = builder.SearchPath!.Split(',')[0];
        var name = schema + "_" + ProcessTag + "_t";
        using (var connection = new NpgsqlConnection(baseConnection))
        {
            connection.Open();
            // A leftover of an interrupted run: its sessions ended with it.
            using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{name}" """, connection);
            drop.ExecuteNonQuery();
            using var create = new NpgsqlCommand($"""CREATE DATABASE "{name}" TEMPLATE "{source}" """, connection);
            create.ExecuteNonQuery();
        }
        builder.Database = name;
        builder.Pooling = false;
        var template = builder.ConnectionString;
        Task.Run(async () =>
        {
            await using (var connection = new NpgsqlConnection(template))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"""CREATE SCHEMA "{schema}" """, connection);
                await create.ExecuteNonQueryAsync();
            }
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection([new KeyValuePair<string, string?>("ConnectionStrings:Postgres", template)]).Build();
            await DatabaseInitializer.MigrateAsync(configuration);
            await using (var connection = new NpgsqlConnection(template))
            {
                await connection.OpenAsync();
                await using var imported = new NpgsqlCommand(
                    "UPDATE provider_registry_imports SET chat_imported=TRUE, goal_ledger_imported=TRUE, compaction_imported=TRUE, embedding_imported=TRUE", connection);
                await imported.ExecuteNonQueryAsync();
            }
        }).GetAwaiter().GetResult();
        // Copies need a template no session is connected to; it was unpooled, so none is.
        return name;
    }

    /// <summary>Drops the per-class schemas this process created; the base schema belongs to the wrapper that named it.</summary>
    internal static async Task DropClassSchemasAsync()
    {
        if (Base.IsValueCreated is false || Base.Value is not { } baseConnection) return;
        NpgsqlConnection.ClearAllPools();
        if (RunTemplate.IsValueCreated && RunTemplate.Value is { } template)
        {
            var databases = ClassSchemas.Values.Where(schema => schema.IsValueCreated)
                .Select(schema => new NpgsqlConnectionStringBuilder(schema.Value).Database!).Append(template).ToArray();
            await Parallel.ForEachAsync(databases, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (name, token) =>
            {
                await using var connection = new NpgsqlConnection(baseConnection);
                await connection.OpenAsync(token);
                // A plain drop also stops an autovacuum worker in the database, which FORCE may not terminate for a
                // non-superuser; FORCE is for a session of this run still connected (a test's leaked connection).
                try
                {
                    await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{name}" """, connection);
                    await drop.ExecuteNonQueryAsync(token);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ObjectInUse)
                {
                    await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{name}" WITH (FORCE)""", connection);
                    await drop.ExecuteNonQueryAsync(token);
                }
            });
            return;
        }
        // Instance schemas first: theirs are named after the class schemas.
        var names = InstanceScope.CreatedSchemas.Concat(ClassSchemas.Values.Where(schema => schema.IsValueCreated)
            .Select(schema => new NpgsqlConnectionStringBuilder(schema.Value).SearchPath!.Split(',')[0])).ToArray();
        if (names.Length == 0) return;
        // A migrated schema holds thousands of relation and object locks until its DROP commits.
        // Autocommit each drop before starting the next so cleanup uses one schema's lock budget.
        await using var cleanupConnection = new NpgsqlConnection(baseConnection);
        await cleanupConnection.OpenAsync();
        foreach (var name in names)
        {
            await using var drop = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{name}" CASCADE""", cleanupConnection);
            await drop.ExecuteNonQueryAsync();
        }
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

    private static string? SearchPath(string? connectionString) => new NpgsqlConnectionStringBuilder(connectionString).SearchPath;

    /// <summary>A suite schema (the base or a class's), as opposed to one a test made for itself.</summary>
    private static bool IsShared(string? connectionString) =>
        SearchPath(connectionString) is { } searchPath && SuiteSearchPaths.ContainsKey(searchPath);

    internal static async Task<CurrentUser> InitializeAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var identityKey = configuration["TestDatabase:IdentityKey"] ?? "test-user";
        var displayName = configuration["TestDatabase:DisplayName"] ?? "Test User";
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var instanceScoped = InstanceScope.Is(connectionString);
        if (IsShared(connectionString) && !SharedAccounts.TryAdd(
                (new NpgsqlConnectionStringBuilder(connectionString).Database ?? "", SearchPath(connectionString)!, identityKey), 0))
            throw new InvalidOperationException(
                $"'{identityKey}' already initialized on the shared schema, which migrates once. Use a PrivatePostgresSchema to run the schema path again.");
        await EnsureMigratedAsync(configuration, cancellationToken);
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
    /// The shared and instance schemas migrate once: a repeat takes exclusive locks in an order that deadlocks the suite's
    /// parallel classes. A schema a test made for itself migrates on every call, because that test is restarting,
    /// repairing or refusing through the schema path. The provider sections stay out, because the migration's one import
    /// belongs to no test; each schema is then marked imported, and a test's own provider arrives after it.
    /// </summary>
    internal static async Task EnsureMigratedAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var connectionString = configuration.GetConnectionString("Postgres")!;
        var once = IsShared(connectionString) || InstanceScope.Is(connectionString);
        await MigrationGate.WaitAsync(cancellationToken);
        try
        {
            if (once && !Migrated.Add(connectionString)) return;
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
/// They need a schema nothing else writes to, so each such test class gets one of its own beside its class schema
/// (<see cref="ConnectionString"/>), and its tests run one at a time in it as every class's do. Each test starts from an
/// empty instance and its own configuration lands through the real import, the way a deployment's does. Tests
/// elsewhere still reach a shared provider through a private preference.
/// </summary>
public sealed class InstanceScope
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<string>> Schemas = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ResetFor = new(StringComparer.Ordinal);

    /// <summary>The current test class's instance schema: its class schema's name with <c>_i</c>, created empty on first use.</summary>
    internal static string? ConnectionString
    {
        get
        {
            if (TestDatabase.ConnectionString is not { } classConnection) return null;
            return Schemas.GetOrAdd(classConnection, shared => new Lazy<string>(() =>
            {
                var builder = new NpgsqlConnectionStringBuilder(shared);
                var name = builder.SearchPath!.Split(',')[0].Trim('"') + "_i";
                using (var connection = new NpgsqlConnection(shared))
                {
                    connection.Open();
                    using var create = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{name}" CASCADE; CREATE SCHEMA "{name}";""", connection);
                    create.ExecuteNonQuery();
                }
                builder.SearchPath = $"{name},public";
                return builder.ConnectionString;
            })).Value;
        }
    }

    /// <summary>Whether this is a class's instance schema, without creating one for the asking class.</summary>
    internal static bool Is(string? connectionString) =>
        connectionString is not null && Schemas.Values.Any(schema => schema.IsValueCreated && schema.Value == connectionString);

    internal static IEnumerable<string> CreatedSchemas => Schemas.Values.Where(schema => schema.IsValueCreated)
        .Select(schema => new NpgsqlConnectionStringBuilder(schema.Value).SearchPath!.Split(',')[0]);

    internal static async Task ResetForCurrentTestAsync(string connectionString, CancellationToken cancellationToken)
    {
        var test = TestContext.Current.Test?.UniqueID;
        if (test is null || ResetFor.TryGetValue(connectionString, out var last) && last == test) return;
        ResetFor[connectionString] = test;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var reset = new NpgsqlCommand("""
            TRUNCATE users, providers, provider_defaults, provider_retirements, provider_maintenance_requests,
                command_templates, deny_rules, deny_rule_seeds, managed_attachment_retirements, mcp_servers CASCADE;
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
            SessionContext, user.Id, user.DisplayName, user.DisplayName, user.Role, 1, DateTimeOffset.UtcNow,
            Context.RequestServices.GetRequiredService<AccountAuthorityRegistry>().InvalidationSequence);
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
