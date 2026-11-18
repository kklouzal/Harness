using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 32 (CronJobFeaturesSchema.DeliveryBindingSql, docs/execution.md#results-of-a-scheduled-job): a cron job can post
/// its results to a channel binding chosen in the Cron view (cron_jobs.delivery_binding_id), never together with
/// deliver_to_origin; the binding is keyed with its owner and removing it clears the choice. The memory-lookup rule and the
/// tool switches follow the chosen binding as they follow an origin binding. RestoreSchemaThirtyOneSql is the release's
/// down-SQL: the choice is dropped (those jobs keep their results in Run history; schema 31 cannot represent it), the two
/// functions return to their schema-31 bodies and the stored one-shot retirement rule names deliver_to_origin alone again.
/// Channel messages already queued stay valid schema-31 rows. Run the schema-31 image's migration job afterwards, as for
/// every rollback.
/// </summary>
public sealed class SchemaVersionThirtyTwoPostgreSqlTests
{
    internal const string RestoreSchemaThirtyOneSql = """
        UPDATE harness_schema_version SET version = 31;
        CREATE OR REPLACE FUNCTION harness_memory_lookups_blocked(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_bindings b
                 WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_binding_subconversations sc
                 INNER JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM cron_jobs j
                 INNER JOIN channel_inbound_events e ON e.id=j.origin_event_id AND e.owner_user_id=j.owner_user_id
                 INNER JOIN channel_bindings b ON b.id=e.binding_id AND b.owner_user_id=j.owner_user_id
                 WHERE j.conversation_id=p_conversation AND j.owner_user_id=p_owner AND j.deliver_to_origin),
                FALSE)
        $body$;
        CREATE OR REPLACE FUNCTION harness_run_disabled_tools(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE plpgsql STABLE AS $body$
        DECLARE
            result text[];
        BEGIN
            SELECT parent.disabled_tools INTO result
            FROM subagent_tasks task JOIN runs parent ON parent.id = task.parent_run_id
            WHERE task.child_conversation_id = p_conversation AND task.owner_user_id = p_owner
            ORDER BY task.created_at DESC, task.id DESC LIMIT 1;
            IF FOUND THEN RETURN COALESCE(result, '{}'); END IF;
            SELECT b.disabled_tools INTO result FROM channel_bindings b
            WHERE b.conversation_id = p_conversation AND b.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            SELECT b.disabled_tools INTO result FROM channel_binding_subconversations sc
            JOIN channel_bindings b ON b.id = sc.binding_id AND b.owner_user_id = sc.owner_user_id
            WHERE sc.conversation_id = p_conversation AND sc.owner_user_id = p_owner;
            IF FOUND THEN RETURN result; END IF;
            -- A job that posts its results to a channel runs under that binding's switches, as the binding's own runs do.
            SELECT b.disabled_tools INTO result FROM cron_jobs j
            JOIN channel_inbound_events e ON e.id = j.origin_event_id AND e.owner_user_id = j.owner_user_id
            JOIN channel_bindings b ON b.id = e.binding_id AND b.owner_user_id = j.owner_user_id
            WHERE j.conversation_id = p_conversation AND j.owner_user_id = p_owner AND j.deliver_to_origin;
            IF FOUND THEN RETURN result; END IF;
            RETURN '{}';
        END $body$;
        -- Stored owner-discovery functions embed the one-shot retirement rule (CronJobStore.FinishedOneShotSql); its
        -- schema-32 form names the column dropped below, so it is put back to the schema-31 form.
        DO $restore_cron_binding_rule$ DECLARE f record; BEGIN
            FOR f IN SELECT p.oid FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace
                AND p.prosrc LIKE '%(j.deliver_to_origin OR j.delivery_binding_id IS NOT NULL)%' LOOP
                EXECUTE replace(pg_get_functiondef(f.oid), '(j.deliver_to_origin OR j.delivery_binding_id IS NOT NULL)', 'j.deliver_to_origin');
            END LOOP;
        END $restore_cron_binding_rule$;
        DROP INDEX IF EXISTS cron_jobs_delivery_binding_idx;
        ALTER TABLE cron_jobs DROP CONSTRAINT IF EXISTS cron_jobs_one_destination_check,
            DROP CONSTRAINT IF EXISTS cron_jobs_delivery_binding_fkey,
            DROP COLUMN IF EXISTS delivery_binding_id;
        """;

    [PostgreSqlFact]
    public async Task SchemaThirtyOneGainsTheChosenBindingAndTheDownSqlRestoresSchemaThirtyOne()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema32-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema32-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        var (agent, bound, jobConversation, account, binding, job) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@bound,@owner,@agent,'Room'),(@job_conversation,@owner,@agent,'Scheduled job');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,multi_user)
                VALUES(@binding,@owner,@account,@agent,@bound,'Room','group','server','room','text',TRUE);
            INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,max_run_duration_seconds,isolated,one_shot,
                    next_run_at,delivery_binding_id)
                VALUES(@job,@owner,@agent,@job_conversation,'Check the build.',86400,3600,FALSE,FALSE,clock_timestamp() + interval '1 day',@binding);
            """, ("owner", owner), ("agent", agent), ("account", account), ("binding", binding), ("bound", bound),
            ("job_conversation", jobConversation), ("job", job));
        // The chosen multi-user binding without memory lookups blocks the job's lookups.
        Assert.True(await ScalarAsync<bool>(cs, "SELECT harness_memory_lookups_blocked(@owner,@conversation)", ("owner", owner), ("conversation", jobConversation)));
        // One destination at a time, and only one of the owner's bindings.
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE cron_jobs SET deliver_to_origin=TRUE WHERE id=@job", ("job", job)))).SqlState);
        Assert.Equal("23503", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE cron_jobs SET delivery_binding_id=gen_random_uuid() WHERE id=@job", ("job", job)))).SqlState);

        // Down: the column, its key and its check are gone, no stored function names it, the job stays, and this build
        // refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + SchemaVersionThirtyNinePostgreSqlTests.RestoreSchemaThirtyEightSql + SchemaVersionThirtyEightPostgreSqlTests.RestoreSchemaThirtySevenSql + SchemaVersionThirtySevenPostgreSqlTests.RestoreSchemaThirtySixSql + SchemaVersionThirtySixPostgreSqlTests.RestoreSchemaThirtyFiveSql + SchemaVersionThirtyFivePostgreSqlTests.RestoreSchemaThirtyFourSql + SchemaVersionThirtyFourPostgreSqlTests.RestoreSchemaThirtyThreeSql
            + SchemaVersionThirtyThreePostgreSqlTests.RestoreSchemaThirtyTwoSql + RestoreSchemaThirtyOneSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='cron_jobs'::regclass AND attname='delivery_binding_id' AND NOT attisdropped"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace=current_schema()::regnamespace AND prosrc LIKE '%delivery_binding_id%'"));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM cron_jobs WHERE id=@job AND NOT deliver_to_origin", ("job", job)));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT harness_memory_lookups_blocked(@owner,@conversation)", ("owner", owner), ("conversation", jobConversation)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 31 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the job delivers nowhere until a binding is chosen again, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT delivery_binding_id IS NULL FROM cron_jobs WHERE id=@job", ("job", job)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));

        // Removing the chosen binding clears the choice; the job stays.
        await ExecuteAsync(cs, "UPDATE cron_jobs SET delivery_binding_id=@binding WHERE id=@job", ("binding", binding), ("job", job));
        await ExecuteAsync(cs, "DELETE FROM channel_bindings WHERE id=@binding", ("binding", binding));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT delivery_binding_id IS NULL FROM cron_jobs WHERE id=@job", ("job", job)));
    }
}
