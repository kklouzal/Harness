using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AttachmentProjectionMigrationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task VersionThreeRecoversOldFrozenAndRetiredSourcesOnlyOnce()
    {
        var baseConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_projection_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(baseConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
            await create.ExecuteNonQueryAsync();
        }
        var cs = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            SearchPath = $"{schema},public"
        }.ConnectionString;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var maintenance = Guid.NewGuid();
        var old = Guid.NewGuid(); var unfinished = Guid.NewGuid(); var current = Guid.NewGuid(); var legacy = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var oldPage = Guid.NewGuid(); var unfinishedPage = Guid.NewGuid(); var currentPage = Guid.NewGuid();
        var oldMemory = Guid.NewGuid(); var legacyMemory = Guid.NewGuid();
        try
        {
            var config = PostgresTestSupport.Configuration(cs, $"projection-v3-{Guid.NewGuid():N}", "Projection Migration");
            var owner = await DatabaseInitializer.InitializeAsync(config);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Migration','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Migration');
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    SELECT id,@owner,@conversation,'user','canonical fact',clock_timestamp()-interval '10 days'
                    FROM unnest(ARRAY[@old,@unfinished,@current,@legacy,@sibling]::uuid[]) id;
                    INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,message_id,ordinal,
                        original_file_name,kind,media_type,byte_length,sha256,content,workspace_relative_path,attached_at)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,id,0,'reference.txt','file','text/plain',1,
                        sha256(decode('ff','hex')),decode('ff','hex'),'inbox/' || id::text || '/reference.txt',clock_timestamp()
                    FROM unnest(ARRAY[@old,@unfinished,@legacy]::uuid[]) id;
                    INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,kind,status,cutoff_at,completed_at)
                    VALUES(@maintenance,@owner,@agent,'dream','succeeded',clock_timestamp(),clock_timestamp());
                    INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,current_stage,
                        stage_one_completed_at,stage_two_completed_at,stage_three_completed_at)
                    SELECT id,@owner,@agent,@conversation,3,clock_timestamp(),clock_timestamp(),clock_timestamp()
                    FROM unnest(ARRAY[@old_page,@current_page]::uuid[]) id;
                    INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id)
                    VALUES(@unfinished_page,@owner,@agent,@conversation);
                    INSERT INTO memory_dream_page_messages(page_id,ordinal,source_message_id)
                    VALUES(@old_page,0,@old),(@old_page,1,@sibling),(@unfinished_page,0,@unfinished),(@current_page,0,@current);
                    INSERT INTO memory_dream_receipts(source_message_id,owner_user_id,agent_id,maintenance_run_id,
                        outcome,content_hash,projection_version,stage,page_id)
                    SELECT source,@owner,@agent,@maintenance,'processed',sha256(convert_to('canonical fact','UTF8')),
                        version,stage,page
                    FROM (VALUES(@old,2,@old_page),(@sibling,2,@old_page),(@current,2,@current_page),(@legacy,2,NULL::uuid)) v(source,version,page)
                    CROSS JOIN generate_series(1,3) stage
                    WHERE page IS NOT NULL OR stage=1;
                    INSERT INTO agent_memories(memory_id,owner_user_id,agent_id,conversation_id,source_message_id,
                        role,content,content_hash,embedding,embedding_provider,embedding_model,embedding_dimensions,index_version,created_at)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,id,role,content,sha256(convert_to(content,'UTF8')),
                        '[1,0,0]'::public.vector,'test','test',3,2,created_at FROM messages WHERE id=@current;
                    DELETE FROM memory_index_jobs WHERE source_message_id IN (@old,@legacy);
                    INSERT INTO memory_index_retirements(source_message_id,owner_user_id,agent_id,memory_id,reason)
                    VALUES(@old,@owner,@agent,@old_memory,'dreamed_and_consolidated'),
                          (@legacy,@owner,@agent,@legacy_memory,'dreamed_and_consolidated');
                    INSERT INTO memory_write_candidates(id,owner_user_id,agent_id,action,content,content_hash,
                        origin,status,evidence_message_ids,dream_page_id,dream_stage)
                    SELECT gen_random_uuid(),@owner,@agent,'remember',status,sha256(convert_to(status,'UTF8')),
                        'dream',status,ARRAY[@old]::uuid[],@old_page,3
                    FROM unnest(ARRAY['pending','curated']) status;
                    DELETE FROM harness_schema_migrations WHERE name='2026-09-05-attachment-projection-v3';
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id); seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("maintenance", maintenance);
                seed.Parameters.AddWithValue("old", old); seed.Parameters.AddWithValue("unfinished", unfinished);
                seed.Parameters.AddWithValue("sibling", sibling);
                seed.Parameters.AddWithValue("current", current); seed.Parameters.AddWithValue("legacy", legacy);
                seed.Parameters.AddWithValue("old_page", oldPage); seed.Parameters.AddWithValue("unfinished_page", unfinishedPage);
                seed.Parameters.AddWithValue("current_page", currentPage); seed.Parameters.AddWithValue("old_memory", oldMemory);
                seed.Parameters.AddWithValue("legacy_memory", legacyMemory);
                await seed.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(config);
            await using var verify = new NpgsqlConnection(cs);
            await verify.OpenAsync();
            Assert.Equal(0L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_pages WHERE id=@id", oldPage));
            Assert.Equal(0L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_pages WHERE id=@id", unfinishedPage));
            Assert.Equal(1L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_pages WHERE id=@id", currentPage));
            Assert.Equal(3L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id AND projection_version=3", current));
            Assert.Equal(3, await Scalar<int>(verify, "SELECT index_version FROM agent_memories WHERE source_message_id=@id", current));
            Assert.Equal(0L, await Scalar<long>(verify, "SELECT count(*) FROM memory_index_retirements WHERE owner_user_id=@id", owner.Id));
            Assert.Equal(oldMemory, await Scalar<Guid>(verify, "SELECT memory_id FROM memory_index_jobs WHERE source_message_id=@id", old));
            Assert.Equal(legacyMemory, await Scalar<Guid>(verify, "SELECT memory_id FROM memory_index_jobs WHERE source_message_id=@id", legacy));
            Assert.Equal(1L, await Scalar<long>(verify, "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@id AND status='curated'", owner.Id));
            Assert.Equal(0L, await Scalar<long>(verify, "SELECT count(*) FROM memory_write_candidates WHERE owner_user_id=@id AND status='pending'", owner.Id));
            Assert.Equal(5L, await Scalar<long>(verify, "SELECT count(*) FROM messages WHERE owner_user_id=@id", owner.Id));
            var run = new MemoryMaintenanceStore.MaintenanceRun(maintenance, owner.Id, agent, conversation,
                true, MemoryMaintenanceStore.MaintenanceKind.Dream, DateTime.UtcNow, null, 0, 0, 0, 0, Guid.NewGuid());
            var available = await new MemoryMaintenanceStore(cs).LoadDreamMessageBatchAsync(run, 10);
            Assert.Equal(new[] { old, unfinished, legacy, sibling }.Order(), available.Messages.Select(message => message.Id).Order());

            // A fresh v3 page may not have a receipt yet. Restart must not delete it.
            await using (var fresh = new NpgsqlCommand("""
                INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id)
                VALUES(@page,@owner,@agent,@conversation);
                INSERT INTO memory_dream_page_messages(page_id,ordinal,source_message_id) VALUES(@page,0,@message);
                """, verify))
            {
                fresh.Parameters.AddWithValue("page", unfinishedPage); fresh.Parameters.AddWithValue("owner", owner.Id);
                fresh.Parameters.AddWithValue("agent", agent); fresh.Parameters.AddWithValue("conversation", conversation);
                fresh.Parameters.AddWithValue("message", unfinished);
                await fresh.ExecuteNonQueryAsync();
            }
            await DatabaseInitializer.InitializeAsync(config);
            Assert.Equal(1L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_pages WHERE id=@id", unfinishedPage));
            Assert.Equal(3L, await Scalar<long>(verify, "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id AND projection_version=3", current));
        }
        finally
        {
            // Only this generated search-path pool/schema belongs to this test.
            using (var pool = new NpgsqlConnection(cs)) NpgsqlConnection.ClearPool(pool);
            await using var connection = new NpgsqlConnection(baseConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE;", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<T> Scalar<T>(NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
