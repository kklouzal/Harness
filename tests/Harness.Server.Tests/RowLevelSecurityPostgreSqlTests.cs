using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The database backstop itself (spec 8.1, AC14-AC18), through the restricted serving role.
public sealed class RowLevelSecurityPostgreSqlTests
{
    private const string Role = "harness_test_runtime";

    private static string Owner => PostgreSqlFactAttribute.ConnectionString!;
    private static string Runtime => $"{Owner};Options=-c role={Role}";

    private static async Task MigrateAsync()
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

    private static async Task<(Guid Alice, Guid Bob, Guid AliceAgent)> TwoOwnersAsync()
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

    [PostgreSqlFact]
    public async Task EveryTableIsClassifiedAndEveryPrivateTableHasItsPolicy()
    {
        await MigrateAsync();
        await using var connection = new NpgsqlConnection(Owner);
        await connection.OpenAsync();
        var actual = new Dictionary<string, (bool Enabled, bool HasPolicy)>();
        await using (var command = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity, EXISTS (SELECT 1 FROM pg_policy p WHERE p.polrelid=c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=current_schema() AND c.relkind IN ('r','p')
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) actual[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2));

        var protectedTables = RowLevelSecurity.OwnerColumnTables
            .Concat(RowLevelSecurity.ParentTables.Select(entry => entry.Table))
            .Concat(RowLevelSecurity.MixedScopeTables).ToHashSet();
        var unprotected = RowLevelSecurity.UnprotectedTables.ToHashSet();
        Assert.Empty(protectedTables.Intersect(unprotected));
        Assert.Empty(actual.Keys.Where(table => !protectedTables.Contains(table) && !unprotected.Contains(table)));
        foreach (var table in protectedTables)
        {
            Assert.True(actual.TryGetValue(table, out var state), table);
            Assert.True(state.Enabled && state.HasPolicy, table);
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

    private static async Task<NpgsqlConnection> SystemDbFor()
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
            "UPDATE harness_schema_version SET version=0"
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        }
    }
}
