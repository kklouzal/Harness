using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 42 (MemoryNominationSchema.SchemaSql, docs/memory.md "Dreaming" and "Curation"): Dream stage 1 nominates. Every
/// old-design Dream row that is not curated yet (pending, processing or failed) becomes a nomination whose evidence
/// provenance and authority class the migration computes with the same SQL functions the Dream insert and the curator use;
/// processing leases are released; a pair that the new identity makes equal keeps its oldest row; curated rows keep their
/// action. RestoreSchemaFortyOneSql is the release's down-SQL: nominations become remembers again (the old build's additive
/// request), the new columns, checks and functions go, and it stamps version 41. It acts only while the nomination check
/// exists, so it composes with the earlier steps' down-SQL. Run the schema-41 image's migration job afterwards.
/// </summary>
public sealed class SchemaVersionFortyTwoPostgreSqlTests
{
    internal const string RestoreSchemaFortyOneSql = """
        DO $restore41$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid=to_regclass(format('%I.memory_write_candidates', current_schema()))
                    AND conname='memory_write_candidates_nomination_check') THEN
                UPDATE harness_schema_version SET version = 41;
                ALTER TABLE memory_write_candidates
                    DROP CONSTRAINT memory_write_candidates_nomination_check,
                    DROP CONSTRAINT memory_write_candidates_authority_check,
                    DROP CONSTRAINT memory_write_candidates_provenance_check,
                    DROP CONSTRAINT memory_write_candidates_curation_stage_check,
                    DROP CONSTRAINT memory_write_candidates_conflict_paths_check,
                    DROP CONSTRAINT memory_write_candidates_action_check;
                DELETE FROM memory_write_candidates duplicate
                USING memory_write_candidates kept
                WHERE duplicate.action='nominate' AND kept.origin='dream' AND kept.action IN ('remember', 'nominate')
                  AND duplicate.status IN ('pending', 'processing') AND kept.status IN ('pending', 'processing')
                  AND duplicate.owner_user_id=kept.owner_user_id AND duplicate.agent_id=kept.agent_id
                  AND duplicate.content_hash=kept.content_hash AND duplicate.dream_page_id=kept.dream_page_id
                  AND (kept.created_at, kept.id) < (duplicate.created_at, duplicate.id);
                UPDATE memory_write_candidates
                SET action='remember',
                    status=CASE WHEN status='processing' THEN 'pending' ELSE status END,
                    locked_at=NULL, lease_id=NULL
                WHERE action='nominate';
                ALTER TABLE memory_write_candidates
                    DROP COLUMN authority, DROP COLUMN evidence_provenance, DROP COLUMN curation_stage, DROP COLUMN conflict_paths;
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_action_check
                    CHECK (action IN ('remember', 'revise', 'forget'));
                DROP FUNCTION harness_memory_evidence_authority(jsonb);
                DROP FUNCTION harness_memory_evidence_provenance(uuid, uuid[]);
            END IF;
        END $restore41$;
        """;

