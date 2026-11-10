using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 13 (subagent teams releases 2 and 3, review/subagents/implementation-r23.md): message kinds and board numbers,
/// board read positions, the delegates flag, implicit waits on children, the nesting and budget settings, the activation
/// chain and team-turn functions and the wait-for-children trigger. RestoreSchemaTwelveSql is also the release's down-SQL:
/// it deletes nested members (depth above 1, with their conversations), board posts and their reply deliveries, implicit
/// waits and read positions, and resets the new settings to their defaults (it keeps harness_activation_live,
/// team_waits.on_children and the settings columns, which harness_owners_with_goal_evidence reads through the wake
/// predicates until the schema-12 migration job rewrites it). A schema-12 database migrates in place again and ends with the catalog a
/// fresh one has; schema 11's tasks become kind task.
/// </summary>
public sealed class SchemaVersionThirteenPostgreSqlTests
{
    // From this build's schema: schema 14's down-SQL first.
    internal const string RestoreSchemaTwelveSql = SchemaVersionFourteenPostgreSqlTests.RestoreSchemaThirteenSql + """
        UPDATE harness_schema_version SET version = 12;
        DROP TRIGGER IF EXISTS runs_member_waits_for_children ON runs;
        -- harness_activation_live, team_waits.on_children and the five new subagent_settings columns stay (reset to their
        -- defaults): a function that embeds the wake predicates (harness_owners_with_goal_evidence) reads them until the
        -- schema-12 migration job rewrites it, schema 12 never uses them, and a later upgrade finds them in place.
        DROP FUNCTION IF EXISTS harness_member_waits_for_children(), harness_team_turn_tokens(uuid), harness_team_turn_start(uuid);
        DELETE FROM team_members WHERE depth > 1;
        DELETE FROM conversation_wakes w USING team_message_deliveries d JOIN team_messages m ON m.id = d.message_id
            WHERE w.kind = 'agent_message' AND w.source_id = d.id AND m.kind = 'post';
        DELETE FROM team_messages WHERE kind = 'post';
        DROP INDEX IF EXISTS team_messages_post_idx, team_messages_reply_idx;
        ALTER TABLE team_messages DROP CONSTRAINT team_messages_number_check, DROP COLUMN number, DROP COLUMN kind;
        DROP TABLE team_board_reads;
        DELETE FROM team_waits WHERE tool_execution_id IS NULL;
        ALTER TABLE team_waits ALTER COLUMN tool_execution_id SET NOT NULL;
        ALTER TABLE team_members DROP COLUMN delegates;
        UPDATE subagent_settings SET max_depth = 1, active_members_per_team = 8, messages_per_turn = 200,
            messages_per_activation = 20, team_token_budget = 0;
        """;

    [PostgreSqlFact]
    public async Task SchemaTwelveMigratesInPlaceAndTheDownSqlRemovesWhatSchemaThirteenAdded()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema13-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema13-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        var (root, lead, leaf, run, agent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (leadMember, task, post, reply) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // A schema-13 team: a lead with a nested leaf, a task, a board post with a pushed reply, an implicit wait.
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Lead','Lead');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@root,@owner,@agent,'Root'),
                (@lead,@owner,@agent,'[Subagent] Lead'),(@leaf,@owner,@agent,'[Subagent] Leaf');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@root,'running',clock_timestamp());
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,delegates)
                VALUES(@lead_member,@owner,@root,@root,@lead,'lead-1','Lead',TRUE);
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,conversation_id,handle,title)
                VALUES(gen_random_uuid(),@owner,@root,@lead,@lead_member,2,@leaf,'leaf-2','Leaf');
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,body) VALUES(@task,@owner,@root,@root,'task','Go.');
            INSERT INTO team_message_deliveries(id,owner_user_id,message_id,recipient_conversation_id,authority_run_id,wake)
                VALUES(gen_random_uuid(),@owner,@task,@lead,@run,TRUE);
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,number,body)
                VALUES(@post,@owner,@root,@lead,'post',1,'Found it.');
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,number,reply_to,body)
                VALUES(@reply,@owner,@root,@root,'post',2,@post,'Thanks.');
            INSERT INTO team_board_reads(conversation_id,owner_user_id,read_through) VALUES(@root,@owner,2);
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                VALUES(@lead_run,@owner,@lead,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO team_waits(conversation_id,owner_user_id,run_id,mode,on_children) VALUES(@lead,@owner,@lead_run,'all',TRUE);
            UPDATE subagent_settings SET max_depth=3,team_token_budget=50000;
            """, ("owner", owner), ("agent", agent), ("root", root), ("lead", lead), ("leaf", leaf), ("run", run),
            ("lead_member", leadMember), ("task", task), ("post", post), ("reply", reply), ("lead_run", Guid.NewGuid()));

        await ExecuteAsync(cs, RestoreSchemaTwelveSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id=@c", ("c", leaf)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM team_messages"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM team_waits"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relname='team_board_reads'"));
        Assert.Equal(0L, await ScalarAsync<long>(cs,
            "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND proname LIKE 'harness_team_turn%'"));

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        // Schema 12 knew no kinds: a member's first message from its parent is its task.
        Assert.Equal("task", await ScalarAsync<string>(cs, "SELECT kind FROM team_messages WHERE id=@m", ("m", task)));
        Assert.Equal((1, 0L), (await ScalarAsync<int>(cs, "SELECT max_depth FROM subagent_settings"),
            await ScalarAsync<long>(cs, "SELECT team_token_budget FROM subagent_settings")));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='team_board_reads'::regclass"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
