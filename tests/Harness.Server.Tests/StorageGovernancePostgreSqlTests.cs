using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class StorageGovernancePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AttachmentDreamReceiptProjectionMigrationRunsOnlyOnce()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var identityKey = $"receipt-migration-{Guid.NewGuid():N}";
        var configuration = PostgresTestSupport.Configuration(
            connectionString, identityKey, "Receipt Migration");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var dream = Guid.NewGuid();
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'migration', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'migration');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                    VALUES (@message, @owner, @conversation, 'user', 'attached evidence');
                    INSERT INTO message_attachments (
                        id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                        original_file_name, kind, media_type, byte_length, sha256, content,
                        workspace_relative_path, attached_at)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, @message, 0,
                        'evidence.txt', 'file', 'text/plain', 8,
                        sha256(convert_to('evidence', 'UTF8')), convert_to('evidence', 'UTF8'),
                        'inbox/migration/evidence.txt', clock_timestamp());
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, kind, status, cutoff_at,
                        completed_at, created_at, updated_at)
                    VALUES (@dream, @owner, @agent, 'dream', 'succeeded', clock_timestamp(),
                        clock_timestamp(), clock_timestamp(), clock_timestamp());
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id,
                        outcome, content_hash, projection_version)
                    VALUES (@message, @owner, @agent, @dream, 'processed',
                        sha256(convert_to('attached evidence', 'UTF8')), 1);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("message", message);
                command.Parameters.AddWithValue("dream", dream);
                await command.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                Assert.Equal(0L, await ScalarAsync(connection,
                    "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id",
                    message));
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id,
                        outcome, content_hash, projection_version)
                    VALUES (@message, @owner, @agent, @dream, 'processed',
                        sha256(convert_to('current projection', 'UTF8')), 2);
                    """, connection);
                insert.Parameters.AddWithValue("message", message);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", agent);
                insert.Parameters.AddWithValue("dream", dream);
                await insert.ExecuteNonQueryAsync();
            }

            await DatabaseInitializer.InitializeAsync(configuration);
            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();
            Assert.Equal(1L, await ScalarAsync(verify, """
                SELECT count(*) FROM memory_dream_receipts
                WHERE source_message_id=@id AND projection_version=2
                """, message));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OnlyUnattachedFilesBeyondTheSafetyFloorAreRemoved()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"staged-governance-{Guid.NewGuid():N}", "Staged Governance"));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var oldStaged = Guid.NewGuid();
        var unmanagedStaged = Guid.NewGuid();
        var recentStaged = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var account = Guid.NewGuid();
        var inbound = Guid.NewGuid();
        var oldTopology = Guid.NewGuid();
        var recentTopology = Guid.NewGuid();
        var failedTopology = Guid.NewGuid();
        var oldMutation = Guid.NewGuid();
        var recentMutation = Guid.NewGuid();
        var failedMutation = Guid.NewGuid();
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"harness-governance-{Guid.NewGuid():N}");
        try
        {
            foreach (var (id, name) in new[]
            {
                (oldStaged, "old.txt"), (recentStaged, "recent.txt"), (attached, "attached.txt")
            })
            {
                var directory = Path.Combine(workspaceRoot, agent.ToString("D"), "inbox", id.ToString("D"));
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, name), name);
            }
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'governed', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'governed');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                    VALUES (@message, @owner, @conversation, 'user', 'attached');
                    INSERT INTO channel_accounts (
                        id, owner_user_id, name, type, authentication_state)
                    VALUES (@account, @owner, 'archive-test', 'cloak', 'unconfigured');
                    INSERT INTO channel_inbound_events (
                        id, owner_user_id, account_id, event_key, kind, conversation_kind,
                        native_conversation_id, native_user_id, native_message_id,
                        content, native_reply_message_id, native_reply_user_id,
                        native_reply_content, native_mentions, native_attachments,
                        status, disposition, created_at)
                    VALUES (@inbound, @owner, @account, 'old-denied', 'message', 'group',
                        'room', 'user', 'message', 'duplicate denied payload',
                        'reply-message', 'reply-user', 'duplicate reply payload',
                        '[{"Kind":"user","NativeId":"mentioned-user"}]'::jsonb,
                        '[{"NativeId":"file","FileName":"private.txt","Kind":"file","MediaType":null,"ByteLength":null,"Address":{"ScopeId":null,"ConversationId":"room","ThreadId":null}}]'::jsonb,
                        'ignored', 'not_authorized', @old);
                    INSERT INTO channel_topology_events (
                        id, owner_user_id, account_id, event_key, kind,
                        native_scope_id, status, occurred_at, created_at, updated_at)
                    VALUES
                      (@old_topology, @owner, @account, 'old-topology',
                       'scope_changed', 'server', 'applied', @old, @old, @old),
                      (@recent_topology, @owner, @account, 'recent-topology',
                       'scope_changed', 'server', 'applied', @recent, @recent, @recent),
                      (@failed_topology, @owner, @account, 'failed-topology',
                       'scope_changed', 'server', 'failed', @old, @old, @old);
                    INSERT INTO channel_message_mutations (
                        id, owner_user_id, account_id, event_key, kind,
                        native_message_id, native_conversation_id, content,
                        status, disposition, error, created_at, updated_at)
                    VALUES
                      (@old_mutation, @owner, @account, 'old-mutation', 'edit',
                       'old-message', 'room', 'corrected', 'applied',
                       'queued_message_edited', NULL, @old, @old),
                      (@recent_mutation, @owner, @account, 'recent-mutation', 'delete',
                       'recent-message', 'room', NULL, 'ignored',
                       'source_not_found', NULL, @recent, @recent),
                      (@failed_mutation, @owner, @account, 'failed-mutation', 'delete',
                       'failed-message', 'room', NULL, 'failed',
                       'ambiguous_source', 'retained diagnostic', @old, @old);
                    INSERT INTO message_attachments (
                        id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                        original_file_name, kind, media_type, byte_length, sha256, content,
                        workspace_relative_path, created_at, attached_at)
                    VALUES
                      (@old_staged, @owner, @agent, @conversation, NULL, NULL,
                       'old.txt', 'file', 'text/plain', 7, sha256(convert_to('old.txt', 'UTF8')),
                       convert_to('old.txt', 'UTF8'), @old_path, @old, NULL),
                      (@unmanaged_staged, @owner, @agent, @conversation, NULL, NULL,
                       'unmanaged.txt', 'file', 'text/plain', 9,
                       sha256(convert_to('unmanaged', 'UTF8')),
                       convert_to('unmanaged', 'UTF8'), @unmanaged_path, @old, NULL),
                      (@recent_staged, @owner, @agent, @conversation, NULL, NULL,
                       'recent.txt', 'file', 'text/plain', 10, sha256(convert_to('recent.txt', 'UTF8')),
                       convert_to('recent.txt', 'UTF8'), @recent_path, @recent, NULL),
                      (@attached, @owner, @agent, @conversation, @message, 0,
                       'attached.txt', 'file', 'text/plain', 12, sha256(convert_to('attached.txt', 'UTF8')),
                       convert_to('attached.txt', 'UTF8'), @attached_path, @old, @old);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("message", message);
                command.Parameters.AddWithValue("old_staged", oldStaged);
                command.Parameters.AddWithValue("unmanaged_staged", unmanagedStaged);
                command.Parameters.AddWithValue("recent_staged", recentStaged);
                command.Parameters.AddWithValue("attached", attached);
                command.Parameters.AddWithValue("account", account);
                command.Parameters.AddWithValue("inbound", inbound);
                command.Parameters.AddWithValue("old_topology", oldTopology);
                command.Parameters.AddWithValue("recent_topology", recentTopology);
                command.Parameters.AddWithValue("failed_topology", failedTopology);
                command.Parameters.AddWithValue("old_mutation", oldMutation);
                command.Parameters.AddWithValue("recent_mutation", recentMutation);
                command.Parameters.AddWithValue("failed_mutation", failedMutation);
                command.Parameters.AddWithValue("old_path", $"inbox/{oldStaged:D}/old.txt");
                command.Parameters.AddWithValue("unmanaged_path",
                    $"not-inbox/{unmanagedStaged:D}/unmanaged.txt");
                command.Parameters.AddWithValue("recent_path", $"inbox/{recentStaged:D}/recent.txt");
                command.Parameters.AddWithValue("attached_path", $"inbox/{attached:D}/attached.txt");
                command.Parameters.AddWithValue("old", DateTime.UtcNow.AddDays(-121));
                command.Parameters.AddWithValue("recent", DateTime.UtcNow.AddDays(-119));
                await command.ExecuteNonQueryAsync();
            }

            var store = new StorageGovernanceStore(
                connectionString, new WorkspaceSettings(workspaceRoot), TimeProvider.System);
            Assert.Equal(1, await store.RemoveAbandonedStagedFilesAsync());
            Assert.Equal(1, await store.PruneDuplicateChannelPayloadsAsync());
            Assert.Equal(1, await store.RemoveAppliedChannelTopologyEventsAsync());
            Assert.Equal(1, await store.RemoveTerminalChannelMessageMutationsAsync());

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync();
            Assert.Equal(0L, await ScalarAsync(verify,
                "SELECT count(*) FROM message_attachments WHERE id=@id", oldStaged));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM message_attachments WHERE id=@id", recentStaged));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM message_attachments WHERE id=@id", unmanagedStaged));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM message_attachments WHERE id=@id", attached));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_inbound_events WHERE id=@id AND content IS NULL AND native_reply_content IS NULL AND native_mentions='[]'::jsonb AND native_attachments='[]'::jsonb AND payload_pruned_at IS NOT NULL",
                inbound));
            Assert.Equal(0L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_topology_events WHERE id=@id", oldTopology));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_topology_events WHERE id=@id", recentTopology));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_topology_events WHERE id=@id", failedTopology));
            Assert.Equal(0L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_message_mutations WHERE id=@id", oldMutation));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_message_mutations WHERE id=@id", recentMutation));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_message_mutations WHERE id=@id", failedMutation));
            Assert.False(File.Exists(Path.Combine(workspaceRoot, agent.ToString("D"),
                "inbox", oldStaged.ToString("D"), "old.txt")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, agent.ToString("D"),
                "inbox", recentStaged.ToString("D"), "recent.txt")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, agent.ToString("D"),
                "inbox", attached.ToString("D"), "attached.txt")));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task RetirementRequiresAgeDreamHashCurationAndLaterConsolidation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-{Guid.NewGuid():N}", "Governance"));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var eligible = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var blocked = Guid.NewGuid();
        var dream = Guid.NewGuid();
        var consolidation = Guid.NewGuid();
        var now = DateTime.UtcNow;
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'governed', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'governed');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES
                      (@eligible, @owner, @conversation, 'user', 'durable eligible fact', @old),
                      (@recent, @owner, @conversation, 'user', 'durable recent fact', @recent_at),
                      (@blocked, @owner, @conversation, 'user', 'durable blocked fact', @old);
                    INSERT INTO agent_memories (
                        memory_id, owner_user_id, agent_id, conversation_id, source_message_id,
                        role, content, content_hash, embedding, embedding_provider,
                        embedding_model, embedding_dimensions, index_version, created_at)
                    SELECT gen_random_uuid(), @owner, @agent, @conversation, message.id,
                           message.role, message.content, sha256(convert_to(message.content, 'UTF8')),
                           '[1,0,0]'::public.vector, 'test', 'test', 3, 2, message.created_at
                    FROM messages message WHERE message.id IN (@eligible, @recent, @blocked);
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, kind, status, cutoff_at,
                        completed_at, created_at, updated_at)
                    VALUES
                      (@dream, @owner, @agent, 'dream', 'succeeded', @dream_at,
                       @dream_at, @dream_at, @dream_at),
                      (@consolidation, @owner, @agent, 'consolidate', 'succeeded', @consolidated_at,
                       @consolidated_at, @consolidated_at, @consolidated_at);
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id,
                        outcome, content_hash, created_at)
                    SELECT message.id, @owner, @agent, @dream, 'processed',
                           sha256(convert_to(message.content, 'UTF8')), @dream_at
                    FROM messages message WHERE message.id IN (@eligible, @recent, @blocked);
                    INSERT INTO memory_write_candidates (
                        id, owner_user_id, agent_id, action, content, content_hash, origin,
                        effective_at, evidence_message_ids, status, attempts, available_at,
                        created_at, updated_at, dream_maintenance_run_id)
                    VALUES (gen_random_uuid(), @owner, @agent, 'remember', 'unresolved fact',
                        sha256(convert_to('unresolved fact', 'UTF8')), 'dream', @dream_at,
                        ARRAY[@blocked]::uuid[], 'failed', 5, @dream_at, @dream_at, @dream_at, @dream);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("eligible", eligible);
                command.Parameters.AddWithValue("recent", recent);
                command.Parameters.AddWithValue("blocked", blocked);
                command.Parameters.AddWithValue("dream", dream);
                command.Parameters.AddWithValue("consolidation", consolidation);
                command.Parameters.AddWithValue("old", now.AddDays(-121));
                command.Parameters.AddWithValue("recent_at", now.AddDays(-119));
                command.Parameters.AddWithValue("dream_at", now.AddDays(-2));
                command.Parameters.AddWithValue("consolidated_at", now.AddDays(-1));
                await command.ExecuteNonQueryAsync();
            }

            var workspace = Path.Combine(Path.GetTempPath(), $"harness-governance-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workspace);
            try
            {
                var store = new StorageGovernanceStore(
                    connectionString, new WorkspaceSettings(workspace), TimeProvider.System);
                Assert.Equal(1, await store.RetireSemanticIndexesAsync());
                var status = await store.GetStatusAsync(owner.Id);
                Assert.Equal(StorageGovernanceStore.MinimumAgeDays, status.MinimumAgeDays);
                Assert.Equal(1L, status.RetiredSemanticIndexCount);
                Assert.False(status.CanonicalHistoryAutomaticDeletion);

                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync();
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM messages WHERE id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", recent));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", blocked));
                await using (var change = new NpgsqlCommand(
                    "UPDATE messages SET content='durable eligible fact corrected' WHERE id=@id",
                    verify))
                {
                    change.Parameters.AddWithValue("id", eligible);
                    Assert.Equal(1, await change.ExecuteNonQueryAsync());
                }
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", eligible));
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_jobs WHERE source_message_id=@id", eligible));
            }
            finally
            {
                Directory.Delete(workspace, recursive: true);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
