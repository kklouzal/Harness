using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 11 (subagent teams): team members, messages, waits and the subagent
/// settings. A schema-10 database migrates in place, its children becoming members that retire once ended, and ends with
/// the catalog a fresh schema-11 database has. RestoreSchemaTenSql is also the release's down-SQL; it keeps each member's
/// first run as its schema-10 child task (a member that never started is deleted with its conversation), deletes later
/// activations' task rows (their runs stay in the child transcript), every message, wait and agent-message or wait wake,
/// and the subagent settings. Run the schema-10 image's migration job afterwards: it restores the functions schema 11
/// changed (harness_run_disabled_tools, harness_node_selection, harness_owners_with_subagent_work and the MCP routines).
/// </summary>
public sealed class SchemaVersionElevenPostgreSqlTests
{
    // Starts from this build's schema: schema 14's, 13's and 12's down-SQL first (chained in RestoreSchemaElevenSql).
    internal static readonly string RestoreSchemaTenSql = SchemaVersionTwelvePostgreSqlTests.RestoreSchemaElevenSql + """
        UPDATE harness_schema_version SET version = 10;
        -- The child lookups that triggers and owner listings run get their schema-10 text back (one task row per child
        -- conversation then), so inserts work before the schema-10 migration job rewrites every function anyway (functions
        -- that embed the wake predicates keep reading team tables until then).
        DO $restore_functions$ DECLARE f record; definition text; BEGIN
            FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace AND p.prosrc LIKE '%team_members%' LOOP
                definition := pg_get_functiondef(f.oid);
                definition := replace(definition, 'FROM team_members WHERE conversation_id', 'FROM subagent_tasks WHERE child_conversation_id');
                -- The MCP selection reads the conversation a whole team works for; a schema-10 child has its parent alone.
                definition := replace(definition, 'SELECT team_conversation_id FROM subagent_tasks', 'SELECT parent_conversation_id FROM subagent_tasks');
                definition := replace(definition, 'FROM team_members task WHERE task.conversation_id', 'FROM subagent_tasks task WHERE task.child_conversation_id');
                definition := regexp_replace(definition,
                    '\n\s*-- Live members retire after inactivity[^\n]*\n\s*OR account.id IN \(SELECT owner_user_id FROM team_members WHERE retired_at IS NULL\)', '');
                EXECUTE definition;
            END LOOP;
        END $restore_functions$;
        DELETE FROM conversation_wakes WHERE kind IN ('agent_message', 'team_wait');
        ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check,
            DROP CONSTRAINT conversation_wakes_content_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check CHECK (kind IN ('exec_job','timer','runtime','subagent')),
            ADD CONSTRAINT conversation_wakes_content_check CHECK (
                content=btrim(content) AND char_length(content) BETWEEN 1 AND CASE WHEN kind='subagent' THEN 10000 ELSE 2000 END);
        DROP TRIGGER IF EXISTS runs_supersede_team_wait ON runs;
        DROP FUNCTION IF EXISTS harness_supersede_team_wait();
        DROP TRIGGER IF EXISTS team_members_delete_conversation ON team_members;
        DROP FUNCTION IF EXISTS harness_delete_member_conversation();
        DELETE FROM conversations c USING team_members m
            WHERE m.conversation_id = c.id AND NOT EXISTS (SELECT 1 FROM subagent_tasks t WHERE t.member_id = m.id);
        ALTER TABLE subagent_tasks ADD COLUMN title text, ADD COLUMN creation_tool_id uuid;
        UPDATE subagent_tasks t SET title = m.title, creation_tool_id = m.creation_tool_id FROM team_members m
            WHERE m.id = t.member_id AND t.id = (SELECT first.id FROM subagent_tasks first WHERE first.member_id = m.id
                ORDER BY first.created_at, first.id LIMIT 1);
        DELETE FROM subagent_tasks WHERE creation_tool_id IS NULL;
        DROP INDEX IF EXISTS subagent_tasks_member_idx, subagent_tasks_child_conversation_idx;
        ALTER TABLE subagent_tasks DROP CONSTRAINT subagent_tasks_member_fk, DROP COLUMN member_id, DROP COLUMN ended_waiting,
            ALTER COLUMN title SET NOT NULL, ALTER COLUMN creation_tool_id SET NOT NULL,
            ADD CONSTRAINT subagent_tasks_title_check CHECK (char_length(title) BETWEEN 1 AND 100),
            ADD CONSTRAINT subagent_tasks_child_conversation_id_key UNIQUE (child_conversation_id),
            ADD CONSTRAINT subagent_tasks_creation_tool_id_key UNIQUE (creation_tool_id),
            ADD CONSTRAINT subagent_tasks_creation_tool_id_fkey FOREIGN KEY (creation_tool_id) REFERENCES tool_executions(id) ON DELETE CASCADE;
        CREATE OR REPLACE FUNCTION harness_delete_subagent_conversation() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            DELETE FROM conversations WHERE id=OLD.child_conversation_id AND owner_user_id=OLD.owner_user_id;
            RETURN NULL;
        END $body$;
        CREATE TRIGGER subagent_tasks_delete_conversation AFTER DELETE ON subagent_tasks
            FOR EACH ROW EXECUTE FUNCTION harness_delete_subagent_conversation();
        DROP TABLE team_waits, team_message_deliveries, team_messages, team_members, subagent_settings;
        -- Kept by schema 13's step for a stop at schema 12; nothing of schema 10 calls it (the migration job rewrites the
        -- functions that embedded it).
        DROP FUNCTION IF EXISTS harness_activation_live(uuid);
        UPDATE channel_bindings SET disabled_tools = ARRAY(
            SELECT name FROM unnest(disabled_tools) name WHERE name NOT IN ('subagent', 'team')
            UNION SELECT unnest(ARRAY['subagent_create','subagent_status','subagent_cancel','subagent_wait']) WHERE 'subagent' = ANY(disabled_tools))
        WHERE disabled_tools && ARRAY['subagent', 'team'];
        """;

