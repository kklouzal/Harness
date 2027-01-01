using System.Text.Json;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-77 catalog from schema 78 (TaskLedgerStore.SchemaSql, ConversationGoals.SchemaSql): who has the task ledger, and two
// columns of a goal. Before that, a release that is taken back makes the ledgers of projects readable for the one before it: LedgersSql.
public static class TaskLedgerSchemaRollback
{
    // A page from before schema 78 refuses a conversation whose ledger has a rule, more than 40 parts or longer texts. So rules
    // become blocked parts, closed parts beyond 40 go first, and texts are cut. Chats outside projects had no ledger.
    internal const string LedgersSql = """
        WITH placed AS (
            SELECT entry.tool_execution_id AS id, part.value AS part, part.place,
                row_number() OVER (PARTITION BY entry.tool_execution_id ORDER BY part.value->>'state' IN ('done','dropped'),
                    CASE WHEN part.value->>'state' IN ('done','dropped') THEN -COALESCE((part.value->>'closedOrder')::int, 0) ELSE part.place END) AS rank
            FROM task_ledger_revisions entry JOIN coding_conversations coding USING (conversation_id)
            CROSS JOIN LATERAL jsonb_array_elements(entry.ledger->'parts') WITH ORDINALITY AS part(value, place)
        ), kept AS (SELECT * FROM placed WHERE rank<=40), changed AS (
            SELECT kept.id, jsonb_agg(kept.part || jsonb_build_object(
                'state', CASE kept.part->>'state' WHEN 'rule' THEN 'blocked' ELSE kept.part->>'state' END,
                'title', left(regexp_replace(kept.part->>'title', '[\U00010000-\U0010FFFF]', '', 'g'), 100),
                'doneWhen', left(regexp_replace(kept.part->>'doneWhen', '[\U00010000-\U0010FFFF]', '', 'g'), 200),
                'note', COALESCE(left(regexp_replace(kept.part->>'note', '[\U00010000-\U0010FFFF]', '', 'g'), 200),
                    CASE kept.part->>'state' WHEN 'rule' THEN 'A rule of the user, not work.' END),
                'after', (SELECT COALESCE(jsonb_agg(needed.id ORDER BY needed.place), '[]'::jsonb) FROM jsonb_array_elements(kept.part->'after') WITH ORDINALITY AS needed(id, place)
                    WHERE EXISTS (SELECT 1 FROM kept other WHERE other.id=kept.id AND other.part->'id'=needed.id))) ORDER BY kept.place) AS parts
            FROM kept GROUP BY kept.id)
        UPDATE task_ledger_revisions entry SET ledger=entry.ledger
            || jsonb_build_object('parts', changed.parts, 'goal', COALESCE(NULLIF(entry.ledger->>'goal', ''), 'The user''s /goal.'))
        FROM changed WHERE changed.id=entry.tool_execution_id AND (entry.ledger->'parts'<>changed.parts OR entry.ledger->>'goal'='');

        """;

    internal const string Sql = """
        DO $restore77$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 78 THEN RETURN; END IF;
            ALTER TABLE conversation_goals DROP COLUMN replaced_goal, DROP COLUMN replaced_told_run_id;
            EXECUTE $exclusions$
        CREATE OR REPLACE FUNCTION harness_run_tool_exclusions(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE sql STABLE AS $body$
            SELECT CASE WHEN NOT 'ledger' = ANY (excluded) AND ('subagent' = ANY (excluded)
                    OR EXISTS (SELECT 1 FROM runtime_settings WHERE NOT task_ledger_enabled))
                THEN excluded || 'ledger'::text ELSE excluded END
            FROM (SELECT harness_run_channel_exclusions(p_owner, p_conversation) AS excluded) current
        $body$;
        $exclusions$;
            EXECUTE format('ALTER FUNCTION harness_run_tool_exclusions(uuid, uuid) SET search_path = %I, pg_temp', current_schema());
            UPDATE harness_schema_version SET version=77;
        END $restore77$;

        """;
}

