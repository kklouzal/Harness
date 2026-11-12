using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 27 (SkillStore.UserSkillsSchemaSql, docs/goals-and-skills.md "Your own skills"): skills.origin with its check
/// (an owner's own skill has no creation agent and is never shadow), the 'user_authored' revision validation, the
/// message_skill_attachments table, run_steering_requests.skill_ids, harness_attach_message_skills and the trigger that
/// binds a delivered request's skills to its message. Existing skills become 'learned'. RestoreSchemaTwentySixSql is
/// the release's down-SQL: it removes those, and with them the owner-written skills and every attachment (schema 26
/// has no place for them; restore pre-v27.dump to keep them) with their tombstones; learned skills and theirs are
/// untouched. Run the schema-26 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentySevenPostgreSqlTests
{
    internal const string RestoreSchemaTwentySixSql = SchemaVersionTwentyEightPostgreSqlTests.RestoreSchemaTwentySevenSql + """
        UPDATE harness_schema_version SET version = 26;
        DROP TRIGGER IF EXISTS run_steering_requests_skills_delivered ON run_steering_requests;
        DROP FUNCTION IF EXISTS harness_steering_skills_delivered();
        DROP FUNCTION IF EXISTS harness_attach_message_skills(uuid, uuid[]);
        ALTER TABLE run_steering_requests DROP COLUMN IF EXISTS skill_ids;
        DROP TABLE IF EXISTS message_skill_attachments;
        -- Idempotent, as every step of the chain is: a later down-migration repeats it.
        DO $down$ BEGIN
            IF EXISTS(SELECT 1 FROM pg_attribute WHERE attrelid='skills'::regclass AND attname='origin' AND NOT attisdropped) THEN
                DELETE FROM skills WHERE origin='user';
            END IF;
        END $down$;
        -- The deletions' tombstones (and those of own skills deleted before): learning reads tombstones only by its own
        -- evidence keys, content hashes, so a 'user:' one never matched anything and schema 26 has no skill it names.
        DELETE FROM skill_source_tombstones WHERE evidence_key LIKE 'user:%';
        DELETE FROM skill_revision_tombstones WHERE evidence_key LIKE 'user:%';
        -- The deletion's deferred checks run now, before the tables they concern are altered.
        SET CONSTRAINTS ALL IMMEDIATE;
        ALTER TABLE skills DROP CONSTRAINT IF EXISTS skills_origin_check;
        ALTER TABLE skills DROP COLUMN IF EXISTS origin;
        ALTER TABLE skill_revisions DROP CONSTRAINT IF EXISTS skill_revisions_validation_check;
        ALTER TABLE skill_revisions ADD CONSTRAINT skill_revisions_validation_check
            CHECK(validation IN ('evidence_reviewed','execution_tested','transfer_tested'));
        """;

    private const string CatalogSql = """
        SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid='skills'::regclass AND attname='origin' AND NOT attisdropped)
             + (SELECT count(*) FROM pg_attribute WHERE attrelid='run_steering_requests'::regclass AND attname='skill_ids' AND NOT attisdropped)
             + (SELECT count(*) FROM pg_class WHERE relname='message_skill_attachments' AND relnamespace=current_schema()::regnamespace)
             + (SELECT count(*) FROM pg_trigger WHERE tgrelid='run_steering_requests'::regclass AND tgname='run_steering_requests_skills_delivered')
             + (SELECT count(*) FROM pg_proc WHERE proname IN ('harness_attach_message_skills','harness_steering_skills_delivered')
                 AND pronamespace=current_schema()::regnamespace)
        """;

    [PostgreSqlFact]
    public async Task OwnSkillsAndAttachmentsMigrateInPlaceAndTheDownSqlRemovesOnlyThem()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema27-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema27-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(6L, await ScalarAsync<long>(cs, CatalogSql));

        // A learned skill from before, and the version-26 data that an upgrade sees.
        var (agent, conversation, run, message, learned) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skills');
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(@message,@owner,@conversation,@run,0,'user','Go');
            INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key) VALUES(@learned,@owner,@agent,1,'active','s','e');
            INSERT INTO skill_revisions(skill_id,revision,evidence_key,document,body,content_hash,validation,search_vector)
            VALUES(@learned,1,'e','{}'::jsonb,'Learned body',repeat('a',64),'evidence_reviewed',to_tsvector('simple','learned'));
            """, ("agent", agent), ("owner", owner), ("conversation", conversation), ("run", run), ("message", message), ("learned", learned));
        Assert.Equal("learned", await ScalarAsync<string>(cs, "SELECT origin FROM skills WHERE id=@id", ("id", learned)));
        // The owner's own skill: no creation agent, never shadow.
        var own = (await new SkillStore(cs).CreateUserSkillAsync(owner, SkillContractTests.Example, token)).Id;
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, "UPDATE skills SET agent_id=@agent WHERE id=@id", ("agent", agent), ("id", own)));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, "UPDATE skills SET status='shadow' WHERE id=@id", ("id", own)));
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT harness_attach_message_skills(@message, ARRAY[@own,@own]::uuid[])",
            ("message", message), ("own", own)));
        // A delivered steering request's skills join its run's message after the ones it has.
        await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status,skill_ids)
            VALUES(gen_random_uuid(),@owner,@conversation,@run,'steer-1','More','boundary','pending',ARRAY[@learned,@own]::uuid[]);
            UPDATE run_steering_requests SET delivery_status='delivered',delivered_at=clock_timestamp() WHERE request_id='steer-1';
            """, ("owner", owner), ("conversation", conversation), ("run", run), ("learned", learned), ("own", own));
        Assert.Equal($"{own},{learned}", await ScalarAsync<string>(cs,
            "SELECT string_agg(skill_id::text, ',' ORDER BY ordinal) FROM message_skill_attachments WHERE message_id=@id", ("id", message)));

        // An own skill deleted before the down step, and a learned skill's tombstone, which the down step keeps.
        var deleted = (await new SkillStore(cs).CreateUserSkillAsync(owner, SkillContractTests.Example, token)).Id;
        await ExecuteAsync(cs, """
            DELETE FROM skills WHERE id=@deleted;
            INSERT INTO skill_source_tombstones(owner_user_id,agent_id,evidence_key) VALUES(@owner,@agent,repeat('b',64));
            """, ("deleted", deleted), ("owner", owner), ("agent", agent));
        const string TombstonesSql = """
            SELECT concat((SELECT count(*) FROM skill_source_tombstones WHERE evidence_key LIKE 'user:%'), ',',
                (SELECT count(*) FROM skill_revision_tombstones WHERE evidence_key LIKE 'user:%'), ',',
                (SELECT count(*) FROM skill_source_tombstones WHERE evidence_key NOT LIKE 'user:%'))
            """;
        Assert.Equal("1,1,1", await ScalarAsync<string>(cs, TombstonesSql));

        // Down: the owner's own skills with their tombstones, attachments and the new objects are gone; the learned
        // skill, its tombstone and the run stay; this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentySixSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, CatalogSql));
        Assert.Equal("0,0,1", await ScalarAsync<string>(cs, TombstonesSql));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM skills WHERE owner_user_id=@id", ("id", owner)));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE run_id=@id", ("id", run)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 26 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(6L, await ScalarAsync<long>(cs, CatalogSql));
        Assert.Equal("learned", await ScalarAsync<string>(cs, "SELECT origin FROM skills WHERE id=@id", ("id", learned)));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