    [PostgreSqlFact]
    public async Task SchemaTenMigratesInPlaceRetiresItsChildrenAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema11-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema11-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        var (parent, parentRun, agent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (started, queued) = (Guid.NewGuid(), Guid.NewGuid());
        var (firstRun, secondRun) = (Guid.NewGuid(), Guid.NewGuid());
        // A team as schema 11 holds it: a member with two activations, one that never started, a message, a wait.
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Lead','Lead');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@parent,@owner,@agent,'Parent'),
                (@started,@owner,@agent,'[Subagent] Started'),(@queued,@owner,@agent,'[Subagent] Queued');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@parent_run,@owner,@parent,'running',clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                    exit_code,requested_at,started_at,completed_at)
                VALUES(@tool_a,@owner,@agent,@parent,@parent_run,1,1,'a','subagent','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp()),
                      (@tool_b,@owner,@agent,@parent,@parent_run,2,2,'b','subagent','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp());
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id)
                VALUES(@member_a,@owner,@parent,@parent,@started,'started-1','Started',@tool_a),
                      (@member_b,@owner,@parent,@parent,@queued,'queued-2','Queued',@tool_b);
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@first_run,@owner,@started,'succeeded',clock_timestamp(),clock_timestamp()),(@second_run,@owner,@started,'queued',NULL,NULL);
            INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,child_conversation_id,member_id,
                    settled_at,summary,reported_at)
                SELECT @first_run,@owner,@parent,@parent_run,execution_scope_id,@started,@member_a,clock_timestamp(),'Done.',clock_timestamp()
                FROM runs WHERE id=@parent_run;
            INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,child_conversation_id,member_id)
                SELECT @second_run,@owner,@parent,@parent_run,execution_scope_id,@started,@member_a FROM runs WHERE id=@parent_run;
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,body) VALUES(@message,@owner,@parent,@parent,'Go.');
            INSERT INTO team_message_deliveries(id,owner_user_id,message_id,recipient_conversation_id,authority_run_id,wake)
                VALUES(@delivery,@owner,@message,@queued,@parent_run,TRUE);
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,execution_scope_id)
                SELECT gen_random_uuid(),@owner,@queued,'agent_message',@delivery,'Go.',clock_timestamp(),id FROM execution_scopes
                WHERE conversation_id=@queued AND kind='ordinary';
            INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode) VALUES(@parent,@owner,@parent_run,@tool_b,'all');
            """, ("owner", owner), ("agent", agent), ("parent", parent), ("parent_run", parentRun), ("started", started), ("queued", queued),
            ("tool_a", Guid.NewGuid()), ("tool_b", Guid.NewGuid()), ("member_a", Guid.NewGuid()), ("member_b", Guid.NewGuid()),
            ("first_run", firstRun), ("second_run", secondRun), ("message", Guid.NewGuid()), ("delivery", Guid.NewGuid()));

        await ExecuteAsync(cs, RestoreSchemaTenSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relname IN ('team_members','team_messages','team_message_deliveries','team_waits','subagent_settings')"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND proname = 'harness_activation_live'"));
        Assert.Equal("Started", await ScalarAsync<string>(cs, "SELECT title FROM subagent_tasks WHERE id=@r", ("r", firstRun)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM subagent_tasks"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM runs WHERE conversation_id=@c", ("c", started))); // Transcript kept.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id=@c", ("c", queued)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 10 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }
        // A schema-10 child still to report, as the schema-10 image would leave one in flight.
        await ExecuteAsync(cs, "UPDATE subagent_tasks SET summary=NULL,reported_at=NULL WHERE id=@r", ("r", firstRun));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("task-1", await ScalarAsync<string>(cs, "SELECT handle FROM team_members WHERE conversation_id=@c", ("c", started)));
        Assert.Equal(firstRun, await ScalarAsync<Guid>(cs, "SELECT member_id FROM subagent_tasks WHERE id=@r", ("r", firstRun)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT retire_requested_at IS NOT NULL FROM team_members WHERE conversation_id=@c", ("c", started)));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='team_members'::regclass"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM subagent_settings"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }

    // A binding that switched delegation off keeps it off: the four schema-10 names become the two team tools.
    [PostgreSqlFact]
    public async Task SwitchedOffDelegationStaysOffUnderTheNewToolNames()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var configuration = PostgresTestSupport.Configuration(schema.ConnectionString, $"schema11-tools-{Guid.NewGuid():N}", "Tools");
        await TestDatabase.InitializeAsync(configuration, token);
        var cs = schema.ConnectionString;
        await ExecuteAsync(cs, RestoreSchemaTenSql);
        // The switch rewrite is the migration's own statement, run on rows written as schema 10 stored them.
        const string Rewrite = """
            SELECT ARRAY(SELECT name FROM unnest(@tools::text[]) name WHERE name NOT LIKE 'subagent\_%'
                UNION SELECT unnest(ARRAY['subagent','team']) WHERE 'subagent_create' = ANY(@tools::text[]) ORDER BY 1)
            """;
        Assert.Equal(["exec", "subagent", "team"], await ScalarAsync<string[]>(cs, Rewrite, ("tools", new[] { "exec", "subagent_create", "subagent_wait" })));
        Assert.Equal(["exec"], await ScalarAsync<string[]>(cs, Rewrite, ("tools", new[] { "exec", "subagent_status" })));
        Assert.Contains("'subagent\\_%'", SubagentSchema.Sql, StringComparison.Ordinal);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
    }
}