/// <summary>Schema 78: the task ledger of every conversation of one person.</summary>
public sealed class SchemaVersionSeventyEightPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeHasTheCatalogOfAFreshInstallationAndTellsWhoHasNoLedger()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema78-{Guid.NewGuid():N}", "Task ledger");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, TaskLedgerSchemaRollback.Sql);
        Assert.Equal(77, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        var (agent, chat, room) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // Two turns each, the first without a stored list, as old runs are.
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@chat,@owner,@agent,'Garden'),(@room,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled) VALUES(@room,@owner,'Account','cloak','{}','authenticated',TRUE);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,multi_user)
                VALUES(@room,@owner,@room,@agent,@room,'Room','group','server','room',TRUE);
            INSERT INTO runs(id,owner_user_id,conversation_id,status,provider_name,provider_type,provider_model,provider_request_timeout_seconds,created_at,completed_at,disabled_tools)
            SELECT gen_random_uuid(),@owner,place.id,'succeeded','Test','vllm','model',30,clock_timestamp()+turn*interval '1 second',clock_timestamp()+turn*interval '2 seconds',
                CASE turn WHEN 1 THEN NULL ELSE ARRAY['exec'] END
            FROM unnest(ARRAY[@chat,@room]) AS place(id), generate_series(1,2) AS turn;
            """, ("owner", owner), ("agent", agent), ("chat", chat), ("room", room));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        const string latest = "SELECT COALESCE(disabled_tools,ARRAY['none']) FROM runs WHERE conversation_id=@id ORDER BY created_at {0} LIMIT 1";
        Assert.Equal(["exec"], await ScalarAsync<string[]>(cs, string.Format(latest, "DESC"), ("id", chat)));
        Assert.Equal(["exec", TaskLedgerTool.Name], await ScalarAsync<string[]>(cs, string.Format(latest, "DESC"), ("id", room)));
        Assert.Equal(["none"], await ScalarAsync<string[]>(cs, string.Format(latest, "ASC"), ("id", room)));
    }
}

public sealed partial class SubagentStoreTests
{
    // If the release is taken back: what the one before it, and its page, read of a ledger that this one wrote.
    [PostgreSqlFact]
    public Task ALedgerCanBeMadeReadableForTheReleaseBefore() => WithWorktrees(async (f, rig) =>
    {
        await Ledger(f, JsonSerializer.Serialize(new { goal = "Ship it.", parts = Enumerable.Range(0, 30).Select(index => new { id = $"old-{index}", title = "Old", state = "done" }) }));
        await Ledger(f, JsonSerializer.Serialize(new
        {
            parts = Enumerable.Range(0, 20).Select(index => new { id = $"new-{index}", title = index == 0 ? new string('t', 300) : "New", after = index == 1 ? new[] { "old-0", "old-29" } : [] })
        }));
        await Ledger(f, """{"parts":[{"id":"quiet","title":"No sounds","state":"rule"}]}""");
        await f.Execute(TaskLedgerSchemaRollback.LedgersSql);
        await using var connection = await f.Open();
        var ledger = (await TaskLedgerStore.ReadAsync(connection, null, f.Parent.ConversationId, f.Token))!.Ledger;
        Assert.Equal(40, ledger.Parts.Count);
        Assert.Equal(20, ledger.Parts.Count(part => part.Id.StartsWith("new-", StringComparison.Ordinal)));
        Assert.Equal(("quiet", TaskLedger.Blocked, "A rule of the user, not work."), (ledger.Parts[^1].Id, ledger.Parts[^1].State, ledger.Parts[^1].Note));
        Assert.Equal(new string('t', 100), ledger.Parts.Single(part => part.Id == "new-0").Title);
        // The oldest closed part is gone, and nothing waits for what is not there.
        Assert.Equal(["old-29"], ledger.Parts.Single(part => part.Id == "new-1").After);
        Assert.DoesNotContain(ledger.Parts, part => part.Id == "old-0");
    });
}
