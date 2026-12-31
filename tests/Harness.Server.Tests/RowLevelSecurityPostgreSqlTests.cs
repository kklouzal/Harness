using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The database backstop itself (spec 8.1, AC14-AC18), through the restricted serving role.
public sealed class RowLevelSecurityPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private const string Role = "harness_test_runtime";

    private string Owner => schema.ConnectionString;
    private string Runtime => schema.RuntimeConnectionString;

    private async Task MigrateAsync()
    {
        await DatabaseInitializer.MigrateAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Owner,
            [RowLevelSecurity.RuntimeRoleSetting] = Role,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build());
    }

    private async Task<(Guid Alice, Guid Bob, Guid AliceAgent)> TwoOwnersAsync()
    {
        var alice = await TestDatabase.ProvisionAsync(Owner, "rls-" + Guid.NewGuid(), "Alice");
        var bob = await TestDatabase.ProvisionAsync(Owner, "rls-" + Guid.NewGuid(), "Bob");
        var agent = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var insert = new NpgsqlCommand("INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, 'Private', 'Prompt')", connection);
        insert.Parameters.AddWithValue("id", agent);
        insert.Parameters.AddWithValue("owner", alice.Id);
        await insert.ExecuteNonQueryAsync();
        return (alice.Id, bob.Id, agent);
    }

    // Conversations need a chat default, which a provisioned account gets from the provider import.
    private async Task<(Guid Alice, Guid Bob, Guid AliceAgent)> TwoProvidedOwnersAsync()
    {
        var alice = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Owner, "rls-" + Guid.NewGuid(), "Alice"));
        var bob = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Owner, "rls-" + Guid.NewGuid(), "Bob"));
        var agent = Guid.NewGuid();
        await ExecuteAsOwnerRoleAsync("INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, 'Private', 'Prompt')",
            ("id", agent), ("owner", alice.Id));
        return (alice.Id, bob.Id, agent);
    }

    // A connection that breaks inside an owner transaction ends the transaction with it. Disposing the scope afterwards must
    // let the failure that broke it propagate (C6): a cleanup error in its place hides the cause from every caller.
    [PostgreSqlFact]
    public async Task AnOwnerTransactionWhoseConnectionBrokeDisposesWithoutReplacingTheFailure()
    {
        await MigrateAsync();
        var (alice, _, _) = await TwoOwnersAsync();
        foreach (var commitOnDispose in new[] { false, true })
        {
            var scope = commitOnDispose
                ? await OwnerDb.ScopeAsync(Runtime, alice, TestContext.Current.CancellationToken)
                : await OwnerDb.BeginAsync(Runtime, alice, TestContext.Current.CancellationToken);
            await using (var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(pg_backend_pid())", scope.Connection, scope.Transaction))
                await Assert.ThrowsAnyAsync<NpgsqlException>(() => terminate.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            await scope.DisposeAsync();
        }
    }

    // A caller may end its scope early (before slow work), either whole or by its transaction and connection, and still hold it
    // in an `await using`. The later dispose comes after the connection went back to the pool, where another request's
    // transaction may now be using it, through the very transaction object Npgsql reuses: it must touch nothing.
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EndingAnOwnerTransactionEarlyLeavesTheNextUserOfItsConnectionAlone(bool byParts, bool commitOnDispose)
    {
        await MigrateAsync();
        var (alice, _, agent) = await TwoOwnersAsync();
        var token = TestContext.Current.CancellationToken;
        // A pool of its own with one connection: the next request gets the very connector the first released, whatever else
        // runs in this process.
        var runtime = new NpgsqlConnectionStringBuilder(Runtime)
        { ApplicationName = $"harness-recycled-{Guid.NewGuid():N}", MaxPoolSize = 1 }.ConnectionString;
        var first = commitOnDispose ? await OwnerDb.ScopeAsync(runtime, alice, token) : await OwnerDb.BeginAsync(runtime, alice, token);
        var pid = (int)(await new NpgsqlCommand("SELECT pg_backend_pid()", first.Connection, first.Transaction).ExecuteScalarAsync(token))!;
        if (byParts)
        {
            await first.Transaction.CommitAsync(token);
            await first.Transaction.DisposeAsync();
            await first.Connection.DisposeAsync();
        }
        else
        {
            await first.CommitAsync(token);
            await first.DisposeAsync();
        }
        await using var next = await OwnerDb.BeginAsync(runtime, alice, token);
        // The pool hands the same physical connection to the next request, which is the case that matters.
        Assert.Equal(pid, (int)(await new NpgsqlCommand("SELECT pg_backend_pid()", next.Connection, next.Transaction).ExecuteScalarAsync(token))!);
        await using (var rename = new NpgsqlCommand("UPDATE agents SET name='Renamed' WHERE id=@id", next.Connection, next.Transaction))
        {
            rename.Parameters.AddWithValue("id", agent);
            Assert.Equal(1, await rename.ExecuteNonQueryAsync(token));
        }

        await first.DisposeAsync();

        // Still open: neither committed early nor ended by the late dispose. Then it rolls back as its own.
        Assert.Equal("Renamed", (string?)await new NpgsqlCommand("SELECT name FROM agents WHERE id=@id", next.Connection, next.Transaction)
        { Parameters = { new("id", agent) } }.ExecuteScalarAsync(token));
        await next.Transaction.RollbackAsync(token);
        await using var check = new NpgsqlConnection(Owner);
        await check.OpenAsync(token);
        await using var read = new NpgsqlCommand("SELECT name FROM agents WHERE id=@id", check);
        read.Parameters.AddWithValue("id", agent);
        Assert.Equal("Private", (string?)await read.ExecuteScalarAsync(token));
    }

    private static async Task<long> CountAgentAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid agent)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM agents WHERE id=@id", connection, transaction);
        command.Parameters.AddWithValue("id", agent);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [PostgreSqlFact]
    public async Task TheServingRoleIsNotASuperuserOwnerOrBypass()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        await using var who = new NpgsqlCommand("""
            SELECT current_user, r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb,
                   (SELECT count(*) FROM pg_tables WHERE schemaname=current_schema() AND tableowner=current_user)
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        await using var reader = await who.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(Role, reader.GetString(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.False(reader.GetBoolean(3));
        Assert.False(reader.GetBoolean(4));
        Assert.Equal(0L, reader.GetInt64(5));
    }

    private sealed record PolicyState(string Table, string Name, char Command, string? Using, string? Check, string? Comment);

    // Every policy in the schema as PostgreSQL deparses it, and which tables have row-level security on.
    private async Task<(Dictionary<string, bool> Tables, List<PolicyState> Policies)> ReadPolicyStateAsync()
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        var tables = new Dictionary<string, bool>();
        await using (var command = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity FROM pg_class c
            WHERE c.relnamespace = current_schema()::regnamespace AND c.relkind IN ('r','p')
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables[reader.GetString(0)] = reader.GetBoolean(1);
        var policies = new List<PolicyState>();
        await using (var command = new NpgsqlCommand("""
            SELECT c.relname, p.polname, p.polcmd, pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid),
                   obj_description(p.oid, 'pg_policy')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
            WHERE c.relnamespace = current_schema()::regnamespace ORDER BY 1, 2
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                policies.Add(new(reader.GetString(0), reader.GetString(1), reader.GetChar(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
        return (tables, policies);
    }

    private static void AssertPoliciesAreExactlyTheDefinitions(Dictionary<string, bool> tables, List<PolicyState> policies)
    {
        var expected = RowLevelSecurity.ProtectedTables();
        var protectedTables = expected.Select(entry => entry.Table).ToHashSet();
        var unprotected = RowLevelSecurity.UnprotectedTables.ToHashSet();
        Assert.Empty(protectedTables.Intersect(unprotected));
        Assert.DoesNotContain(tables.Keys, table => !protectedTables.Contains(table) && !unprotected.Contains(table));
        foreach (var (table, definitions) in expected)
        {
            Assert.True(tables.TryGetValue(table, out var enabled) && enabled, table);
            var ordered = definitions.OrderBy(policy => policy.Name).ToArray();
            var actual = policies.Where(policy => policy.Table == table).ToArray();
            Assert.Equal(ordered.Select(policy => (policy.Name, policy.Command)),
                actual.Select(policy => (policy.Name, policy.Command)));
            foreach (var (definition, policy) in ordered.Zip(actual))
            {
                var prefix = definition.Clauses + ":";
                Assert.NotNull(policy.Comment);
                Assert.StartsWith(prefix, policy.Comment, StringComparison.Ordinal);
                Assert.Matches("^[0-9a-f]{32}$", policy.Comment[prefix.Length..]);
            }
        }
        foreach (var table in unprotected.Where(tables.ContainsKey))
        {
            Assert.False(tables[table], table);
            Assert.DoesNotContain(policies, policy => policy.Table == table);
        }
    }

    [PostgreSqlFact]
    public async Task EveryTableIsClassifiedAndCarriesExactlyItsPolicies()
    {
        await MigrateAsync();
        var (tables, policies) = await ReadPolicyStateAsync();
        AssertPoliciesAreExactlyTheDefinitions(tables, policies);
        Assert.Contains(policies, policy => policy is { Table: "agents", Name: "harness_owner", Command: '*' }
            && policy.Using == "(owner_user_id = harness_current_owner())" && policy.Check == policy.Using);
    }

    // Production's schema predates the reconciliation: its policies carry no record of their clauses, its mixed-scope tables
    // one all-commands policy, and a table can have lost its owner column, and with it its policy, while security stayed on.
    // A changed predicate can also have left the migration's comment in place. Migration repairs those differences and a
    // second run changes nothing.
    [PostgreSqlFact]
    public async Task AnUpgradedSchemaConvergesOnTheCurrentPoliciesAndFunction()
    {
        await MigrateAsync();
        var fresh = await ReadPolicyStateAsync();
        await ExecuteAsOwnerRoleAsync("""
            DO $production$ DECLARE policy record; BEGIN
                FOR policy IN SELECT p.polname, c.relname FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
                    WHERE c.relnamespace = current_schema()::regnamespace AND c.relname <> 'agents' LOOP
                    EXECUTE format('COMMENT ON POLICY %I ON %I IS NULL', policy.polname, policy.relname);
                END LOOP;
            END $production$;
            DROP POLICY harness_read ON providers; DROP POLICY harness_insert ON providers;
            DROP POLICY harness_update ON providers; DROP POLICY harness_delete ON providers;
            CREATE POLICY harness_owner ON providers USING (owner_user_id IS NULL OR owner_user_id = harness_current_owner())
                WITH CHECK (owner_user_id IS NULL OR owner_user_id = harness_current_owner());
            ALTER POLICY harness_owner ON agents USING (true) WITH CHECK (true);
            ALTER TABLE channel_accounts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE channel_routes ENABLE ROW LEVEL SECURITY;
            CREATE POLICY harness_owner ON channel_routes USING (false);
            CREATE OR REPLACE FUNCTION harness_current_owner() RETURNS uuid
                LANGUAGE sql STABLE SET search_path = public, pg_temp
                AS $$ SELECT NULLIF(current_setting('harness.owner_user_id', TRUE), '')::uuid $$;
            """);

        await MigrateAsync();
        var upgraded = await ReadPolicyStateAsync();
        AssertPoliciesAreExactlyTheDefinitions(upgraded.Tables, upgraded.Policies);
        Assert.Equal(fresh.Tables, upgraded.Tables);
        Assert.Equal(fresh.Policies, upgraded.Policies);
        Assert.Equal(1L, await CountAsOwnerRoleAsync("""
            SELECT count(*) FROM pg_proc WHERE oid = 'harness_current_owner'::regproc
                AND proconfig IS NULL AND proparallel = 's' AND provolatile = 's' AND NOT prosecdef
            """));

        // Nothing differs now, so nothing is replaced: the same policy rows survive another migration. Only this
        // schema's: other test classes create policies in their own schemas meanwhile.
        const string schemaPolicies = """
            SELECT sum(p.oid::bigint)::bigint FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
            WHERE c.relnamespace = current_schema()::regnamespace
            """;
        var before = await CountAsOwnerRoleAsync(schemaPolicies);
        await MigrateAsync();
        Assert.Equal(before, await CountAsOwnerRoleAsync(schemaPolicies));
    }

    // The owner predicate is inlined into each policy: the plan evaluates current_setting itself, with no function call,
    // so the qual is a plain stable expression and the plan may run in parallel.
    [PostgreSqlFact]
    public async Task TheOwnerFunctionIsInlinedIntoThePolicies()
    {
        await MigrateAsync();
        var (alice, bob, _) = await TwoOwnersAsync();
        try
        {
            await using var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None);
            foreach (var sql in new[] { "SELECT * FROM agents", "SELECT * FROM skill_revisions", "SELECT * FROM providers" })
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (VERBOSE, COSTS OFF) " + sql, owner.Connection, owner.Transaction);
                var plan = new System.Text.StringBuilder();
                await using (var reader = await explain.ExecuteReaderAsync())
                    while (await reader.ReadAsync()) plan.AppendLine(reader.GetString(0));
                Assert.Contains("current_setting('harness.owner_user_id'::text, true)", plan.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain("harness_current_owner", plan.ToString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // Spec 8.1: a privileged function fixes its search path and is not executable by everyone (ledger P0-8).
    [PostgreSqlFact]
    public async Task EverySecurityDefinerFunctionFixesItsSearchPathAndIsNotPublic()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT p.oid::regprocedure::text,
                   EXISTS (SELECT 1 FROM unnest(p.proconfig) setting WHERE setting LIKE 'search\_path=%'),
                   has_function_privilege('public', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef
            """, connection);
        var definers = new List<(string Function, bool SearchPath, bool Public)>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) definers.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2)));
        Assert.NotEmpty(definers);
        Assert.All(definers, definer =>
        {
            Assert.True(definer.SearchPath, definer.Function);
            Assert.False(definer.Public, definer.Function);
        });
    }

    // Spec 8.2: shared configuration is read by every owner and written only outside any owner's transaction, so
    // neither a User's nor an Administrator's owner transaction changes it; the database refuses, not only the role check.
    [PostgreSqlFact]
    public async Task SharedRowsAreReadAndLockedByOwnersButWrittenOnlyInTheInstanceContext()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        try
        {
            var provider = Guid.NewGuid();
            var rule = Guid.NewGuid();
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                VALUES (@provider, NULL, 'Shared', 'llama.cpp', 'http://provider.invalid/', 'm', 60, TRUE, 100, '{"baseUrl":"http://provider.invalid/"}');
                INSERT INTO deny_rules (id, owner_user_id, scope, kind, effect, pattern, position)
                VALUES (@rule, NULL, 'global', 'tool', 'deny', 'exec', 100);
                INSERT INTO deny_rule_seeds (owner_user_id, target, default_key) VALUES (NULL, 'global', 'rls-fixture');
                """, ("provider", provider), ("rule", rule));

            foreach (var refused in new[]
            {
                "UPDATE providers SET name='Taken' WHERE id=@provider",
                "INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration) "
                    + "VALUES (gen_random_uuid(), NULL, 'Forged', 'llama.cpp', 'http://provider.invalid/', 'm', 60, TRUE, 101, '{\"baseUrl\":\"http://provider.invalid/\"}')",
                "UPDATE provider_defaults SET unavailable_default_roles='{compaction}' WHERE owner_user_id IS NULL",
                "UPDATE provider_defaults SET owner_user_id=@owner WHERE owner_user_id IS NULL",
                "UPDATE deny_rules SET pattern='web_search' WHERE id=@rule",
                "UPDATE deny_rules SET owner_user_id=@owner, scope='agent', agent_id=@agent WHERE id=@rule",
                "INSERT INTO deny_rules (id, owner_user_id, scope, kind, effect, pattern, position) VALUES (gen_random_uuid(), NULL, 'global', 'tool', 'deny', 'exec', 101)",
                "UPDATE deny_rule_seeds SET seeded_at=clock_timestamp() WHERE owner_user_id IS NULL",
                "INSERT INTO deny_rule_seeds (owner_user_id, target, default_key) VALUES (NULL, 'global', 'forged')",
            })
            {
                await using var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None);
                await using var command = new NpgsqlCommand(refused, owner.Connection, owner.Transaction);
                command.Parameters.AddWithValue("provider", provider);
                command.Parameters.AddWithValue("rule", rule);
                command.Parameters.AddWithValue("owner", alice);
                command.Parameters.AddWithValue("agent", agent);
                var exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
                Assert.True(exception.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{refused}: {exception.SqlState}");
            }
            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                foreach (var hidden in new[] { "DELETE FROM providers WHERE id=@provider", "DELETE FROM deny_rules WHERE id=@rule",
                    "DELETE FROM provider_defaults WHERE owner_user_id IS NULL", "DELETE FROM deny_rule_seeds WHERE owner_user_id IS NULL" })
                {
                    await using var command = new NpgsqlCommand(hidden, owner.Connection, owner.Transaction);
                    command.Parameters.AddWithValue("provider", provider);
                    command.Parameters.AddWithValue("rule", rule);
                    Assert.Equal(0, await command.ExecuteNonQueryAsync());
                }
                // A selection still holds the shared row it names.
                await using var lockRow = new NpgsqlCommand("SELECT id FROM providers WHERE id=@provider FOR SHARE", owner.Connection, owner.Transaction);
                lockRow.Parameters.AddWithValue("provider", provider);
                Assert.Equal(provider, await lockRow.ExecuteScalarAsync());
                await owner.CommitAsync(CancellationToken.None);
            }

            // The instance context writes shared rows, inside an owner's transaction too, and there sees and writes no private row.
            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await owner.UseInstanceContextAsync(CancellationToken.None);
                await using (var update = new NpgsqlCommand("UPDATE deny_rules SET pattern='web_search' WHERE id=@rule", owner.Connection, owner.Transaction))
                {
                    update.Parameters.AddWithValue("rule", rule);
                    Assert.Equal(1, await update.ExecuteNonQueryAsync());
                }
                Assert.Equal(0L, await CountAgentAsync(owner.Connection, owner.Transaction, agent));
                await using (var forged = new NpgsqlCommand(
                    "INSERT INTO deny_rules (id, owner_user_id, scope, agent_id, kind, effect, pattern, position) VALUES (gen_random_uuid(), @owner, 'agent', @agent, 'tool', 'deny', 'exec', 1)",
                    owner.Connection, owner.Transaction))
                {
                    forged.Parameters.AddWithValue("owner", alice);
                    forged.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => forged.ExecuteNonQueryAsync())).SqlState);
                }
            }
            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await owner.UseInstanceContextAsync(CancellationToken.None);
                await owner.UseOwnerContextAsync(CancellationToken.None);
                Assert.Equal(1L, await CountAgentAsync(owner.Connection, owner.Transaction, agent));
            }
            await using (var system = await SystemDbFor())
            await using (var delete = new NpgsqlCommand("DELETE FROM providers WHERE id=@provider; DELETE FROM deny_rules WHERE id=@rule", system))
            {
                delete.Parameters.AddWithValue("provider", provider);
                delete.Parameters.AddWithValue("rule", rule);
                Assert.Equal(2, await delete.ExecuteNonQueryAsync());
            }
            Assert.Equal(1L, await CountAsOwnerRoleAsync("SELECT count(*) FROM deny_rule_seeds WHERE default_key='rls-fixture'"));
        }
        finally
        {
            await ExecuteAsOwnerRoleAsync("DELETE FROM deny_rule_seeds WHERE default_key='rls-fixture'");
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task NoOwnerContextSeesNothingAndAnotherOwnerSeesNothing()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        try
        {
            await using (var system = await SystemDbFor())
                Assert.Equal(0L, await CountAgentAsync(system, null, agent));
            await using (var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
                Assert.Equal(0L, await CountAgentAsync(other.Connection, other.Transaction, agent));
            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
                Assert.Equal(1L, await CountAgentAsync(owner.Connection, owner.Transaction, agent));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    private async Task ExecuteAsOwnerRoleAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsOwnerRoleAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // harness_reject_successful_compaction_mutation lets a delete through when the conversation row is absent.
    // Under row-level security absence could also mean hidden, so the owner's own delete must still be refused.
    [PostgreSqlFact]
    public async Task ASuccessfulCompactionIsImmutableForItsOwnerUnreachableForOthersAndFollowsItsConversation()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var compaction = Guid.NewGuid();
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Compacted');
                INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id,
                    cutoff_created_at, source_unit_count, source_rendered_tokens, source_digest, model,
                    provider_id, provider_name, provider_type, provider_base_url, provider_model, provider_request_timeout_seconds)
                VALUES (@compaction, @owner, @conversation, 'pending', 'ordinary_turn', gen_random_uuid(), clock_timestamp(), 2, 100,
                    '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef', 'summary-model',
                    gen_random_uuid(), 'Compaction', 'llama.cpp', 'http://provider.invalid/', 'summary-model', 120);
                UPDATE conversation_compactions SET status = 'succeeded', content = 'summary', recent_content = '',
                    output_rendered_tokens = 10, completed_at = clock_timestamp() WHERE id = @compaction;
                """, ("conversation", conversation), ("owner", alice), ("agent", agent), ("compaction", compaction));

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversation_compactions WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", compaction);
                var refused = await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, refused.SqlState);
            }
            await using (var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversation_compactions WHERE id = @id", other.Connection, other.Transaction);
                delete.Parameters.AddWithValue("id", compaction);
                Assert.Equal(0, await delete.ExecuteNonQueryAsync());
                await other.CommitAsync(CancellationToken.None);
            }
            Assert.Equal(1L, await CountAsOwnerRoleAsync("SELECT count(*) FROM conversation_compactions WHERE id = @id", ("id", compaction)));

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, CancellationToken.None))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM conversations WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", conversation);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync());
                await owner.CommitAsync(CancellationToken.None);
            }
            Assert.Equal(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM conversation_compactions WHERE id = @id", ("id", compaction)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // The web's Compact action and /compact read the conversation before they start. Outside its owner's context the serving
    // role sees no conversation, so every one would be answered as missing.
    [PostgreSqlFact]
    public async Task AManualCompactionStartsForTheConversationsOwnerOnly()
    {
        await MigrateAsync();
        var token = TestContext.Current.CancellationToken;
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var compacted = new List<(Guid Owner, Guid Conversation)>();
        using var service = new ManualConversationCompactionService((owner, id, _, _) =>
        {
            lock (compacted) compacted.Add((owner, id));
            return Task.FromResult(new ConversationCompactionOutcome("not_needed", "Nothing to compact."));
        }, NullLogger.Instance);
        await service.StartAsync(token);
        try
        {
            await ExecuteAsOwnerRoleAsync("INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Long')",
                ("conversation", conversation), ("owner", alice), ("agent", agent));
            Assert.Equal(ManualCompactionStartStatus.NotFound, await ManualCompactionStart.StartAsync(Runtime, service, bob, conversation, token));
            Assert.Equal(ManualCompactionStartStatus.Accepted, await ManualCompactionStart.StartAsync(Runtime, service, alice, conversation, token));
        }
        finally
        {
            await service.StopAsync(token);
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
        Assert.Equal([(alice, conversation)], compacted);
    }

    // Tests serve as the schema's owner unless a connection goes through OwnerDb, so one opened beside it works in every
    // test and reads no private row in production.
    [Fact]
    public void OnlyTheOwnerDatabaseTheMigrationAndTheKeyRepositoryOpenConnections()
    {
        var source = Path.Combine(DeploymentConfigurationTests.RepositoryRoot, "src");
        Assert.Equal(["AccountAuthentication.cs", "DatabaseInitializer.cs", "OwnerDb.cs"], Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && File.ReadAllText(file).Contains("NpgsqlConnection(", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal));
    }

    // Npgsql gives a connection's reader object to the next request that takes the connection. A reader in an `await using`
    // that ends after its connection was returned is disposed again while that request uses it, and then reads its replies
    // (ContextLoadLeavesItsReturnedConnectionToTheNextRequest). So such a reader's scope ends first: `await using (…)`, or
    // a method of its own. Scopes are followed by indentation. A commit helper returns the connection when the commit fails.
    [Fact]
    public void NoReaderIsStillInScopeWhereSomethingElseIsDisposedByHand()
    {
        var root = DeploymentConfigurationTests.RepositoryRoot;
        var returned = new Regex(@"\b(?<name>\w+)\.(?:DisposeAsync|CloseAsync)\(\)|\b(?:ClaimCommit|ManagedAttachmentPublication|ManagedAttachmentRetirements)\.CommitAsync\(");
        var opened = new Regex(@"^ *(?:await )?using var (?<name>\w+) = .*\bExecuteReader");
        static int Indentation(string line) => line.Length - line.TrimStart().Length;
        var held = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", "Harness.Server"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var lines = File.ReadAllLines(file);
            var readers = lines.Select(line => opened.Match(line)).Where(match => match.Success).Select(match => match.Groups["name"].Value).ToHashSet();
            for (var index = 0; index < lines.Length; index++)
            {
                if (returned.Match(lines[index]) is not { Success: true } match || readers.Contains(match.Groups["name"].Value)) continue;
                var scope = Indentation(lines[index]);
                for (var above = index - 1; above >= 0; above--)
                {
                    if (string.IsNullOrWhiteSpace(lines[above]) || Indentation(lines[above]) > scope) continue;
                    scope = Indentation(lines[above]);
                    if (opened.IsMatch(lines[above]))
                        held.Add($"{Path.GetRelativePath(root, file)}:{index + 1} {lines[index].Trim()} (reader opened at line {above + 1})");
                }
            }
        }
        Assert.Empty(held);
    }

    // Attachment ids are global and a pending journal row reserves one, whoever owns it. The journal is private,
    // so a check that ran with the writer's visibility would admit the id for every other account.
    [PostgreSqlFact]
    public async Task AnotherOwnersPendingRetirementStillReservesTheAttachmentIdentity()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var bobAgent = Guid.NewGuid();
        var bobConversation = Guid.NewGuid();
        var attachment = Guid.NewGuid();
        var path = $"inbox/{attachment:D}/fixture.txt";
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @alice, @agent, 'Retired');
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@bob_agent, @bob, 'Other', 'Prompt');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@bob_conversation, @bob, @bob_agent, 'Other');
                INSERT INTO managed_attachment_retirements (attachment_id, owner_user_id, agent_id, conversation_id,
                    workspace_relative_path, original_file_name, managed_area, byte_length, sha256, reason)
                VALUES (@attachment, @alice, @agent, @conversation, @path, 'fixture.txt', 'inbox', 1, @hash, 'user_deleted');
                """, ("conversation", conversation), ("alice", alice), ("agent", agent), ("bob_agent", bobAgent), ("bob", bob),
                ("bob_conversation", bobConversation), ("attachment", attachment), ("path", path), ("hash", new byte[32]));

            await using var other = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None);
            await using (var hidden = new NpgsqlCommand("SELECT count(*) FROM managed_attachment_retirements WHERE attachment_id = @id", other.Connection, other.Transaction))
            {
                hidden.Parameters.AddWithValue("id", attachment);
                Assert.Equal(0L, (long)(await hidden.ExecuteScalarAsync())!);
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO message_attachments (id, owner_user_id, agent_id, conversation_id, original_file_name, kind,
                    media_type, byte_length, sha256, content, workspace_relative_path)
                VALUES (@id, @owner, @agent, @conversation, 'fixture.txt', 'file', 'text/plain', 1, @hash, @content, @path)
                """, other.Connection, other.Transaction);
            insert.Parameters.AddWithValue("id", attachment);
            insert.Parameters.AddWithValue("owner", bob);
            insert.Parameters.AddWithValue("agent", bobAgent);
            insert.Parameters.AddWithValue("conversation", bobConversation);
            insert.Parameters.AddWithValue("hash", System.Security.Cryptography.SHA256.HashData(new byte[] { 1 }));
            insert.Parameters.AddWithValue("content", new byte[] { 1 });
            insert.Parameters.AddWithValue("path", path);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
            Assert.Contains("pending physical retirement", refused.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsOwnerRoleAsync("DELETE FROM managed_attachment_retirements WHERE attachment_id = @id", ("id", attachment));
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // withdraw_skill_contexts tells account deletion from an ordinary skill delete by the owner row, which
    // row-level security does not cover: an owner's delete records tombstones, and the cascade leaves no rows.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkillWithdrawalTellsAnOrdinaryDeleteFromAccountDeletion(bool ownerContext)
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoProvidedOwnersAsync();
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var token = CancellationToken.None;
        const string evidence = "List zebra archive members before extraction; all extracted paths remained beneath the destination.";
        try
        {
            await ExecuteAsOwnerRoleAsync("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Source');
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content) VALUES (@message, @owner, @conversation, 'user', @content);
                """, ("conversation", conversation), ("owner", alice), ("agent", agent), ("message", message), ("content", evidence));
            var store = new SkillStore(Owner);
            await store.SetModeAsync(alice, SkillMode.Active, token);
            var proof = new SkillSourceProof("message", message, SkillContract.HashContent(evidence));
            StoredSkill first;
            await using (var publish = await OwnerDb.BeginAsync(Owner, alice, token))
            {
                first = (await store.PublishAsync(publish.Connection, publish.Transaction, alice, agent, SkillContractTests.Example, [proof], false, token))!;
                await publish.CommitAsync(token);
            }

            await using (var owner = await OwnerDb.BeginAsync(Runtime, alice, token))
            {
                await using var delete = new NpgsqlCommand("DELETE FROM skills WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", first.Id);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
                await owner.CommitAsync(token);
            }
            Assert.NotEqual(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM skill_source_tombstones WHERE owner_user_id = @owner", ("owner", alice)));
            Assert.NotEqual(0L, await CountAsOwnerRoleAsync("SELECT count(*) FROM skill_revision_tombstones WHERE owner_user_id = @owner", ("owner", alice)));

            if (ownerContext)
            {
                await using var owner = await OwnerDb.BeginAsync(Runtime, alice, token);
                await using var delete = new NpgsqlCommand("DELETE FROM users WHERE id = @id", owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("id", alice);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
                await owner.CommitAsync(token);
            }
            else
            {
                await using var system = await SystemDbFor();
                await using var delete = new NpgsqlCommand("DELETE FROM users WHERE id = @id", system);
                delete.Parameters.AddWithValue("id", alice);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
            }
            foreach (var table in new[] { "skills", "skill_source_tombstones", "skill_revision_tombstones", "messages", "conversations", "agents" })
                Assert.Equal(0L, await CountAsOwnerRoleAsync($"SELECT count(*) FROM {table} WHERE owner_user_id = @owner", ("owner", alice)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    private async Task<NpgsqlConnection> SystemDbFor()
    {
        var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        return connection;
    }

    [PostgreSqlFact]
    public async Task AnOwnerCannotWriteRowsForAnother()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        try
        {
            await using (var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (gen_random_uuid(), @alice, 'Forged', 'Prompt')",
                    scope.Connection, scope.Transaction);
                insert.Parameters.AddWithValue("alice", alice);
                var refused = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
            }
            await using (var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None))
            {
                await using var update = new NpgsqlCommand("UPDATE agents SET name='Stolen' WHERE id=@id", scope.Connection, scope.Transaction);
                update.Parameters.AddWithValue("id", agent);
                Assert.Equal(0, await update.ExecuteNonQueryAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task APooledConnectionNeverCarriesTheOwnerToTheNextUse()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        var pooled = Runtime + ";Maximum Pool Size=1";
        try
        {
            for (var round = 0; round < 3; round++)
            {
                await using (var scope = await OwnerDb.ScopeAsync(pooled, alice, CancellationToken.None))
                    Assert.Equal(1L, await CountAgentAsync(scope.Connection, scope.Transaction, agent));
                await using (var plain = new NpgsqlConnection(pooled))
                {
                    await plain.OpenAsync();
                    Assert.Equal(0L, await CountAgentAsync(plain, null, agent));
                }
                await using (var failing = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None))
                {
                    await using var bad = new NpgsqlCommand("SELECT 1/0", failing.Connection, failing.Transaction);
                    await Assert.ThrowsAsync<PostgresException>(() => bad.ExecuteNonQueryAsync());
                }
                await using var other = await OwnerDb.ScopeAsync(pooled, bob, CancellationToken.None);
                Assert.Equal(0L, await CountAgentAsync(other.Connection, other.Transaction, agent));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    // Whatever one use of a pooled connection did or suffered, the next must find it as a new one: no owner, transaction,
    // setting, lock, temporary table, cursor or subscription. The last use leaves them for the whole session, as no code of the
    // server does: only the reset between two uses ends them.
    [PostgreSqlFact]
    public async Task HoweverAPooledConnectionWasUsedTheNextUseFindsItAsNew()
    {
        await MigrateAsync();
        var (alice, bob, agent) = await TwoOwnersAsync();
        // One physical connection: each use gets the one the use before it had.
        var pooled = Runtime + ";Maximum Pool Size=1;Timeout=10";
        const string read = "SELECT count(*) FROM agents WHERE id=@id";
        const string write = "UPDATE agents SET name=name WHERE id=@id";
        (string How, Func<Task> Use)[] uses =
        [
            ("a scope", async () => await InScopeAsync(alice, scope => RunAsync(scope, read))),
            ("a rolled back transaction", async () =>
            {
                await using var scope = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None);
                Assert.Equal(1, await RunAsync(scope, write));
            }),
            ("a failed statement", async () =>
            {
                await using var scope = await OwnerDb.ScopeAsync(pooled, alice, CancellationToken.None);
                await Assert.ThrowsAsync<PostgresException>(() => RunAsync(scope, "SELECT 1/0, @id"));
            }),
            ("a statement cancelled while it runs", async () =>
            {
                await using var scope = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None);
                using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(scope, "SELECT pg_sleep(30), @id", stop.Token));
            }),
            ("begins cancelled at any moment", async () =>
            {
                for (var tick = 0; tick < 40; tick++)
                {
                    using var stop = new CancellationTokenSource();
                    var opening = OwnerDb.BeginAsync(pooled, alice, stop.Token);
                    Thread.SpinWait(tick * 500);
                    await stop.CancelAsync();
                    try { await (await opening).DisposeAsync(); }
                    catch (OperationCanceledException) { }
                }
            }),
            ("a savepoint", async () =>
            {
                await using var scope = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None);
                await scope.Transaction.SaveAsync("half_way", CancellationToken.None);
                await Assert.ThrowsAsync<PostgresException>(() => RunAsync(scope, "SELECT 1/0, @id"));
                await scope.Transaction.RollbackAsync("half_way", CancellationToken.None);
                Assert.Equal(1, await RunAsync(scope, write));
            }),
            ("transaction locks and settings", async () => await InScopeAsync(alice, scope => RunAsync(scope,
                "SELECT pg_advisory_xact_lock(4711), set_config('work_mem', '1MB', TRUE), set_config('statement_timeout', '9s', TRUE), @id"))),
            ("the instance context", async () => await InScopeAsync(alice, async scope =>
            {
                await scope.UseInstanceContextAsync(CancellationToken.None);
                return 0;
            })),
            ("a connection closed with its transaction open", async () =>
            {
                await using var scope = await OwnerDb.ScopeAsync(pooled, alice, CancellationToken.None);
                Assert.Equal(1, await RunAsync(scope, write));
                await scope.Connection.CloseAsync();
            }),
            ("a reader left open", async () =>
            {
                await using var scope = await OwnerDb.BeginAsync(pooled, alice, CancellationToken.None);
                await using var command = new NpgsqlCommand("SELECT n, repeat('x', 1000) FROM generate_series(1, 2000) n", scope.Connection);
                Assert.True(await (await command.ExecuteReaderAsync()).ReadAsync());
                await scope.Connection.CloseAsync();
            }),
            ("a use that left everything behind", async () =>
            {
                await using var connection = await SystemDb.OpenAsync(pooled, CancellationToken.None);
                await using var command = new NpgsqlCommand($"""
                    SELECT set_config('harness.owner_user_id', '{alice:D}', FALSE), set_config('work_mem', '1MB', FALSE), pg_advisory_lock(4711);
                    CREATE TEMP TABLE left_behind AS SELECT id FROM agents;
                    DECLARE left_open CURSOR WITH HOLD FOR SELECT id FROM agents;
                    LISTEN left_listening;
                    """, connection);
                await command.ExecuteNonQueryAsync();
            }),
            ("a broken connection", async () =>
            {
                await using var scope = await OwnerDb.ScopeAsync(pooled, alice, CancellationToken.None);
                await Assert.ThrowsAnyAsync<NpgsqlException>(() => RunAsync(scope, "SELECT pg_terminate_backend(pg_backend_pid()), @id"));
            }),
        ];
        try
        {
            foreach (var (how, use) in uses)
            {
                await use();
                await using (var next = await SystemDb.OpenAsync(pooled, CancellationToken.None))
                {
                    await using var state = new NpgsqlCommand("""
                        SELECT concat_ws('; ',
                            'owner=' || nullif(current_setting('harness.owner_user_id', TRUE), ''),
                            (SELECT 'settings=' || string_agg(name, ',') FROM pg_settings WHERE source='session'),
                            (SELECT 'locks=' || count(*) FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' HAVING count(*)>0),
                            (SELECT 'temporary=' || count(*) FROM pg_class WHERE relnamespace=pg_my_temp_schema() HAVING count(*)>0),
                            (SELECT 'cursors=' || count(*) FROM pg_cursors WHERE name<>'' HAVING count(*)>0),
                            (SELECT 'channels=' || count(*) FROM pg_listening_channels() HAVING count(*)>0),
                            CASE WHEN EXISTS (SELECT 1 FROM agents) THEN 'rows of an account' END)
                        """, next);
                    Assert.Equal($"after {how}: ", $"after {how}: {await state.ExecuteScalarAsync()}");
                    // An open transaction shows from outside.
                    await using var observer = new NpgsqlConnection(Owner);
                    await observer.OpenAsync();
                    await using var activity = new NpgsqlCommand("SELECT state FROM pg_stat_activity WHERE pid=@pid", observer);
                    activity.Parameters.AddWithValue("pid", next.ProcessID);
                    Assert.Equal($"after {how}: idle", $"after {how}: {await activity.ExecuteScalarAsync()}");
                }
                // The same statements, prepared by now for one account, for the other.
                Assert.Equal(0, await InScopeAsync(bob, scope => RunAsync(scope, read)));
                Assert.Equal(0, await InScopeAsync(bob, scope => RunAsync(scope, write)));
                Assert.Equal(1, await InScopeAsync(alice, scope => RunAsync(scope, read)));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }

        async Task<int> InScopeAsync(Guid owner, Func<OwnerTransaction, Task<int>> work)
        {
            await using var scope = await OwnerDb.ScopeAsync(pooled, owner, CancellationToken.None);
            return await work(scope);
        }

        // The rows a statement changed, or the number a query counted.
        async Task<int> RunAsync(OwnerTransaction scope, string sql, CancellationToken token = default)
        {
            await using var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("id", agent);
            if (!sql.StartsWith("SELECT count", StringComparison.Ordinal)) return await command.ExecuteNonQueryAsync(token);
            return (int)(long)(await command.ExecuteScalarAsync(token))!;
        }
    }

    [PostgreSqlFact]
    public async Task ASiblingTableFollowsItsParentsOwner()
    {
        await MigrateAsync();
        var (alice, bob, _) = await TwoOwnersAsync();
        try
        {
            await using var scope = await OwnerDb.BeginAsync(Runtime, bob, CancellationToken.None);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM skill_revisions r JOIN skills s ON s.id=r.skill_id WHERE s.owner_user_id=@alice", scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("alice", alice);
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(Owner, alice, bob);
        }
    }

    [PostgreSqlFact]
    public async Task TheServingRoleCannotChangeSchemaPoliciesOrTruncate()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            "ALTER TABLE agents DISABLE ROW LEVEL SECURITY",
            "DROP POLICY harness_owner ON agents",
            "TRUNCATE agents",
            "CREATE TABLE stolen (id int)",
            "UPDATE harness_schema_version SET version=0",
            // One-time conversions would run again.
            "DELETE FROM harness_schema_migrations",
            "INSERT INTO harness_schema_migrations (name) VALUES ('forged')",
            "UPDATE harness_schema_migrations SET applied_at=clock_timestamp()",
            // The rollback fences are the operator's (scripts/restore-fence.sql).
            "UPDATE harness_instance SET restore_epoch=restore_epoch+1",
            "UPDATE harness_instance SET recovery_cutoff=clock_timestamp()",
            "DELETE FROM harness_instance",
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.True(refused.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{sql}: {refused.SqlState}");
        }
        // What the serving process does write there: the shared-registry lock and the adopted instance UUID.
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var registryLock = new NpgsqlCommand("SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction))
            Assert.Equal(1, await registryLock.ExecuteScalarAsync());
        await using (var adopt = new NpgsqlCommand("UPDATE harness_instance SET instance_id=instance_id", connection, transaction))
            Assert.Equal(1, await adopt.ExecuteNonQueryAsync());
    }
}
