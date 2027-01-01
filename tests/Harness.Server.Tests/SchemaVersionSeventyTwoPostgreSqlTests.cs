using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// Restores the schema-71 catalog from schema 75: the purposes of providers (75), and schema 72, which only changed how a
// changed source finds what was learned from it.
public static class SkillSourceTriggerSchemaRollback
{
    private const string Reference = "jsonb_build_array(jsonb_build_object('Kind',CASE TG_TABLE_NAME WHEN 'messages' THEN 'message' WHEN 'exec_jobs' THEN 'job' ELSE 'tool' END,'Id',OLD.id))";

    internal const string Sql = ProviderPurposesSchemaRollback.Sql + $"""
        DO $restore71$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 72 THEN RETURN; END IF;
            CREATE OR REPLACE FUNCTION invalidate_skill_learning_source() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF TG_OP='UPDATE' THEN
                    IF TG_TABLE_NAME='messages' THEN
                        IF NEW.content IS NOT DISTINCT FROM OLD.content THEN RETURN NEW; END IF;
                    ELSIF TG_TABLE_NAME='exec_jobs' THEN
                        IF NEW.learning_evidence IS NOT DISTINCT FROM OLD.learning_evidence THEN RETURN NEW; END IF;
                    ELSE
                        IF (NEW.provider_tool_name,NEW.provider_arguments_json,NEW.command,NEW.provider_result_content,NEW.status,NEW.stdout,NEW.stderr,NEW.error)
                           IS NOT DISTINCT FROM (OLD.provider_tool_name,OLD.provider_arguments_json,OLD.command,OLD.provider_result_content,OLD.status,OLD.stdout,OLD.stderr,OLD.error)
                        THEN RETURN NEW; END IF;
                    END IF;
                END IF;
                UPDATE skill_learning_scopes cursor SET unresolved='[]',open_sources='[]'
                WHERE EXISTS(SELECT 1 FROM execution_scopes parent WHERE parent.id=cursor.scope_id)
                  AND scope_id IN (
                    SELECT open_scope.scope_id FROM skill_learning_scopes open_scope WHERE open_scope.open_sources @> {Reference}
                    UNION ALL
                    SELECT packet.scope_id FROM skill_learning_jobs packet WHERE packet.state->'Sources' @> {Reference});
                UPDATE skill_learning_jobs job SET
                  stage=CASE WHEN stage IN ('discovery','distill','review','publish') THEN 'stale' ELSE stage END,
                  state=state || '{"{"}"Candidate":null,"Routines":[],"Unresolved":[],"CandidateEvidence":[],"Reads":[]{"}"}'::jsonb,
                  failure_category='source_changed',updated_at=clock_timestamp()
                WHERE EXISTS(SELECT 1 FROM execution_scopes parent WHERE parent.id=job.scope_id) AND state->'Sources' @> {Reference};
                IF TG_OP='DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END $$;
            GRANT EXECUTE ON FUNCTION invalidate_skill_learning_source() TO PUBLIC;
            DROP TRIGGER skill_learning_tool_changed ON tool_executions;
            CREATE TRIGGER skill_learning_tool_changed AFTER UPDATE OR DELETE ON tool_executions
                FOR EACH ROW EXECUTE FUNCTION invalidate_skill_learning_source();
            DROP TRIGGER tools_invalidate_skills ON tool_executions;
            CREATE TRIGGER tools_invalidate_skills AFTER UPDATE OR DELETE ON tool_executions
                FOR EACH ROW EXECUTE FUNCTION invalidate_corrected_skills();
            UPDATE harness_schema_version SET version=71;
        END $restore71$;

        """;
}

