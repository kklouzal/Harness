using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 10 (docs/design/feedback.md sections 4 and 7.6): user feedback and its curation. A schema-9 database migrates in
/// place and ends with the catalog and policies a fresh schema-10 database has. RestoreSchemaNineSql is also the release's
/// down-SQL; it deletes every submission, screenshot, review thread, topic and curation job, the account-deletion redaction
/// trigger's function and the Feedback curation provider default, so take the dump first if they matter.
/// </summary>
public sealed class SchemaVersionTenPostgreSqlTests
{
    // Everything schema 10 added, taken away again.
    internal static readonly string RestoreSchemaNineSql = SchemaVersionElevenPostgreSqlTests.RestoreSchemaTenSql + """
        UPDATE harness_schema_version SET version = 9;
        DROP TABLE IF EXISTS feedback_curation_jobs, feedback_embeddings, feedback_topic_members, feedback_topic_versions,
            feedback_review_messages, feedback_topics, feedback_screenshots, feedback;
        DROP FUNCTION IF EXISTS harness_redact_deleted_feedback();
        ALTER TABLE provider_defaults DROP CONSTRAINT IF EXISTS provider_defaults_feedback_curation_fkey,
            DROP CONSTRAINT IF EXISTS provider_defaults_private_no_feedback_curation,
            DROP COLUMN IF EXISTS default_feedback_curation_provider_id;

        """;

    [PostgreSqlFact]
    public async Task SchemaNineMigratesInPlaceAndMatchesAFreshSchema()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema10-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema10-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        // A submission with every kind of curation row, so the down-SQL is shown to drop them in a valid order.
        await ExecuteAsync(cs, """
            INSERT INTO feedback (id, owner_user_id, category, body) VALUES (@feedback, @owner, 'bug', 'Before the down-migration');
            INSERT INTO feedback_topics (id) VALUES (@topic);
            INSERT INTO feedback_topic_versions (topic_id, version, content, member_ids, origin) VALUES (@topic, 1, '{}', ARRAY[@feedback], 'created');
            INSERT INTO feedback_topic_members (feedback_id, topic_id) VALUES (@feedback, @topic);
            INSERT INTO feedback_review_messages (id, feedback_id, sequence, kind, body) VALUES (gen_random_uuid(), @feedback, 1, 'administrator', 'Hello');
            INSERT INTO feedback_curation_jobs (id, kind, feedback_id) VALUES (gen_random_uuid(), 'reply', @feedback);
            INSERT INTO feedback_curation_jobs (id, kind, topic_id) VALUES (gen_random_uuid(), 'refresh', @topic);
            INSERT INTO feedback_embeddings (feedback_id, fingerprint, dimensions, embedding) VALUES (@feedback, decode(repeat('ab', 32), 'hex'), 3, '[1,0,0]');
            """, ("owner", owner), ("feedback", Guid.NewGuid()), ("topic", Guid.NewGuid()));
        await ExecuteAsync(cs, RestoreSchemaNineSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relname LIKE 'feedback%'"));
        Assert.False(await ScalarAsync<bool>(cs, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'provider_defaults' AND column_name = 'default_feedback_curation_provider_id')"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE pronamespace = current_schema()::regnamespace AND proname = 'harness_redact_deleted_feedback'"));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 9 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);

        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM feedback"));
        Assert.Equal("e", await ScalarAsync<string>(cs,
            "SELECT attstorage::text FROM pg_attribute WHERE attrelid='feedback_screenshots'::regclass AND attname='content'"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='feedback'::regclass"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT p.prosecdef FROM pg_trigger t JOIN pg_proc p ON p.oid = t.tgfoid WHERE t.tgrelid = 'feedback'::regclass AND t.tgname = 'feedback_redact_deleted'"));
        Assert.Equal(8L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relkind = 'r' AND relname LIKE 'feedback%' AND relrowsecurity"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'provider_defaults' AND column_name = 'default_feedback_curation_provider_id')"));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        Assert.Equal(await PoliciesAsync(fresh.ConnectionString), await PoliciesAsync(cs));
    }

    private static async Task<string[]> PoliciesAsync(string cs)
    {
        await using var connection = new Npgsql.NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("""
            SELECT c.relname || ' ' || p.polname || ' ' || p.polcmd::text || ' ' || coalesce(pg_get_expr(p.polqual, p.polrelid), '')
                || ' ' || coalesce(pg_get_expr(p.polwithcheck, p.polrelid), '')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
            WHERE c.relnamespace = current_schema()::regnamespace AND c.relname LIKE 'feedback%' ORDER BY 1
            """, connection);
        var policies = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) policies.Add(reader.GetString(0));
        return [.. policies];
    }
}
