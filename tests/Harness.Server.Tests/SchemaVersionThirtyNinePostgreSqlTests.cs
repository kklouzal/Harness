using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 39 (ChannelAudienceAdmission.AdmittedDetailSql, docs/channels.md "Audience threshold"): an event that the binding's
/// Audience threshold alone admitted (or that waits to be answered for that reason) carries
/// <c>disposition_detail = 'audience'</c>; the migration gives it to the events whose score row says respond/audience.
/// RestoreSchemaThirtyEightSql is the release's down-SQL: it clears that detail, restores schema 35's check and stamps
/// version 38. It acts only while the check allows the detail, so it composes with the earlier steps' down-SQL. Run the
/// schema-38 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionThirtyNinePostgreSqlTests
{
    internal const string RestoreSchemaThirtyEightSql = """
        DO $restore39$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid=to_regclass(format('%I.channel_inbound_events', current_schema()))
                    AND conname='channel_inbound_events_disposition_detail_check' AND pg_get_constraintdef(oid) LIKE '%audience%') THEN
                UPDATE harness_schema_version SET version = 38;
                UPDATE channel_inbound_events SET disposition_detail=NULL WHERE disposition_detail='audience';
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_disposition_detail_check;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned'));
            END IF;
        END $restore39$;
        """;

    [PostgreSqlFact]
    public async Task AnAudienceAdmissionIsKeptOnItsEventAndTheDownSqlRestoresSchemaThirtyEight()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema39-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema39-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        await ExecuteAsync(cs, SchemaVersionFiftyTwoPostgreSqlTests.RestoreSchemaFiftyOneSql);

        var (agent, account, conversation, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,require_agent_name,multi_user)
                VALUES(@binding,@owner,@account,@agent,@conversation,'Room','group','server','room','text',TRUE,TRUE);
            """, ("owner", owner), ("agent", agent), ("account", account), ("conversation", conversation), ("binding", binding));
        // Below schema 46 a row also holds the legacy and shadow decisions (SchemaVersionFortySixPostgreSqlTests).
        var (decisionColumns, decisionValues) = ("", "");
        async Task<Guid> EventAsync(string status, string disposition, string? live = null, string? reason = null)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync(cs, $$"""
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,disposition,binding_id)
                    VALUES(@event,@owner,@account,@key,'message','group','room','u1',@key,'what time is it','text',@status,@disposition,@binding);
                INSERT INTO channel_addressee_scores(event_id,owner_user_id,binding_id,conversation_id,channel_mode,occurred_at,release,
                        latency_ms,agent_probability,unclear,to_group,people,live_decision,live_reason,{{decisionColumns}}history_lines,roster_source,
                        present_count,active_speakers,crowded)
                    SELECT @event,@owner,@binding,@conversation,'text',now(),'rc2.1',12.5,0.95,0.01,0.01,
                        '[{"label":"Nova","isAgent":true,"probability":0.95}]','respond',@reason,{{decisionValues}}0,'activity',NULL,0,FALSE
                    WHERE @live;
                """, ("owner", owner), ("account", account), ("conversation", conversation), ("binding", binding), ("event", id),
                ("key", id.ToString("N")), ("status", status), ("disposition", disposition), ("live", live is not null),
                ("reason", reason ?? "always"));
            return id;
        }
        Task<string> Detail(Guid id) => ScalarAsync<string>(cs,
            "SELECT COALESCE(disposition_detail, '-') FROM channel_inbound_events WHERE id=@event", ("event", id));
        Task SetDetailAsync(Guid id, string detail) => ExecuteAsync(cs,
            "UPDATE channel_inbound_events SET disposition_detail=@detail WHERE id=@event", ("event", id), ("detail", detail));

        // The detail is allowed; any other value is not.
        var admitted = await EventAsync("admitted", "turn_admitted");
        await SetDetailAsync(admitted, "audience");
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SetDetailAsync(admitted, "threshold"))).SqlState);

        // Down, twice (idempotent): version 38, the detail cleared and refused, and this build refuses the database.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + RestoreSchemaThirtyEightSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + SchemaVersionFortyTwoPostgreSqlTests.RestoreSchemaFortyOneSql + SchemaVersionFortyOnePostgreSqlTests.RestoreSchemaFortySql + SchemaVersionFortyPostgreSqlTests.RestoreSchemaThirtyNineSql + RestoreSchemaThirtyEightSql);
        Assert.Equal(38, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        (decisionColumns, decisionValues) = ("legacy_decision,shadow_decision,shadow_reason,", "'ignore','ignore','none',");
        Assert.Equal("-", await Detail(admitted));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SetDetailAsync(admitted, "audience"))).SqlState);
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 38 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Rows schema 38 wrote: an admitted or waiting message the threshold answered, one answered for another reason, and
        // one left unaddressed.
        var byThreshold = await EventAsync("admitted", "message_edited", "respond", "audience");
        var waiting = await EventAsync("received", "waiting_for_active_run", "respond", "audience");
        var byQuestion = await EventAsync("admitted", "turn_admitted", "respond", "always");
        var ignored = await EventAsync("ignored", "agent_name_not_present");

        // Up again, twice: the threshold's admissions get the detail, nothing else does, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("model", await Detail(byThreshold));
        Assert.Equal("model", await Detail(waiting));
        Assert.Equal("-", await Detail(byQuestion));
        Assert.Equal("-", await Detail(ignored));
        Assert.Equal("-", await Detail(admitted));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
