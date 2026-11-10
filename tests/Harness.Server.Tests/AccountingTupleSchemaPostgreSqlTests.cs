using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class AccountingTupleSchemaPostgreSqlTests
{
    private static readonly string[] CanonicalNames = [
        "runs_token_usage_check", "runs_provider_context_usage_check",
        "conversation_goal_ledger_updates_usage_check", "conversation_goal_ledger_updates_provider_snapshot_check",
        "memory_consolidation_page_state_embedding_shape_check", "memory_consolidation_page_state_chunk_shape_check"];

    private static async Task RejectAsync(Fixture fixture, string sql, string constraint)
    {
        var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(sql));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(constraint, failure.ConstraintName);
    }

    private sealed class Fixture(
        string baseConnectionString, string schema, NpgsqlConnection connection,
        IConfiguration configuration, Guid owner, Guid agent, Guid conversation,
        Guid run, Guid message, Guid page, Guid goal) : IAsyncDisposable
    {
        internal IConfiguration Configuration { get; } = configuration;

        internal static async Task<Fixture> CreateAsync()
        {
            var baseString = PostgreSqlFactAttribute.ConnectionString!;
            var schema = "harness_accounting_" + Guid.NewGuid().ToString("N");
            await using (var root = new NpgsqlConnection(baseString))
            {
                await root.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", root);
                await create.ExecuteNonQueryAsync();
            }
            var settings = PostgresTestSupport.Configuration(
                new NpgsqlConnectionStringBuilder(baseString) { SearchPath = $"{schema},public" }.ConnectionString,
                "accounting-" + Guid.NewGuid().ToString("N"), "Accounting fixture");
            var connection = new NpgsqlConnection(settings.GetConnectionString("Postgres"));
            Fixture? fixture = null;
            try
            {
                var owner = await TestDatabase.InitializeAsync(settings);
                await connection.OpenAsync();
                fixture = new(baseString, schema, connection, settings, owner.Id,
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await fixture.ExecuteAsync("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Accounting','Policy');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Accounting');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Actual source query');
                    INSERT INTO conversation_goal_ledger_updates(
                        id,owner_user_id,conversation_id,revision,status,isolated,source_message_id,
                        source_message_created_at,prompt_version,schema_version,started_at)
                    SELECT @goal,@owner,@conversation,1,'pending',false,@message,created_at,1,1,clock_timestamp()
                    FROM messages WHERE id=@message;
                    INSERT INTO agent_memory_wiki_pages(id,owner_user_id,agent_id,path,title,markdown)
                    VALUES(@page,@owner,@agent,'accounting','Accounting','Actual source page');
                    INSERT INTO memory_consolidation_page_state(
                        page_id,owner_user_id,agent_id,indexed_revision,content_hash,normalized_hash,routing_text,search_vector)
                    SELECT @page,@owner,@agent,revision,sha256(convert_to(markdown,'UTF8')),
                        sha256(convert_to(markdown,'UTF8')),'Accounting',to_tsvector('simple','Accounting')
                    FROM agent_memory_wiki_pages WHERE id=@page;
                    """);
                return fixture;
            }
            catch
            {
                if (fixture is not null) await fixture.DisposeAsync();
                else
                {
                    await connection.DisposeAsync();
                    await DropSchemaAsync(baseString, schema);
                }
                throw;
            }
        }

        internal async Task WriteUsageAsync(string table, int mask)
        {
            await using var command = Command(
                $"UPDATE {table} SET prompt_tokens=@prompt,completion_tokens=@completion,total_tokens=@total WHERE id=" + (table == "runs" ? "@run" : "@goal"));
            var type = table == "runs" ? NpgsqlDbType.Bigint : NpgsqlDbType.Integer;
            command.Parameters.Add("prompt", type).Value = (mask & 1) == 0 ? DBNull.Value : table == "runs" ? (object)1L : 1;
            command.Parameters.Add("completion", type).Value = (mask & 2) == 0 ? DBNull.Value : table == "runs" ? (object)2L : 2;
            command.Parameters.Add("total", type).Value = (mask & 4) == 0 ? DBNull.Value : table == "runs" ? (object)3L : 3;
            await command.ExecuteNonQueryAsync();
        }

        internal async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        internal async Task<Dictionary<string, uint>> ReadCanonicalOidsAsync()
        {
            await using var command = Command("SELECT conname,oid FROM pg_constraint WHERE conrelid=ANY(ARRAY['runs'::regclass,'conversation_goal_ledger_updates'::regclass,'memory_consolidation_page_state'::regclass]) AND conname=ANY(@names)");
            command.Parameters.AddWithValue("names", CanonicalNames);
            var result = new Dictionary<string, uint>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(reader.GetString(0), reader.GetFieldValue<uint>(1));
            return result;
        }

        internal async Task<Dictionary<string, uint>> ReadIndexOidsAsync()
        {
            await using var command = Command("""
                SELECT name, to_regclass(name)::oid
                FROM unnest(ARRAY['reasoning_messages_conversation_order_idx',
                    'agent_memories_scope_model_idx','channel_outbox_route_work_idx',
                    'conversation_compactions_owner_success_order_idx',
                    'managed_attachment_retirements_pending_source_idx']) name
                """);
            var result = new Dictionary<string, uint>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(reader.GetString(0), reader.GetFieldValue<uint>(1));
            return result;
        }

        private NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in new[] { ("owner", owner), ("agent", agent), ("conversation", conversation), ("run", run), ("message", message), ("page", page), ("goal", goal) })
                command.Parameters.AddWithValue(name, value);
            return command;
        }

        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            await DropSchemaAsync(baseConnectionString, schema);
        }

        private static async Task DropSchemaAsync(string baseString, string ownedSchema)
        {
            await using var root = new NpgsqlConnection(baseString);
            await root.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{ownedSchema}\" CASCADE", root);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>One of AccountingTupleSchemaPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class AccountingTupleSchemaPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task DirectRunWritesRequireWholeUsageAndContextTuplesWithoutInventingZero()
        {
            await using var fixture = await Fixture.CreateAsync();
            for (var mask = 1; mask < 7; mask++)
            {
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    fixture.WriteUsageAsync("runs", mask));
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.Equal("runs_token_usage_check", failure.ConstraintName);
            }
            await fixture.ExecuteAsync("UPDATE runs SET prompt_tokens=0, completion_tokens=0, total_tokens=0 WHERE id=@run");
            await fixture.ExecuteAsync("UPDATE runs SET prompt_tokens=1, completion_tokens=2, total_tokens=3 WHERE id=@run");
            await RejectAsync(fixture, "UPDATE runs SET total_tokens=4 WHERE id=@run", "runs_token_usage_check");
            await RejectAsync(fixture, "UPDATE runs SET prompt_tokens=-1,completion_tokens=2,total_tokens=1 WHERE id=@run", "runs_token_usage_check");
            await fixture.ExecuteAsync("UPDATE runs SET prompt_tokens=NULL, completion_tokens=NULL, total_tokens=NULL WHERE id=@run");

            await RejectAsync(fixture, "UPDATE runs SET provider_context_tokens=0,provider_context_maximum_tokens=NULL WHERE id=@run", "runs_provider_context_usage_check");
            await RejectAsync(fixture, "UPDATE runs SET provider_context_tokens=NULL,provider_context_maximum_tokens=8192 WHERE id=@run", "runs_provider_context_usage_check");
            await RejectAsync(fixture, "UPDATE runs SET provider_context_tokens=0,provider_context_maximum_tokens=0 WHERE id=@run", "runs_provider_context_usage_check");
            await fixture.ExecuteAsync("UPDATE runs SET provider_context_tokens=0,provider_context_maximum_tokens=8192 WHERE id=@run");
            // Measurement can truthfully exceed the context limit; admission is a
            // separate contract, so the schema must not hide that actual count.
            await fixture.ExecuteAsync("UPDATE runs SET provider_context_tokens=8193,provider_context_maximum_tokens=8192 WHERE id=@run");
            await fixture.ExecuteAsync("UPDATE runs SET provider_context_tokens=NULL,provider_context_maximum_tokens=NULL WHERE id=@run");
            Assert.True(await fixture.ScalarAsync<bool>("SELECT prompt_tokens IS NULL AND completion_tokens IS NULL AND total_tokens IS NULL AND provider_context_tokens IS NULL AND provider_context_maximum_tokens IS NULL FROM runs WHERE id=@run"));
        }

        [PostgreSqlFact]
        public async Task DirectGoalWritesKeepUnknownDistinctFromCompleteKnownUsageAndProviderIdentity()
        {
            await using var fixture = await Fixture.CreateAsync();
            for (var mask = 1; mask < 7; mask++)
            {
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    fixture.WriteUsageAsync("conversation_goal_ledger_updates", mask));
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
                Assert.Equal("conversation_goal_ledger_updates_usage_check", failure.ConstraintName);
            }
            await fixture.ExecuteAsync("UPDATE conversation_goal_ledger_updates SET prompt_tokens=0,completion_tokens=0,total_tokens=0 WHERE id=@goal");
            await fixture.ExecuteAsync("UPDATE conversation_goal_ledger_updates SET prompt_tokens=1,completion_tokens=2,total_tokens=3 WHERE id=@goal");
            await RejectAsync(fixture, "UPDATE conversation_goal_ledger_updates SET total_tokens=4 WHERE id=@goal", "conversation_goal_ledger_updates_usage_check");
            await fixture.ExecuteAsync("UPDATE conversation_goal_ledger_updates SET prompt_tokens=NULL,completion_tokens=NULL,total_tokens=NULL WHERE id=@goal");
            await RejectAsync(fixture, """
                UPDATE conversation_goal_ledger_updates SET provider_id=@run,provider_name='Known',
                    provider_type='codex',provider_model='model',provider_request_timeout_seconds=NULL
                WHERE id=@goal
                """, "conversation_goal_ledger_updates_provider_snapshot_check");
            await fixture.ExecuteAsync("""
                UPDATE conversation_goal_ledger_updates SET provider_id=@run,provider_name='Known',
                    provider_type='codex',provider_model='model',provider_request_timeout_seconds=30
                WHERE id=@goal
                """);
            // Provider IDs in receipts are historical facts, not live-registry FKs;
            // native non-HTTP providers deliberately have no base URL.
            Assert.True(await fixture.ScalarAsync<bool>("SELECT provider_base_url IS NULL AND provider_request_timeout_seconds=30 FROM conversation_goal_ledger_updates WHERE id=@goal"));
            await fixture.ExecuteAsync("""
                UPDATE conversation_goal_ledger_updates SET provider_id=NULL,provider_name=NULL,
                    provider_type=NULL,provider_model=NULL,provider_request_timeout_seconds=NULL
                WHERE id=@goal
                """);
        }

        [PostgreSqlFact]
        public async Task DirectWikiWritesRequireCompleteVectorIdentityAndChunkContinuation()
        {
            await using var fixture = await Fixture.CreateAsync();
            for (var mask = 1; mask < 32; mask++)
            {
                if (mask == 31) continue;
                var assignment = string.Join(",", new[]
                {
                    "embedding=" + ((mask & 1) != 0 ? "'[1,2,3]'::public.vector" : "NULL"),
                    "embedding_provider=" + ((mask & 2) != 0 ? "'provider'" : "NULL"),
                    "embedding_model=" + ((mask & 4) != 0 ? "'model'" : "NULL"),
                    "embedding_dimensions=" + ((mask & 8) != 0 ? "3" : "NULL"),
                    "embedding_revision=" + ((mask & 16) != 0 ? "1" : "NULL")
                });
                await RejectAsync(fixture, "UPDATE memory_consolidation_page_state SET " + assignment + " WHERE page_id=@page",
                    "memory_consolidation_page_state_embedding_shape_check");
            }
            await fixture.ExecuteAsync("""
                UPDATE memory_consolidation_page_state SET embedding='[1,2,3]'::public.vector,
                    embedding_provider='provider',embedding_model='model',embedding_dimensions=3,embedding_revision=1
                WHERE page_id=@page
                """);
            await RejectAsync(fixture, "UPDATE memory_consolidation_page_state SET embedding_dimensions=2 WHERE page_id=@page", "memory_consolidation_page_state_embedding_shape_check");
            await RejectAsync(fixture, "UPDATE memory_consolidation_page_state SET embedding_revision=0 WHERE page_id=@page", "memory_consolidation_page_state_embedding_shape_check");
            for (var mask = 0; mask < 7; mask++)
            {
                var assignment = "chunk_offset=1,chunk_keep_page_id=" + ((mask & 1) != 0 ? "@page" : "NULL")
                    + ",chunk_keep_revision=" + ((mask & 2) != 0 ? "1" : "NULL")
                    + ",chunk_snapshot_revision=" + ((mask & 4) != 0 ? "1" : "NULL");
                await RejectAsync(fixture, "UPDATE memory_consolidation_page_state SET " + assignment + " WHERE page_id=@page",
                    "memory_consolidation_page_state_chunk_shape_check");
            }
            await fixture.ExecuteAsync("UPDATE memory_consolidation_page_state SET chunk_offset=1,chunk_keep_page_id=@page,chunk_keep_revision=1,chunk_snapshot_revision=1 WHERE page_id=@page");
            await RejectAsync(fixture, "UPDATE memory_consolidation_page_state SET chunk_snapshot_revision=0 WHERE page_id=@page", "memory_consolidation_page_state_chunk_shape_check");
            await fixture.ExecuteAsync("""
                UPDATE memory_consolidation_page_state SET embedding=NULL,embedding_provider=NULL,
                    embedding_model=NULL,embedding_dimensions=NULL,embedding_revision=NULL,
                    chunk_offset=0,chunk_keep_page_id=NULL,chunk_keep_revision=NULL,chunk_snapshot_revision=NULL
                WHERE page_id=@page
                """);
        }

        [PostgreSqlFact]
        public async Task MigrationVerifiesCanonicalDefinitionsValidationAndIdempotentConstraintIdentity()
        {
            await using var fixture = await Fixture.CreateAsync();
            await fixture.ExecuteAsync("""
                ALTER TABLE runs DROP CONSTRAINT runs_token_usage_check;
                ALTER TABLE runs ADD CONSTRAINT runs_token_usage_check CHECK(TRUE);
                ALTER TABLE runs DROP CONSTRAINT runs_provider_context_usage_check;
                ALTER TABLE runs ADD CONSTRAINT runs_provider_context_usage_check CHECK(TRUE) NOT VALID;
                ALTER TABLE memory_consolidation_page_state ADD CONSTRAINT owned_operator_check CHECK(indexed_revision>0);
                """);
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            await RejectAsync(fixture, "UPDATE runs SET prompt_tokens=1,completion_tokens=NULL,total_tokens=NULL WHERE id=@run", "runs_token_usage_check");
            await RejectAsync(fixture, "UPDATE runs SET provider_context_tokens=1,provider_context_maximum_tokens=NULL WHERE id=@run", "runs_provider_context_usage_check");
            var first = await fixture.ReadCanonicalOidsAsync();
            Assert.Equal(6, first.Count);
            Assert.True(await fixture.ScalarAsync<bool>("SELECT bool_and(convalidated) FROM pg_constraint WHERE conrelid=ANY(ARRAY['runs'::regclass,'conversation_goal_ledger_updates'::regclass,'memory_consolidation_page_state'::regclass]) AND conname=ANY(@names)", ("names", CanonicalNames)));
            Assert.True(await fixture.ScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='memory_consolidation_page_state'::regclass AND conname='owned_operator_check')"));
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(first.OrderBy(pair => pair.Key), (await fixture.ReadCanonicalOidsAsync()).OrderBy(pair => pair.Key));
        }

        [PostgreSqlFact]
        public async Task IndexInitializationProbeRecordsActualArrayBoundsAndRestartIdentityWithoutClaimingPerformance()
        {
            await using var fixture = await Fixture.CreateAsync();
            var bounds = await fixture.ScalarAsync<string>("""
                SELECT json_build_object(
                    'actualLower',array_lower(index_definition.indkey::smallint[],1),
                    'expectedLower',array_lower(expected.keys,1),
                    'directEqual',index_definition.indkey::smallint[]=expected.keys,
                    'elementsEqual',ARRAY(SELECT unnest(index_definition.indkey))=expected.keys)::text
                FROM pg_index index_definition
                CROSS JOIN LATERAL (SELECT ARRAY[
                    (SELECT attnum FROM pg_attribute WHERE attrelid='reasoning_messages'::regclass AND attname='conversation_id'),
                    (SELECT attnum FROM pg_attribute WHERE attrelid='reasoning_messages'::regclass AND attname='created_at'),
                    (SELECT attnum FROM pg_attribute WHERE attrelid='reasoning_messages'::regclass AND attname='id')
                ]::smallint[] AS keys) expected
                WHERE index_definition.indexrelid='reasoning_messages_conversation_order_idx'::regclass
                """);
            var before = await fixture.ReadIndexOidsAsync();
            _ = await TestDatabase.InitializeAsync(fixture.Configuration);
            var after = await fixture.ReadIndexOidsAsync();
            Assert.Equal(5, before.Count);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            TestContext.Current.TestOutputHelper!.WriteLine("Index startup boundary probe: " + bounds);
            foreach (var name in before.Keys.Order())
                TestContext.Current.TestOutputHelper!.WriteLine(
                    $"{name}: oid before={before[name]}, after={after[name]}, retained={before[name] == after[name]}");
            // This is source-selection evidence, not an assertion that current
            // unchanged-startup churn is the desired contract or a latency benchmark.
        }

        [PostgreSqlTheory]
        [InlineData("runs_token_usage_check", "runs", "UPDATE runs SET prompt_tokens=1,completion_tokens=NULL,total_tokens=NULL WHERE id=@run")]
        [InlineData("runs_provider_context_usage_check", "runs", "UPDATE runs SET provider_context_tokens=1,provider_context_maximum_tokens=NULL WHERE id=@run")]
        [InlineData("conversation_goal_ledger_updates_usage_check", "conversation_goal_ledger_updates", "UPDATE conversation_goal_ledger_updates SET prompt_tokens=1,completion_tokens=NULL,total_tokens=NULL WHERE id=@goal")]
        [InlineData("conversation_goal_ledger_updates_provider_snapshot_check", "conversation_goal_ledger_updates", "UPDATE conversation_goal_ledger_updates SET provider_id=@run,provider_name='Known',provider_type='codex',provider_model='model',provider_request_timeout_seconds=NULL WHERE id=@goal")]
        [InlineData("memory_consolidation_page_state_embedding_shape_check", "memory_consolidation_page_state", "UPDATE memory_consolidation_page_state SET embedding='[1,2,3]'::public.vector,embedding_provider='provider',embedding_model='model',embedding_dimensions=NULL,embedding_revision=1 WHERE page_id=@page")]
        [InlineData("memory_consolidation_page_state_chunk_shape_check", "memory_consolidation_page_state", "UPDATE memory_consolidation_page_state SET chunk_offset=1,chunk_keep_page_id=@page,chunk_keep_revision=NULL,chunk_snapshot_revision=1 WHERE page_id=@page")]
        public async Task MalformedRetainedTupleFailsMigrationAtomicallyWithoutCoercion(string constraint, string table, string mutation)
        {
            await using var fixture = await Fixture.CreateAsync();
            // Test-only emulate the previously porous or an incompatible constraint.
            await fixture.ExecuteAsync($"ALTER TABLE {table} DROP CONSTRAINT {constraint}; ALTER TABLE {table} ADD CONSTRAINT {constraint} CHECK(TRUE)");
            await fixture.ExecuteAsync(mutation);
            var malformed = await fixture.ScalarAsync<string>(
                $"SELECT row_to_json(source)::text FROM {table} source WHERE " + (table == "runs" ? "id=@run" : table == "conversation_goal_ledger_updates" ? "id=@goal" : "page_id=@page"));
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            // PostgreSQL can identify the relation in its safe named diagnostic.
            Assert.Contains(constraint, failure.Message, StringComparison.Ordinal);
            Assert.Equal(malformed, await fixture.ScalarAsync<string>(
                $"SELECT row_to_json(source)::text FROM {table} source WHERE " + (table == "runs" ? "id=@run" : table == "conversation_goal_ledger_updates" ? "id=@goal" : "page_id=@page")));
            Assert.True(await fixture.ScalarAsync<bool>(
                "SELECT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid=@table::regclass AND conname=@constraint AND pg_get_constraintdef(oid)='CHECK (true)')",
                ("table", table), ("constraint", constraint)));
        }
    }
}
