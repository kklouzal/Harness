using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task UpsertPreservesIdentityAndCreation_AdvancesUpdate_AndScopesAllReads()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var ownerA = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-store-a-{Guid.NewGuid():N}", "Wiki Store A"));
        var ownerB = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"wiki-store-b-{Guid.NewGuid():N}", "Wiki Store B"));
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var agentOtherOwner = Guid.NewGuid();
        try
        {
            await InsertAgent(connectionString, ownerA.Id, agentA, "agent-a");
            await InsertAgent(connectionString, ownerA.Id, agentB, "agent-b");
            await InsertAgent(connectionString, ownerB.Id, agentOtherOwner, "other-owner");
            var store = new MemoryWikiStore(connectionString);

            var first = await store.UpsertAsync(ownerA.Id, agentA, "architecture/database",
                "Database", "# PostgreSQL\n\nFirst.");
            var second = await store.UpsertAsync(ownerA.Id, agentA, "architecture/database",
                "Database authority", "# PostgreSQL\n\nSecond.");

            Assert.Equal(first.Id, second.Id);
            Assert.Equal(first.CreatedAt, second.CreatedAt);
            Assert.True(second.UpdatedAt > first.UpdatedAt);
            Assert.Equal("# PostgreSQL\n\nSecond.", second.Markdown);
            Assert.Equal(second, await store.GetAsync(ownerA.Id, agentA, "architecture/database"));
            Assert.Null(await store.GetAsync(ownerA.Id, agentB, "architecture/database"));
            Assert.Null(await store.GetAsync(ownerB.Id, agentOtherOwner, "architecture/database"));
            var result = Assert.Single(await store.SearchAsync(ownerA.Id, agentA, "second", 10));
            Assert.Equal("architecture/database", result.Path);
            Assert.Empty(await store.SearchAsync(ownerA.Id, agentB, "second", 10));
            Assert.Empty(await store.SearchAsync(ownerB.Id, agentOtherOwner, "second", 10));

            var otherAgentPage = await store.UpsertAsync(ownerA.Id, agentB, "architecture/database",
                "Other agent", "Isolated content");
            Assert.NotEqual(first.Id, otherAgentPage.Id);
            Assert.Equal("Isolated content", (await store.GetAsync(ownerA.Id, agentB,
                "architecture/database"))!.Markdown);
            Assert.Equal("# PostgreSQL\n\nSecond.", (await store.GetAsync(ownerA.Id, agentA,
                "architecture/database"))!.Markdown);

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync(
                ownerB.Id, agentA, "invalid", "Invalid", "Must not write"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, ownerA.Id, ownerB.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SchemaHasExactScopedKeysConstraintsForeignKeyCascadeAndIsIdempotent()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var username = $"wiki-schema-{Guid.NewGuid():N}";
        var displayName = "Wiki Schema";
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, username, displayName));
        var agent = Guid.NewGuid();
        try
        {
            await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, username, displayName));
            await InsertAgent(connectionString, owner.Id, agent, "cascade-agent");

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                SELECT contype, pg_get_constraintdef(oid)
                FROM pg_constraint
                WHERE conrelid = 'agent_memory_wiki_pages'::regclass
                ORDER BY contype, conname;
                """, connection))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                var constraints = new List<(char Type, string Definition)>();
                while (await reader.ReadAsync()) constraints.Add((reader.GetChar(0), reader.GetString(1)));
                Assert.Single(constraints, item => item.Type == 'p');
                Assert.Contains(constraints, item => item.Type == 'u' &&
                    item.Definition.Contains("UNIQUE (owner_user_id, agent_id, path)", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'u' &&
                    item.Definition.Contains("UNIQUE (id, owner_user_id, agent_id)", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'f' &&
                    item.Definition.Contains("FOREIGN KEY (agent_id, owner_user_id)", StringComparison.Ordinal) &&
                    item.Definition.Contains("REFERENCES agents(id, owner_user_id) ON DELETE CASCADE", StringComparison.Ordinal));
                Assert.Contains(constraints, item => item.Type == 'f' &&
                    item.Definition.Contains("REFERENCES users(id) ON DELETE CASCADE", StringComparison.Ordinal));
                Assert.True(constraints.Count(item => item.Type == 'c') >= 4);
            }

            var pageId = Guid.NewGuid();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO agent_memory_wiki_pages
                    (id, owner_user_id, agent_id, path, title, markdown)
                VALUES (@id, @owner, @agent, 'cascade/proof', 'Cascade proof', 'body');
                """, connection))
            {
                insert.Parameters.AddWithValue("id", pageId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", agent);
                Assert.Equal(1, await insert.ExecuteNonQueryAsync());
            }
            await using (var delete = new NpgsqlCommand("DELETE FROM agents WHERE id = @agent;", connection))
            {
                delete.Parameters.AddWithValue("agent", agent);
                Assert.Equal(1, await delete.ExecuteNonQueryAsync());
            }
            await using (var count = new NpgsqlCommand(
                "SELECT count(*) FROM agent_memory_wiki_pages WHERE id = @id;", connection))
            {
                count.Parameters.AddWithValue("id", pageId);
                Assert.Equal(0L, await count.ExecuteScalarAsync());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task InsertAgent(string connectionString, Guid ownerId, Guid agentId, string name)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@id, @owner, @name, 'prompt');
            """, connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("name", name);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
