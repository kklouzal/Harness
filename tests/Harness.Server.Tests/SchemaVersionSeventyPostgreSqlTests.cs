using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 70: the indexes and functions of background work, and the tables that give back space nobody uses (BackgroundWorkSchema).</summary>
public sealed class SchemaVersionSeventyPostgreSqlTests
{
    private const string BloatSql = """
        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            SELECT gen_random_uuid(), @owner, @conversation, 'assistant', repeat(md5(n::text), 50), '2026-05-01'::timestamptz + n * interval '1 second'
            FROM generate_series(1, 1500) n;
        DELETE FROM messages WHERE conversation_id=@conversation AND created_at < '2026-05-01'::timestamptz + interval '1498 seconds';
        ANALYZE messages;
        """;
    private const string SizeSql = "SELECT pg_relation_size('messages')";

    [PostgreSqlFact]
    public async Task AnUpgradeFromSixtyNineAddsTheIndexesAndGivesBackUnusedSpace()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        var (configuration, owner, conversation) = await SeedAsync(schema);
        var cs = schema.ConnectionString;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, BackgroundWorkSchemaRollback.Sql);
        Assert.Equal(69, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, BloatSql, ("owner", owner), ("conversation", conversation));
        Assert.True(await ScalarAsync<long>(cs, SizeSql) > 2_000_000);

        // Another test's open transaction can still see the deleted rows; a later migration then gives back what this one kept.
        for (var pass = 0; pass < 2 || await ScalarAsync<long>(cs, SizeSql) > 100_000; pass++)
        {
            Assert.True(pass < 100, "The unused space was never given back.");
            if (pass > 1) await Task.Delay(250, token);
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM messages"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_index WHERE indrelid='messages'::regclass AND (indisclustered OR NOT indisvalid)"));
    }

    [PostgreSqlFact]
    public async Task ATableInUseKeepsItsSpaceAndDoesNotHoldUpTheMigration()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        var (_, owner, conversation) = await SeedAsync(schema);
        var cs = schema.ConnectionString;
        await ExecuteAsync(cs, BloatSql, ("owner", owner), ("conversation", conversation));
        var size = await ScalarAsync<long>(cs, SizeSql);

        await using var reading = new NpgsqlConnection(cs);
        await reading.OpenAsync(token);
        await using var transaction = await reading.BeginTransactionAsync(token);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM messages", reading, transaction)) await read.ExecuteScalarAsync(token);

        await using var migrating = new NpgsqlConnection(cs);
        await migrating.OpenAsync(token);
        await using var shrink = new NpgsqlCommand(BackgroundWorkSchema.ShrinkSql + "SELECT current_setting('lock_timeout')", migrating) { CommandTimeout = 60 };
        Assert.Equal("0", await shrink.ExecuteScalarAsync(token));
        Assert.Equal(size, await ScalarAsync<long>(cs, SizeSql));
    }

    // Any failure of the rewrite: here an index that can no longer be built, as it would be with no space left on the disk.
    [PostgreSqlFact]
    public async Task ATableThatCannotBeRewrittenKeepsItsSpaceAndDoesNotFailTheMigration()
    {
        await using var schema = new PrivatePostgresSchema();
        var (_, owner, conversation) = await SeedAsync(schema);
        var cs = schema.ConnectionString;
        await ExecuteAsync(cs, BloatSql, ("owner", owner), ("conversation", conversation));
        await ExecuteAsync(cs, """
            CREATE FUNCTION index_fault(value uuid) RETURNS uuid LANGUAGE plpgsql IMMUTABLE AS $$ BEGIN RETURN value; END $$;
            CREATE INDEX index_fault_idx ON messages (index_fault(id));
            CREATE OR REPLACE FUNCTION index_fault(value uuid) RETURNS uuid LANGUAGE plpgsql IMMUTABLE AS
                $$ BEGIN RAISE EXCEPTION 'Synthetic fault' USING ERRCODE='53100'; END $$;
            """);
        var size = await ScalarAsync<long>(cs, SizeSql);
        await ExecuteAsync(cs, BackgroundWorkSchema.ShrinkSql);
        Assert.Equal(size, await ScalarAsync<long>(cs, SizeSql));
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(*) FROM messages"));
    }

    private static async Task<(Microsoft.Extensions.Configuration.IConfiguration Configuration, Guid Owner, Guid Conversation)> SeedAsync(PrivatePostgresSchema schema)
    {
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema70-{Guid.NewGuid():N}", "Background work");
        var owner = (await TestDatabase.InitializeAsync(configuration, TestContext.Current.CancellationToken)).Id;
        var conversation = Guid.NewGuid();
        await ExecuteAsync(schema.ConnectionString, """
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Garden');
            """, ("agent", Guid.NewGuid()), ("owner", owner), ("conversation", conversation));
        return (configuration, owner, conversation);
    }
}
