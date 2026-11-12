using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schemas 18 to 23 (and every later step: the migration runs to the current schema and the down chain starts at it,
/// so schema 24's checkpoint notice column, schema 25's run announcement, schema 26's channel names and schema 27's
/// skill origin are applied and removed on the way, with stops at 26 and 24 for the later down-SQL over the same rows) as one sequence over a schema-17 database that
/// holds rows in every table the six steps touch: the
/// release applies them in one migration to production data, while each SchemaVersion* class rehearses its own step
/// over an almost empty database. The rows are written in schema 17's shape (after the whole down chain,
/// SchemaVersionEighteenPostgreSqlTests.RestoreSchemaSeventeenSql), must come through the migration unchanged with the
/// new columns at their defaults, must work with the replaced functions and triggers, and must come back unchanged
/// through the down chain, which removes only what schema 17 cannot hold.
/// </summary>
public sealed class SchemaChainSeventeenToTwentyThreePostgreSqlTests
{
    // Every seeded row by its schema-17 columns: equal before and after means nothing was lost or rewritten.
    private const string StateSql = """
        SELECT concat_ws('|',
            (SELECT md5(string_agg(concat(id, name, active_memory), ',' ORDER BY id)) FROM agents),
            (SELECT md5(string_agg(concat(id, title), ',' ORDER BY id)) FROM conversations),
            (SELECT md5(string_agg(concat(id, status, request_id), ',' ORDER BY id)) FROM runs),
            (SELECT md5(string_agg(concat(id, role, md5(content)), ',' ORDER BY id)) FROM messages),
            (SELECT md5(string_agg(concat(id, prompt, interval_seconds, isolated, one_shot, next_run_at), ',' ORDER BY id)) FROM cron_jobs),
            (SELECT md5(string_agg(concat(run_id, cron_job_id, scheduled_for), ',' ORDER BY run_id)) FROM cron_job_runs),
            (SELECT md5(string_agg(concat(id, source_event_id, source_run_id, status, content, route_generation, connection_generation), ',' ORDER BY id)) FROM channel_outbox),
            (SELECT md5(string_agg(concat(id, run_id, request_id, content, disposition, delivery_status, promoted_run_id), ',' ORDER BY id)) FROM run_steering_requests WHERE disposition <> 'queued'),
            (SELECT md5(string_agg(concat(id, sequence, kind, run_id, ref_name, label), ',' ORDER BY id)) FROM coding_checkpoints),
            (SELECT md5(string_agg(concat(id, checkpoint_id, state), ',' ORDER BY id)) FROM coding_rewinds),
            (SELECT md5(string_agg(concat(id, name, url, auth_kind), ',' ORDER BY id)) FROM mcp_servers),
            (SELECT md5(string_agg(concat(server_id, kind, encode(ciphertext, 'hex')), ',' ORDER BY server_id, kind)) FROM mcp_credentials),
            (SELECT md5(string_agg(concat(action, target_user_id, at), ',' ORDER BY at, action)) FROM account_audit_events))
        """;

    // A step's time grows with the data (the message text index), so the migration job has no client-side statement limit.
    [Fact]
    public void TheMigrationConnectionHasNoCommandTimeout() =>
        Assert.Equal(0, new Npgsql.NpgsqlConnectionStringBuilder(DatabaseInitializer.MigrationConnectionString("Host=db;Username=u")).CommandTimeout);

    [PostgreSqlFact]
    public async Task ASchemaSeventeenDatabaseWithRowsInEveryTouchedTableMigratesToTheCurrentSchemaAndBackUnchanged()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"chain-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"chain-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Schema 17, with rows as the released image writes them.
        await ExecuteAsync(cs, SchemaVersionEighteenPostgreSqlTests.RestoreSchemaSeventeenSql);
        var (agent, web, jobConversation, coding, bound) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (account, binding, inbound, job, jobRun, active, earlier, codingRun, project) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (turn, milestone, sharedServer, openServer) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string Sha = "0123456789abcdef0123456789abcdef01234567";
        (string, object)[] ids =
        [
            ("owner", owner), ("agent", agent), ("web", web), ("job_conversation", jobConversation), ("coding", coding), ("bound", bound),
            ("account", account), ("binding", binding), ("inbound", inbound), ("job", job), ("job_run", jobRun), ("active", active),
            ("earlier", earlier), ("coding_run", codingRun), ("project", project), ("turn", turn), ("milestone", milestone),
            ("shared_server", sharedServer), ("open_server", openServer), ("sha", Sha), ("ciphertext", new byte[40]),
        ];
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES
                (@web,@owner,@agent,'Web'),(@job_conversation,@owner,@agent,'Scheduled job'),(@coding,@owner,@agent,'Coding'),(@bound,@owner,@agent,'Room');

            -- A finished turn, and an active one with steering that waits for its next tool step.
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@earlier,@owner,@web,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@active,@owner,@web,'running',clock_timestamp());
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES
                (gen_random_uuid(),@owner,@web,@earlier,0,'user','Summarise the quarterly harvest report.'),
                (gen_random_uuid(),@owner,@web,@earlier,1,'assistant','The harvest was good.'),
                (gen_random_uuid(),@owner,@web,@active,0,'user','Work');
            -- The largest message of distinct short tokens the table admits: its text-search vector, unbounded, would
            -- exceed PostgreSQL's limit and fail the index build (ConversationMessageSearch.MaximumIndexedCharacters).
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                SELECT gen_random_uuid(),@owner,@web,@earlier,2,'assistant',string_agg(lpad(to_hex(n),5,'0'),' ') FROM generate_series(1,170000) n;
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status,delivered_at,promoted_run_id) VALUES
                (gen_random_uuid(),@owner,@web,@active,'steer-kept','Steering kept','boundary','pending',NULL,NULL),
                (gen_random_uuid(),@owner,@web,@earlier,'steered','Delivered natively','steer','delivered',clock_timestamp(),NULL),
                (gen_random_uuid(),@owner,@web,@earlier,'promoted','Became the next turn','next_turn','delivered',clock_timestamp(),@active);

            -- A channel binding with an answered message in its outbox.
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode)
                VALUES(@binding,@owner,@account,@agent,@bound,'Room','group','server','room','text');
            INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_scope_id,native_conversation_id,
                    native_user_id,native_message_id,content,status,binding_id,route_generation,connection_generation,conversation_id)
                SELECT @inbound,@owner,@account,'message:' || @inbound,'message','group','server','room','user',@inbound::text,'Hi','admitted',
                    id,route_generation,0,conversation_id FROM channel_bindings WHERE id=@binding;
            INSERT INTO channel_outbox(id,owner_user_id,account_id,source_event_id,source_run_id,conversation_kind,native_scope_id,native_conversation_id,content,presentation_pending,status,last_error) VALUES
                (gen_random_uuid(),@owner,@account,@inbound,NULL,'group','server','room','Reply',FALSE,'queued',NULL),
                (gen_random_uuid(),@owner,@account,@inbound,@earlier,'group','server','room','Second reply',FALSE,'failed','Not sent.');

            -- An interval cron job with a finished occurrence.
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,next_run_at)
                VALUES(@job,@owner,@agent,@job_conversation,'Check the build.',86400,3600,FALSE,FALSE,clock_timestamp() + interval '1 day');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@job_run,@owner,@job_conversation,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for) VALUES(@job,@job_run,@owner,@agent,@job_conversation,clock_timestamp());

            -- A coding branch with a checkpoint of every kind, each made by a run except the branch start, and a rewind.
            INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at) VALUES(@coding_run,@owner,@coding,'succeeded',clock_timestamp());
            INSERT INTO projects(id,owner_user_id,name,default_branch,default_agent_id,state,main_commit) VALUES(@project,@owner,'Project','main',@agent,'ready',@sha);
            INSERT INTO project_branches(conversation_id,owner_user_id,project_id,agent_id,branch_name,base_commit,worktree_state)
                VALUES(@coding,@owner,@project,@agent,'harness/coding-1234abcd',@sha,'pending');
            INSERT INTO coding_checkpoints(id,conversation_id,sequence,kind,run_id,ref_name,commit_sha,tree_sha,label) VALUES
                (gen_random_uuid(),@coding,1,'base',NULL,NULL,@sha,@sha,NULL),
                (gen_random_uuid(),@coding,2,'snapshot',@coding_run,'refs/harness/snapshots/a',@sha,@sha,NULL),
                (@turn,@coding,3,'turn',@coding_run,NULL,@sha,@sha,'Turn'),
                (gen_random_uuid(),@coding,4,'sync',@coding_run,NULL,@sha,@sha,'Synced with main'),
                (@milestone,@coding,5,'milestone',@coding_run,NULL,@sha,@sha,'By the agent');
            INSERT INTO coding_rewinds(id,conversation_id,checkpoint_id,scope,origin,safety_ref,safety_commit,previous_tip,restored_paths,state)
                VALUES(gen_random_uuid(),@coding,@milestone,'files','user','refs/harness/safety/a',@sha,@sha,1,'restored');

            -- MCP servers, one with the shared credential an Administrator entered.
            INSERT INTO mcp_servers(id,name,url,auth_kind) VALUES(@shared_server,'tickets','https://tickets.example/mcp','bearer'),(@open_server,'open','https://open.example/mcp','none');
            INSERT INTO mcp_credentials(server_id,kind,ciphertext,has_token) VALUES(@shared_server,'static',@ciphertext,TRUE);

            -- The audit, with sign-ins.
            INSERT INTO account_audit_events(at,actor_user_id,action,target_user_id,resource_class,outcome)
                SELECT clock_timestamp() - make_interval(secs => n), @owner, CASE WHEN n % 3 = 0 THEN 'session.login' ELSE 'session.logout' END, @owner, 'session', 'applied'
                FROM generate_series(1, 30) n;
            """, ids);
        var seeded = await ScalarAsync<string>(cs, StateSql);

        // Up, twice (the migration job runs again at every server start).
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(seeded, await ScalarAsync<string>(cs, StateSql));
        // The new columns at their defaults: nothing is dated, paused, delivered, queued with files or per-account.
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT NOT EXISTS(SELECT 1 FROM conversations WHERE created_at IS NOT NULL)
               AND NOT EXISTS(SELECT 1 FROM cron_jobs WHERE paused_at IS NOT NULL OR local_time IS NOT NULL OR weekdays IS NOT NULL
                   OR origin_conversation_id IS NOT NULL OR origin_event_id IS NOT NULL OR deliver_to_origin)
               AND NOT EXISTS(SELECT 1 FROM cron_job_runs WHERE delivery IS NOT NULL OR delivery_detail IS NOT NULL OR delivered_at IS NOT NULL)
               AND NOT EXISTS(SELECT 1 FROM channel_outbox WHERE source_event_id IS NULL OR source_cron_run_id IS NOT NULL)
               AND NOT EXISTS(SELECT 1 FROM run_steering_requests WHERE attachment_ids <> '{}')
               AND NOT EXISTS(SELECT 1 FROM agents WHERE active_memory_calibration_requested_at IS NOT NULL)
               AND NOT EXISTS(SELECT 1 FROM mcp_servers WHERE credential_mode <> 'shared')
               AND NOT EXISTS(SELECT 1 FROM mcp_account_credentials)
            """));
        // Every constraint the steps added or replaced was validated against the rows above.
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_constraint WHERE connamespace=current_schema()::regnamespace AND NOT convalidated"));
        // Existing messages are in the text index, the oversized one by its first characters only; another like it is accepted.
        var indexed = $"to_tsvector('simple', left(content, {ConversationMessageSearch.MaximumIndexedCharacters}))";
        Assert.Equal(2L, await ScalarAsync<long>(cs, $"SELECT count(*) FROM messages WHERE {indexed} @@ to_tsquery('simple', '''harvest'':*')"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, $"SELECT count(*) FROM messages WHERE {indexed} @@ to_tsquery('simple', '''00001''')"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, $"SELECT count(*) FROM messages WHERE {indexed} @@ to_tsquery('simple', '''{170000:x5}''')"));
        await ExecuteAsync(cs, """
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                SELECT gen_random_uuid(),@owner,@web,@active,1,'assistant',string_agg(lpad(to_hex(n),5,'0'),' ') FROM generate_series(200000,370000) n;
            """, ("owner", owner), ("web", web), ("active", active));
        // An outbox row written as the released channel code writes it still takes its source event's lineage.
        await ExecuteAsync(cs, """
            INSERT INTO channel_outbox(id,owner_user_id,account_id,source_event_id,source_run_id,conversation_kind,native_scope_id,native_conversation_id,content,presentation_pending,status)
                VALUES(gen_random_uuid(),@owner,@account,@inbound,@active,'group','server','room','Third reply',FALSE,'queued');
            """, ("owner", owner), ("account", account), ("inbound", inbound), ("active", active));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(DISTINCT (binding_id, route_generation, connection_generation)) FROM channel_outbox"));
        // The replaced promotion function with rows that waited through the migration: the run's end makes the steering
        // the next turn, and a message queued behind that turn waits for it.
        await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                VALUES(gen_random_uuid(),@owner,@web,@active,'queued-after','Queued after the upgrade','queued','pending');
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@active;
            """, ("owner", owner), ("web", web), ("active", active));
        Assert.Equal("Steering kept", await ScalarAsync<string>(cs,
            "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.conversation_id=@web AND r.status='queued'", ("web", web)));
        Assert.Equal("queued", await ScalarAsync<string>(cs, """
            SELECT s.disposition FROM run_steering_requests s JOIN runs r ON r.id=s.run_id AND r.status='queued' WHERE s.request_id='queued-after'
            """));
        // The replaced checkpoint check with the rows it was validated against: a user's milestone needs no run, a turn does.
        await ExecuteAsync(cs, "UPDATE coding_checkpoints SET run_id=NULL WHERE id=@id", ("id", milestone));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE coding_checkpoints SET run_id=NULL WHERE id=@id", ("id", turn)))).SqlState);
        await ExecuteAsync(cs, "UPDATE coding_checkpoints SET run_id=@run WHERE id=@id", ("id", milestone), ("run", codingRun));

        // Schemas 24 to 28 are in place over these rows: the checkpoint notice column, the run announcement, the channel
        // name of a binding, the skill origin and a request's own skills.
        const string LaterStepsSql = """
            SELECT concat(
                (SELECT count(*) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='coding_checkpoints' AND column_name='noted_at'),
                (SELECT count(*) FROM pg_trigger WHERE tgrelid='runs'::regclass AND tgname='runs_directory_activity'),
                (SELECT count(*) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='channel_bindings' AND column_name='native_conversation_name'),
                (SELECT count(*) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='skills' AND column_name='origin'),
                (SELECT count(*) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='runs' AND column_name='request_skill_ids'))
            """;
        Assert.Equal("11111", await ScalarAsync<string>(cs, LaterStepsSql));

        // Down to 27 first: schema 28's step alone goes and every row stays.
        var beforeDown = await ScalarAsync<string>(cs, StateSql);
        await ExecuteAsync(cs, SchemaVersionTwentyEightPostgreSqlTests.RestoreSchemaTwentySevenSql);
        Assert.Equal(27, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("11110", await ScalarAsync<string>(cs, LaterStepsSql));
        Assert.Equal(beforeDown, await ScalarAsync<string>(cs, StateSql));

        // Then down to 26 (the chain repeats schema 28's step, which finds nothing left): schema 27's step goes and
        // every row stays.
        await ExecuteAsync(cs, SchemaVersionTwentySevenPostgreSqlTests.RestoreSchemaTwentySixSql);
        Assert.Equal(26, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("11100", await ScalarAsync<string>(cs, LaterStepsSql));
        Assert.Equal(beforeDown, await ScalarAsync<string>(cs, StateSql));

        // Then down to 24 (the chain repeats the steps of schemas 28 and 27, which find nothing left): every row stays,
        // and a turn is written as before.
        await ExecuteAsync(cs, SchemaVersionTwentyFivePostgreSqlTests.RestoreSchemaTwentyFourSql);
        Assert.Equal(24, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("10000", await ScalarAsync<string>(cs, LaterStepsSql));
        Assert.Equal(beforeDown, await ScalarAsync<string>(cs, StateSql));
        await ExecuteAsync(cs, "INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(gen_random_uuid(),@owner,@job_conversation,'cancelled')",
            ("owner", owner), ("job_conversation", jobConversation));

        // Down the rest of the chain (it starts with schema 25's step again, which finds nothing left to remove): only
        // what schema 17 cannot hold goes (the queued message), every other row is as it was.
        beforeDown = await ScalarAsync<string>(cs, StateSql);
        await ExecuteAsync(cs, SchemaVersionEighteenPostgreSqlTests.RestoreSchemaSeventeenSql);
        Assert.Equal(17, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE request_id='queued-after'"));
        Assert.Equal(beforeDown, await ScalarAsync<string>(cs, StateSql));

        // And up again: the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
