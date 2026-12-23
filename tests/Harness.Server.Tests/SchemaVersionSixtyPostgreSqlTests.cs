using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 60 adds the notes on tool results and nothing else.</summary>
public sealed class SchemaVersionSixtyPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeAddsTheNotesTableOnceKeepsHistoryAndCanBeUndone()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema60-{Guid.NewGuid():N}", "Tool result notes");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);
        var (run, tool) = (Guid.NewGuid(), Guid.NewGuid());
        const string history = """
            SELECT concat_ws(' ', (SELECT count(*) FROM runs), (SELECT count(*) FROM tool_executions),
                (SELECT provider_result_content FROM tool_executions WHERE id=@tool))
            """;

        await ExecuteAsync(cs, ToolResultNotesSchemaRollback.RestoreSchemaFiftyNineSql);
        await ExecuteAsync(cs, ToolResultNotesSchemaRollback.RestoreSchemaFiftyNineSql);
        Assert.Equal(59, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        await ExecuteAsync(cs, """
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at)
                VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp());
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content, command, status, exit_code, started_at, completed_at)
                VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call',
                    gen_random_uuid(), 'exec', '{}', 'Done', 'true', 'succeeded', 0, clock_timestamp(), clock_timestamp());
            """, ("owner", owner.Id), ("agent", conversation.AgentId), ("conversation", conversation.Id), ("run", run), ("tool", tool));
        var before = await ScalarAsync<string>(cs, history, ("tool", tool));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.Equal(before, await ScalarAsync<string>(cs, history, ("tool", tool)));
        }

        // A note goes with its result, and an earlier server finds everything it knew after the step back.
        await ExecuteAsync(cs, """
            INSERT INTO tool_result_notes (tool_execution_id, scope_id, window_key, run_id, kind, content)
                SELECT @tool, execution_scope_id, 'window', id, 'CpuPressure', 'Busy.' FROM runs WHERE id=@run
            """, ("tool", tool), ("run", run));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM tool_result_notes"));
        await ExecuteAsync(cs, ToolResultNotesSchemaRollback.RestoreSchemaFiftyNineSql);
        Assert.Equal(before, await ScalarAsync<string>(cs, history, ("tool", tool)));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
    }
}
