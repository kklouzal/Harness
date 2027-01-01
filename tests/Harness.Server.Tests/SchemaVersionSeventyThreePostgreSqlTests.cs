using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-72 catalog from schema 77: what came after (74 to 77), and schema 73: a person's Stop had no columns of its own, and what stood under a run ended with it.
public static class ConversationStopSchemaRollback
{
    internal const string Sql = ProviderTimeoutSchemaRollback.Sql + $"""
        DO $restore72$ DECLARE stored record; restored text; BEGIN
            IF (SELECT version FROM harness_schema_version) <> 73 THEN RETURN; END IF;
            DROP TRIGGER harness_resume_after_stop_trigger ON runs;
            DROP FUNCTION harness_resume_after_stop();
            DROP TRIGGER harness_end_team_with_scope_trigger ON execution_scopes;
            DROP FUNCTION harness_end_team_with_scope();
            FOR stored IN SELECT p.oid::regprocedure AS name, replace(pg_get_functiondef(p.oid), E'\r\n', E'\n') AS ddl FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosrc ~ 'quiet_scope|team_epoch|team_goes_on' LOOP
                restored := replace(stored.ddl, $held${ConversationStop.HeldWakeSql}$held$, 'FALSE');
                restored := regexp_replace(restored,
                    'wake_origin\.autonomous_epoch >= CASE WHEN wake\.kind IN \(''subagent'',''team_notice''\)\s+THEN COALESCE\(wake_scope\.team_epoch,wake_scope\.autonomous_epoch\) ELSE wake_scope\.autonomous_epoch END',
                    'wake_origin.autonomous_epoch=wake_scope.autonomous_epoch', 'g');
                restored := replace(restored,
                    'wake_authority.autonomous_epoch >= COALESCE(wake_authority_scope.team_epoch,wake_authority_scope.autonomous_epoch)',
                    'wake_authority.autonomous_epoch=wake_authority_scope.autonomous_epoch');
                restored := replace(restored,
                    '((voice_origin.status=''cancelled'' AND NOT voice_origin.team_goes_on) OR NOT', '(voice_origin.status=''cancelled'' OR NOT');
                restored := regexp_replace(restored,
                    'authority\.status = ''failed'' OR \(authority\.status = ''cancelled'' AND NOT authority\.team_goes_on\)\s+OR authority\.autonomous_epoch < COALESCE\(scope\.team_epoch, scope\.autonomous_epoch\)',
                    'authority.status IN (''failed'',''cancelled'') OR authority.autonomous_epoch <> scope.autonomous_epoch');
                IF restored ~ 'quiet_scope|team_epoch|team_goes_on' THEN RAISE EXCEPTION 'schema 73''s Stop is still in %', stored.name; END IF;
                EXECUTE restored;
            END LOOP;
            ALTER TABLE runs DROP COLUMN team_goes_on;
            ALTER TABLE execution_scopes DROP COLUMN team_epoch, DROP COLUMN stopped_at, DROP COLUMN resumed_run_id;
            UPDATE harness_schema_version SET version=72;
        END $restore72$;

        """;
}

/// <summary>Schema 73: a person's Stop ends one conversation's work and leaves its subagents (ConversationStop).</summary>
public sealed class SchemaVersionSeventyThreePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeHasTheCatalogOfAFreshInstallationAndKeepsWhatAnOlderStopEnded()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema73-{Guid.NewGuid():N}", "Stop");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, ConversationStopSchemaRollback.Sql);
        Assert.Equal(72, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));

        // One main agent at work with a subagent, and one that schema 72's Stop ended with its subagent still to be cancelled.
        var working = await TeamAsync();
        var stopped = await TeamAsync();
        await ExecuteAsync(cs, """
            UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run;
            UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run);
            """, ("run", stopped.Main));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            Assert.True(await LiveAsync(working.Child));
            Assert.False(await LiveAsync(stopped.Child));
        }

        Task<bool> LiveAsync(Guid run) => ScalarAsync<bool>(cs, "SELECT harness_activation_live(@run)", ("run", run));

        async Task<(Guid Main, Guid Child)> TeamAsync()
        {
            var (agent, parent, child, member, main, activation) =
                (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(cs, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@parent, @owner, @agent, 'Garden'), (@child, @owner, @agent, 'Beds');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@main, @owner, @parent, 'running', clock_timestamp()),
                    (@activation, @owner, @child, 'running', clock_timestamp());
                INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, conversation_id, handle, title)
                    VALUES (@member, @owner, @parent, @parent, @child, 'beds-1', 'Beds');
                INSERT INTO subagent_tasks (id, owner_user_id, parent_conversation_id, parent_run_id, parent_execution_scope_id, child_conversation_id, member_id)
                    SELECT @activation, @owner, @parent, @main, execution_scope_id, @child, @member FROM runs WHERE id=@main;
                """, ("agent", agent), ("owner", owner), ("parent", parent), ("child", child), ("main", main), ("activation", activation), ("member", member));
            return (main, activation);
        }
    }
}
