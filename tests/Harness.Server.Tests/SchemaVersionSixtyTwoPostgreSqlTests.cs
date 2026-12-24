using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 62 records where in its run each later input was sent, and changes no stored message.</summary>
public sealed class SchemaVersionSixtyTwoPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeAddsTheColumnOnceAndRecordsOnlyWhatArrivesDuringARun()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema62-{Guid.NewGuid():N}", "Delivered inputs");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);
        var (run, message) = (Guid.NewGuid(), Guid.NewGuid());

        await ExecuteAsync(cs, DeliveredInputSchemaRollback.RestoreSchemaSixtyOneSql);
        await ExecuteAsync(cs, DeliveredInputSchemaRollback.RestoreSchemaSixtyOneSql);
        Assert.Equal(61, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@message,@owner,@conversation,@run,0,'user','Start 🙂');
            """, ("run", run), ("message", message), ("owner", owner.Id), ("conversation", conversation.Id));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }

        async Task<string> AppendAsync(string origin, string text)
        {
            await ExecuteAsync(cs, """
                BEGIN; SELECT set_config('harness.input_origin',@origin,true), set_config('harness.input_receipt','receipt',true);
                UPDATE messages SET content=content || @text WHERE id=@message; COMMIT;
                """, ("origin", origin), ("text", text), ("message", message));
            return await ScalarAsync<string>(cs, $"SELECT COALESCE(delivered_inputs::text,'none') FROM messages WHERE id='{message}'");
        }

        // Before the run starts, an addition is part of the message its first request sends.
        Assert.Equal("none", await AppendAsync("user_steering", " a"));
        await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", ("run", run));
        Assert.Equal("[[0, 9, 11, false]]", await AppendAsync("internal_wake", " b"));
        await ExecuteAsync(cs, """
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,4,'assistant','Working.');
            """, ("run", run), ("owner", owner.Id), ("conversation", conversation.Id));
        Assert.Equal("[[0, 9, 11, false], [4, 11, 13, true]]", await AppendAsync("user_steering", " c"));
        // An edit replaces the text, and with it every position in it.
        await ExecuteAsync(cs, "UPDATE messages SET content='Edited' WHERE id=@message", ("message", message));
        Assert.Equal("none", await ScalarAsync<string>(cs, $"SELECT COALESCE(delivered_inputs::text,'none') FROM messages WHERE id='{message}'"));
    }
}