    [PostgreSqlFact]
    public async Task OldDreamRowsBecomeNominationsWithBackfilledProvenanceAndTheDownSqlRestoresSchemaForty()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema41-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema41-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + RestoreSchemaFortyOneSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + RestoreSchemaFortyOneSql);
        Assert.Equal(41, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));

        var fixture = await MemoryNominationFixture.CreateAsync(cs, owner, token);
        async Task<Guid> OldRowAsync(string action, string status, Guid[] evidence, string content, Guid? page = null, int age = 0)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync(cs, """
                INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,origin,effective_at,
                        evidence_message_ids,status,locked_at,lease_id,dream_page_id,created_at,updated_at)
                    VALUES(@id,@owner,@agent,@action,@content,sha256(convert_to(@content,'UTF8')),'dream',clock_timestamp(),@evidence,@status,
                        CASE WHEN @status='processing' THEN clock_timestamp() END,CASE WHEN @status='processing' THEN gen_random_uuid() END,
                        @page,clock_timestamp()-make_interval(secs=>@age),clock_timestamp())
                """, ("id", id), ("owner", owner), ("agent", fixture.Agent), ("action", action), ("content", content), ("evidence", evidence),
                ("status", status), ("page", (object?)page ?? DBNull.Value), ("age", age));
            return id;
        }
        var web = await OldRowAsync("remember", "pending", [fixture.WebUser], "The owner prefers tabs.");
        var observed = await OldRowAsync("revise", "processing", [fixture.ToolReport], "The build now uses .NET 10.");
        var speaker = await OldRowAsync("remember", "failed", [fixture.GroupDana], "Dana lives in Lisbon.");
        var ownerInGroup = await OldRowAsync("remember", "pending", [fixture.GroupOwner], "The owner moved the repository.");
        var ambiguous = await OldRowAsync("remember", "pending", [fixture.GroupSam], "Sam likes tea.");
        var gone = await OldRowAsync("remember", "pending", [Guid.NewGuid()], "An evidence message was deleted.");
        var curated = await OldRowAsync("remember", "curated", [fixture.WebUser], "Already curated.");
        var page = await fixture.DreamPageAsync(token);
        var older = await OldRowAsync("remember", "pending", [fixture.WebUser], "Same content twice.", page, age: 60);
        var newer = await OldRowAsync("revise", "pending", [fixture.WebUser], "Same content twice.", page);

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Task<string> Row(Guid id) => ScalarAsync<string>(cs, """
            SELECT action || '/' || status || '/' || COALESCE(authority, '-') || '/' || COALESCE(jsonb_array_length(evidence_provenance), -1)
                || '/' || (lease_id IS NULL)
            FROM memory_write_candidates WHERE id=@id
            """, ("id", id));
        Assert.Equal("nominate/pending/direct/1/true", await Row(web));
        Assert.Equal("nominate/pending/observed/1/true", await Row(observed));
        Assert.Equal("nominate/failed/speaker/1/true", await Row(speaker));
        Assert.Equal("nominate/pending/direct/1/true", await Row(ownerInGroup));
        Assert.Equal("nominate/pending/reported/1/true", await Row(ambiguous));
        Assert.Equal("nominate/pending/reported/0/true", await Row(gone));
        Assert.Equal("remember/curated/-/-1/true", await Row(curated));
        Assert.Equal("nominate/pending/direct/1/true", await Row(older));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_write_candidates WHERE id=@id", ("id", newer)));
        // The stored provenance names speakers by label and a salted hash, never the native id.
        var provenance = await ScalarAsync<string>(cs, "SELECT evidence_provenance::text FROM memory_write_candidates WHERE id=@id", ("id", speaker));
        Assert.Contains("\"label\": \"Dana\"", provenance, StringComparison.Ordinal);
        Assert.DoesNotContain(MemoryNominationFixture.DanaNativeId, provenance, StringComparison.Ordinal);
        // An old-design uncurated Dream remember can no longer be written.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => OldRowAsync("remember", "pending", [fixture.WebUser], "Old shape."));

        // Down again: nominations are remembers for the schema-41 build, which refuses this build's database version.
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + RestoreSchemaFortyOneSql);
        await ExecuteAsync(cs, SchemaVersionFortySevenPostgreSqlTests.RestoreSchemaFortySixSql + SchemaVersionFortySixPostgreSqlTests.RestoreSchemaFortyFiveSql + SchemaVersionFortyFivePostgreSqlTests.RestoreSchemaFortyFourSql + SchemaVersionFortyFourPostgreSqlTests.RestoreSchemaFortyThreeSql + SchemaVersionFortyThreePostgreSqlTests.RestoreSchemaFortyTwoSql + RestoreSchemaFortyOneSql);
        Assert.Equal(41, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM memory_write_candidates WHERE action='nominate'"));
        Assert.Equal("remember", await ScalarAsync<string>(cs, "SELECT action FROM memory_write_candidates WHERE id=@id", ("id", web)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 41 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again: the same nominations, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal("nominate/pending/direct/1/true", await Row(web));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