/// <summary>
/// Schema 72: what was learned from a source is looked for only when a completed source changed, and by its index. Before, the
/// start and the end of every tool call read every packet of the owner twice, about 90 ms each time on a large installation.
/// </summary>
public sealed class SchemaVersionSeventyTwoPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeHasTheCatalogOfAFreshInstallation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema72-{Guid.NewGuid():N}", "Learning sources");
        await TestDatabase.InitializeAsync(configuration, token);
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, SkillSourceTriggerSchemaRollback.Sql);
        Assert.Equal(71, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
    }

    [PostgreSqlFact]
    public async Task ARunningCallLooksForNothingAndAChangedSourceReadsOnlyWhatWasLearnedFromIt()
    {
        var token = TestContext.Current.CancellationToken;
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"sources-{Guid.NewGuid():N}", "Learning sources"), token)).Id;
        var other = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"sources-{Guid.NewGuid():N}", "Someone else"), token)).Id;
        try
        {
            var (run, message, call, packet) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var scope = await ConversationAsync(owner, run, message, call);
            var foreignScope = await ConversationAsync(other, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(cs, """
                INSERT INTO skill_learning_jobs (id, scope_id, evidence_epoch, mode, stage, state)
                SELECT gen_random_uuid(), @scope, 0, 'active', 'done',
                    jsonb_build_object('Sources', jsonb_build_array(jsonb_build_object('Kind', 'tool', 'Id', gen_random_uuid())))
                FROM generate_series(1, 500);
                INSERT INTO skill_learning_jobs (id, scope_id, evidence_epoch, mode, stage, state)
                SELECT id, scope, 0, 'active', 'done', jsonb_build_object('Sources', jsonb_build_array(
                    jsonb_build_object('Kind', 'tool', 'Id', @call), jsonb_build_object('Kind', 'message', 'Id', @message)))
                FROM (VALUES (@packet, @scope), (gen_random_uuid(), @foreign_scope)) learned(id, scope);
                """, ("scope", scope), ("foreign_scope", foreignScope), ("call", call), ("message", message), ("packet", packet));

            // The two writes of every tool call.
            Assert.Equal(0L, await PacketsReadByAsync("UPDATE tool_executions SET status='running', started_at=clock_timestamp() WHERE id=@id", call));
            Assert.Equal(0L, await PacketsReadByAsync(
                "UPDATE tool_executions SET status='succeeded', exit_code=0, provider_result_content='Done.', completed_at=clock_timestamp() WHERE id=@id", call));
            Assert.Equal(0L, await LearnedAgainAsync());

            // A completed call or a message that changes: the packets that name it (two do), and only the owner's own changes.
            Assert.InRange(await PacketsReadByAsync("UPDATE tool_executions SET provider_result_content='Withdrawn.' WHERE id=@id", call), 1, 20);
            Assert.Equal(1L, await LearnedAgainAsync());
            Assert.InRange(await PacketsReadByAsync("UPDATE messages SET content='Something else.' WHERE id=@id", message), 1, 20);
            Assert.InRange(await PacketsReadByAsync("DELETE FROM tool_executions WHERE id=@id", call), 1, 20);
            Assert.Equal("source_changed", await ScalarAsync<string>(cs, "SELECT failure_category FROM skill_learning_jobs WHERE id=@packet", ("packet", packet)));
            Assert.Equal(1L, await LearnedAgainAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner, other); }

        Task<long> LearnedAgainAsync() => ScalarAsync<long>(cs, "SELECT count(*) FROM skill_learning_jobs WHERE failure_category='source_changed'");

        // As the serving role in the owner's transaction, where row-level security is in force. Without a sequential scan to fall
        // back on, a condition no index can use reads every packet through some other index.
        async Task<long> PacketsReadByAsync(string sql, Guid id)
        {
            await using var ownerDb = await OwnerDb.BeginAsync(cs, owner, token);
            await using var command = new NpgsqlCommand($"""
                SET LOCAL enable_seqscan=off;
                {sql};
                SELECT COALESCE(seq_tup_read, 0) + COALESCE(idx_tup_fetch, 0) FROM pg_stat_xact_user_tables WHERE relid='skill_learning_jobs'::regclass;
                """, ownerDb.Connection, ownerDb.Transaction);
            command.Parameters.AddWithValue("id", id);
            var read = Assert.IsType<long>(await command.ExecuteScalarAsync(token));
            await ownerDb.CommitAsync(token);
            return read;
        }

        async Task<Guid> ConversationAsync(Guid account, Guid run, Guid message, Guid call)
        {
            var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(cs, """
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Garden');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at) VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (@message, @owner, @conversation, @run, 0, 'user', 'Water the beds.');
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                        provider_turn_id, provider_tool_name, provider_arguments_json, command, status)
                    VALUES (@call, @owner, @agent, @conversation, @run, 1, 1, 'call-1', gen_random_uuid(), 'exec', '{}', 'ls', 'pending');
                """, ("agent", agent), ("owner", account), ("conversation", conversation), ("run", run), ("message", message), ("call", call));
            return await ScalarAsync<Guid>(cs, "SELECT execution_scope_id FROM runs WHERE id=@run", ("run", run));
        }
    }
}
