using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 29 (SkillOutcomeStore.SchemaSql, docs/goals-and-skills.md "Outcomes and the post-run pass"): skills.owner_verdict
/// with its time and check; the tables skill_signatures, skill_aliases, skill_uses, skill_usage_reviews, skill_observations,
/// skill_curator_state and skill_curator_events; harness_skill_learning_excluded; and skill_learning_scopes.requested_at with
/// request_note (a skill_save request's durable marker; a note needs its time and is 1 to 2,000 characters). Existing skills have no verdict and
/// nothing is recorded for them. RestoreSchemaTwentyEightSql is the release's down-SQL: it drops all of that, losing only
/// the measured outcomes, aliases and verdicts (a skill a verdict sent back to Learning stays shadow). Run the schema-28
/// image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyNinePostgreSqlTests
{
    internal const string RestoreSchemaTwentyEightSql = """
        UPDATE harness_schema_version SET version = 28;
        DROP FUNCTION IF EXISTS harness_skill_learning_excluded(uuid, uuid);
        DROP TABLE IF EXISTS skill_curator_events, skill_curator_state, skill_observations, skill_usage_reviews, skill_uses,
            skill_aliases, skill_signatures;
        ALTER TABLE skill_learning_scopes DROP CONSTRAINT IF EXISTS skill_learning_scopes_request_check,
            DROP COLUMN IF EXISTS requested_at, DROP COLUMN IF EXISTS request_note;
        ALTER TABLE skills DROP CONSTRAINT IF EXISTS skills_owner_verdict_check,
            DROP COLUMN IF EXISTS owner_verdict, DROP COLUMN IF EXISTS owner_verdict_at;
        """;

    private const string ObjectsSql = """
        SELECT (SELECT count(*) FROM pg_tables WHERE schemaname=current_schema() AND tablename IN ('skill_signatures','skill_aliases',
                'skill_uses','skill_usage_reviews','skill_observations','skill_curator_state','skill_curator_events'))
             + (SELECT count(*) FROM pg_attribute WHERE attrelid='skills'::regclass AND attname IN ('owner_verdict','owner_verdict_at') AND NOT attisdropped)
             + (SELECT count(*) FROM pg_proc WHERE proname='harness_skill_learning_excluded' AND pronamespace=current_schema()::regnamespace)
             + (SELECT count(*) FROM pg_attribute WHERE attrelid='skill_learning_scopes'::regclass AND attname IN ('requested_at','request_note') AND NOT attisdropped)
        """;

    [PostgreSqlFact]
    public async Task SkillOutcomesMigrateInPlaceAndTheDownSqlDropsOnlyThem()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema29-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema29-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(12L, await ScalarAsync<long>(cs, ObjectsSql));

        var (agent, skill) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key,owner_verdict,owner_verdict_at)
                VALUES(@skill,@owner,@agent,1,'shadow','k','e','not_helpful',clock_timestamp());
            INSERT INTO skill_revisions(skill_id,revision,evidence_key,document,body,content_hash,validation,search_vector)
                VALUES(@skill,1,'e','{}','# T',repeat('a',64),'evidence_reviewed',to_tsvector('simple','t'));
            INSERT INTO skill_aliases(skill_id,owner_user_id,term,source) VALUES(@skill,@owner,'heredoc','hindsight');
            """, ("owner", owner), ("agent", agent), ("skill", skill));
        // The checks: a verdict comes with its time and is a known one; an alias is one plain lower-case word.
        foreach (var refused in new[] { "UPDATE skills SET owner_verdict_at=NULL WHERE id=@skill",
            "UPDATE skills SET owner_verdict='maybe' WHERE id=@skill",
            "INSERT INTO skill_aliases(skill_id,owner_user_id,term,source) SELECT @skill,owner_user_id,'Two Words','hindsight' FROM skills WHERE id=@skill" })
            Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, refused, ("skill", skill)))).SqlState);

        Assert.Contains("2000", await ScalarAsync<string>(cs,
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='skill_learning_scopes'::regclass AND conname='skill_learning_scopes_request_check'"),
            StringComparison.Ordinal);

        // Down: everything schema 29 added is gone, the skill stays (still shadow), and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentyEightSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, ObjectsSql));
        Assert.Equal("shadow", await ScalarAsync<string>(cs, "SELECT status FROM skills WHERE id=@skill", ("skill", skill)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 28 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }
        await ExecuteAsync(cs, RestoreSchemaTwentyEightSql);

        // Up again, twice: the existing skill has no verdict and nothing recorded, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT owner_verdict IS NULL FROM skills WHERE id=@skill", ("skill", skill)));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM skill_aliases"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
