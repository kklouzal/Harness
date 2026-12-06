using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class StorageGovernancePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AttachedProjectionCannotCrossConversationOrAgentScope()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attachment-scope-{Guid.NewGuid():N}", "Attachment Scope"));
        var firstAgent = Guid.NewGuid();
        var secondAgent = Guid.NewGuid();
        var firstConversation = Guid.NewGuid();
        var secondConversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@first_agent, @owner, 'first', ''),
                       (@second_agent, @owner, 'second', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@first_conversation, @owner, @first_agent, 'first'),
                       (@second_conversation, @owner, @second_agent, 'second');
                INSERT INTO messages (
                    id, owner_user_id, conversation_id, role, content)
                VALUES (@message, @owner, @first_conversation, 'user', 'scoped evidence');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("first_agent", firstAgent);
                seed.Parameters.AddWithValue("second_agent", secondAgent);
                seed.Parameters.AddWithValue("first_conversation", firstConversation);
                seed.Parameters.AddWithValue("second_conversation", secondConversation);
                seed.Parameters.AddWithValue("message", message);
                Assert.Equal(5, await seed.ExecuteNonQueryAsync());
            }

            await using var insert = new NpgsqlCommand("""
                INSERT INTO message_attachments (
                    id, owner_user_id, agent_id, conversation_id, message_id, ordinal,
                    original_file_name, kind, media_type, byte_length, sha256, content,
                    workspace_relative_path, attached_at)
                VALUES (gen_random_uuid(), @owner, @second_agent, @second_conversation,
                    @message, 0, 'cross-scope.txt', 'file', 'text/plain', 1,
                    sha256(convert_to('x', 'UTF8')), convert_to('x', 'UTF8'),
                    'inbox/cross-scope.txt', clock_timestamp());
                """, connection);
            insert.Parameters.AddWithValue("owner", owner.Id);
            insert.Parameters.AddWithValue("second_agent", secondAgent);
            insert.Parameters.AddWithValue("second_conversation", secondConversation);
            insert.Parameters.AddWithValue("message", message);
            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                insert.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, exception.SqlState);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OnlyUnattachedFilesBeyondTheSafetyFloorAreRemoved()
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        // Cleanup is database-wide, so a per-user fixture can consume another
        // concurrently running test's rows. Give this pass its own schema.
        var schema = $"harness_staged_governance_{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
        {
            SearchPath = schema,
            Pooling = false
        }.ConnectionString;
        await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
        await administrativeConnection.OpenAsync();
        var schemaCreated = false;
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var oldStaged = Guid.NewGuid();
        var unmanagedStaged = Guid.NewGuid();
        var recentStaged = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var account = Guid.NewGuid();
        var inbound = Guid.NewGuid();
        var inboundText = Guid.NewGuid();
        var oldTopology = Guid.NewGuid();
        var recentTopology = Guid.NewGuid();
        var failedTopology = Guid.NewGuid();
        var oldMutation = Guid.NewGuid();
        var recentMutation = Guid.NewGuid();
        var failedMutation = Guid.NewGuid();
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"harness-governance-{Guid.NewGuid():N}");
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                await create.ExecuteNonQueryAsync();
            schemaCreated = true;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"staged-governance-{Guid.NewGuid():N}", "Staged Governance"));
            foreach (var (id, name) in new[]
            {
                (oldStaged, "old.txt"), (recentStaged, "recent.txt"), (attached, "attached.txt")
            })
            {
                var directory = Path.Combine(workspaceRoot, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"), "inbox", id.ToString("D"));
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
                        id, state_namespace, name, type, authentication_state)
                    VALUES (@account, @owner, 'archive-test', 'cloak', 'unconfigured');
                    INSERT INTO channel_inbound_events (
                        id, owner_user_id, account_id, event_key, kind, conversation_kind,
                        native_conversation_id, native_user_id, native_message_id,
                        content, native_reply_message_id, native_reply_user_id,
                        native_reply_content, native_reply_user_display_name, reply_label,
                        native_mentions, native_attachments,
                        status, disposition, created_at)
                    VALUES (@inbound, @owner, @account, 'old-denied', 'message', 'group',
                        'room', 'user', 'message', 'duplicate denied payload',
                        'reply-message', 'reply-user', 'duplicate reply payload', 'Reply Nick', 'Reply Nick',
                        '[{"Kind":"user","NativeId":"mentioned-user"}]'::jsonb,
                        '[{"NativeId":"file","FileName":"private.txt","Kind":"file","MediaType":null,"ByteLength":null,"Address":{"ScopeId":null,"ConversationId":"room","ThreadId":null}}]'::jsonb,
                        'ignored', 'not_authorized', @old);
                    INSERT INTO channel_inbound_events (
                        id, owner_user_id, account_id, event_key, kind, conversation_kind, channel_mode,
                        native_conversation_id, native_user_id, native_message_id,
                        content, status, disposition, created_at)
                    VALUES (@inbound_text, @owner, @account, 'old-text', 'message', 'group', 'text',
                        'room', 'user', 'text-message', 'old chatter payload', 'ignored', 'agent_name_not_present', @old);
                    INSERT INTO channel_sidechat_scores (
                        event_id, owner_user_id, turn_revision, source_mutation_revision, model_revision, decision, admits, responded)
                    SELECT id, owner_user_id, turn_revision, source_mutation_revision, @model, 'reference_guard', FALSE, FALSE
                    FROM channel_inbound_events WHERE id=@inbound_text;
                    INSERT INTO channel_chatter_history (event_id, owner_user_id, conversation_id, live_reason)
                    VALUES (@inbound_text, @owner, @conversation, 'none');
                    INSERT INTO channel_topology_events (
                        id, account_id, event_key, kind,
                        native_scope_id, status, occurred_at, created_at, updated_at)
                    VALUES
                      (@old_topology, @account, 'old-topology',
                       'scope_changed', 'server', 'applied', @old, @old, @old),
                      (@recent_topology, @account, 'recent-topology',
                       'scope_changed', 'server', 'applied', @recent, @recent, @recent),
                      (@failed_topology, @account, 'failed-topology',
                       'scope_changed', 'server', 'failed', @old, @old, @old);
                    -- More old applied events than one cleanup batch holds: one pass still removes them all.
                    INSERT INTO channel_topology_events (
                        id, account_id, event_key, kind,
                        native_scope_id, status, occurred_at, created_at, updated_at)
                    SELECT gen_random_uuid(), @account, 'old-topology-' || n,
                           'scope_changed', 'server', 'applied', @old, @old, @old
                    FROM generate_series(1, 250) n;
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
                command.Parameters.AddWithValue("inbound_text", inboundText);
                command.Parameters.AddWithValue("model", VoiceSidechatPolicy.ModelRevision);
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
                connectionString, TestWorkspaces.Create(workspaceRoot).AgentRoots(), TimeProvider.System);
            Assert.Equal(1, await store.RemoveAbandonedStagedFilesAsync());
            Assert.Equal(2, await store.PruneDuplicateChannelPayloadsAsync());
            Assert.Equal(251, await store.RemoveAppliedChannelTopologyEventsAsync());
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
                "SELECT count(*) FROM channel_inbound_events WHERE id=@id AND content IS NULL AND native_reply_content IS NULL AND native_reply_user_display_name IS NULL AND reply_label IS NULL AND native_mentions='[]'::jsonb AND native_attachments='[]'::jsonb AND payload_pruned_at IS NOT NULL",
                inbound));
            Assert.Equal(1L, await ScalarAsync(verify, """
                SELECT count(*) FROM channel_inbound_events
                WHERE id=@id AND channel_mode='text' AND content IS NULL AND payload_pruned_at IS NOT NULL
                    AND voice_others_speaking IS NULL AND voice_speech_milliseconds IS NULL
                """, inboundText));
            Assert.Equal(0L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", inboundText));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT count(*) FROM channel_chatter_history WHERE event_id=@id AND NOT retired AND live_reason='none'", inboundText));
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
            Assert.False(File.Exists(Path.Combine(workspaceRoot, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"),
                "inbox", oldStaged.ToString("D"), "old.txt")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"),
                "inbox", recentStaged.ToString("D"), "recent.txt")));
            Assert.True(File.Exists(Path.Combine(workspaceRoot, WorkspaceSettings.UsersDirectory, owner.Id.ToString("D"), agent.ToString("D"),
                "inbox", attached.ToString("D"), "attached.txt")));
        }
        finally
        {
            try
            {
                if (schemaCreated)
                {
                    await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", administrativeConnection);
                    await drop.ExecuteNonQueryAsync();
                }
            }
            finally
            {
                if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [PostgreSqlFact]
    public async Task RetirementUsesCompletedStageEvenWhenLaterWorkFailedTheDrain()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-{Guid.NewGuid():N}", "Governance"));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var eligible = Guid.NewGuid();
        var eligibleSibling = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var blocked = Guid.NewGuid();
        var blockedSibling = Guid.NewGuid();
        var unreviewed = Guid.NewGuid();
        var dream = Guid.NewGuid();
        var dreamPage = Guid.NewGuid();
        var blockedDreamPage = Guid.NewGuid();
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
                      (@eligible_sibling, @owner, @conversation, 'user',
                       'durable eligible sibling fact', @old),
                      (@recent, @owner, @conversation, 'user', 'durable recent fact', @recent_at),
                      (@blocked, @owner, @conversation, 'user', 'durable blocked fact', @old),
                      (@blocked_sibling, @owner, @conversation, 'user',
                       'durable sibling on the blocked page', @old),
                      (@unreviewed, @owner, @conversation, 'user',
                       'durable fact the model could not review once', @old);
                    INSERT INTO agent_memories (
                        memory_id, owner_user_id, agent_id, conversation_id, source_message_id,
                        role, content, content_hash, embedding, embedding_provider,
                        embedding_model, embedding_dimensions, index_version, created_at)
                    SELECT gen_random_uuid(), @owner, @agent, @conversation, message.id,
                           message.role, message.content, sha256(convert_to(message.content, 'UTF8')),
                           '[1,0,0]'::public.vector, 'test', 'test', 3, @projection_version, message.created_at
                    FROM messages message
                    WHERE message.id IN (
                        @eligible, @eligible_sibling, @recent, @blocked, @blocked_sibling, @unreviewed);
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at,
                        completed_at, created_at, updated_at, target_revision,
                        target_page_count, provider_call_limit, consolidation_complete)
                    VALUES
                      (@dream, @owner, @agent, @conversation, 'dream', 'failed', @dream_at,
                       @dream_at, @dream_at, @dream_at, NULL, 0, 6, FALSE),
                      (@consolidation, @owner, @agent, NULL, 'consolidate', 'succeeded', @consolidated_at,
                       @consolidated_at, @consolidated_at, @consolidated_at,
                       0, 0, 6, TRUE);
                    INSERT INTO memory_dream_pages (
                        id, owner_user_id, agent_id, conversation_id, current_stage,
                        stage_one_completed_at, completed_at, available_at, created_at, updated_at)
                    VALUES
                      (@dream_page, @owner, @agent, @conversation, 1,
                       @dream_at, @dream_at, @dream_at, @dream_at - interval '2 days', @dream_at),
                      (@blocked_dream_page, @owner, @agent, @conversation, 1,
                       @dream_at, @dream_at, @dream_at, @dream_at - interval '2 days', @dream_at);
                    INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
                    VALUES (@dream_page, 0, @eligible),
                           (@dream_page, 1, @eligible_sibling),
                           (@dream_page, 2, @recent),
                           (@dream_page, 3, @unreviewed),
                           (@blocked_dream_page, 0, @blocked),
                           (@blocked_dream_page, 1, @blocked_sibling);
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id,
                        outcome, content_hash, created_at, stage, page_id, projection_version)
                    -- The memory review could not review @unreviewed.
                    SELECT message.id, @owner, @agent, @dream,
                           CASE WHEN message.id=@unreviewed
                                THEN 'unprocessable' ELSE 'processed' END,
                           sha256(convert_to(message.content, 'UTF8')),
                           @dream_at, stage,
                           CASE WHEN message.id IN (@blocked, @blocked_sibling)
                                THEN @blocked_dream_page ELSE @dream_page END, @projection_version
                    FROM messages message
                    CROSS JOIN generate_series(1, 1) stage
                    WHERE message.id IN (
                        @eligible, @eligible_sibling, @recent, @blocked, @blocked_sibling, @unreviewed);
                    INSERT INTO memory_write_candidates (
                        id, owner_user_id, agent_id, action, content, content_hash, origin,
                        effective_at, evidence_message_ids, status, attempts, available_at,
                        created_at, updated_at, dream_maintenance_run_id,
                        dream_page_id, authority, evidence_provenance)
                    VALUES (gen_random_uuid(), @owner, @agent, 'nominate', 'unresolved fact',
                        sha256(convert_to('unresolved fact', 'UTF8')), 'dream', @dream_at,
                        ARRAY[@blocked]::uuid[], 'failed', 5, @dream_at, @dream_at, @dream_at,
                        @dream, @blocked_dream_page, 'direct', '[]'::jsonb);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("eligible", eligible);
                command.Parameters.AddWithValue("eligible_sibling", eligibleSibling);
                command.Parameters.AddWithValue("recent", recent);
                command.Parameters.AddWithValue("blocked", blocked);
                command.Parameters.AddWithValue("blocked_sibling", blockedSibling);
                command.Parameters.AddWithValue("unreviewed", unreviewed);
                command.Parameters.AddWithValue("projection_version", AttachmentIndexProjection.Version);
                command.Parameters.AddWithValue("dream", dream);
                command.Parameters.AddWithValue("dream_page", dreamPage);
                command.Parameters.AddWithValue("blocked_dream_page", blockedDreamPage);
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
                    connectionString, TestWorkspaces.Create(workspace).AgentRoots(), TimeProvider.System);
                await using (var skippedPass = new NpgsqlConnection(connectionString))
                {
                    await skippedPass.OpenAsync();
                    await using var markSkipped = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs SET skipped_count=1
                        WHERE id=@consolidation;
                        """, skippedPass);
                    markSkipped.Parameters.AddWithValue("consolidation", consolidation);
                    Assert.Equal(1, await markSkipped.ExecuteNonQueryAsync());
                }
                Assert.Equal(0, await store.RetireSemanticIndexesAsync());
                await using (var completePass = new NpgsqlConnection(connectionString))
                {
                    await completePass.OpenAsync();
                    await using var clearSkipped = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs SET skipped_count=0
                        WHERE id=@consolidation;
                        INSERT INTO agent_memory_wiki_pages (
                            id, owner_user_id, agent_id, path, title, markdown,
                            created_at, updated_at)
                        VALUES (gen_random_uuid(), @owner, @agent, 'facts/concurrent',
                            'Concurrent', 'Concurrently committed durable fact', @old, @old);
                        """, completePass);
                    clearSkipped.Parameters.AddWithValue("consolidation", consolidation);
                    clearSkipped.Parameters.AddWithValue("owner", owner.Id);
                    clearSkipped.Parameters.AddWithValue("agent", agent);
                    clearSkipped.Parameters.AddWithValue("old", now.AddDays(-121));
                    Assert.Equal(2, await clearSkipped.ExecuteNonQueryAsync());
                }
                // Its timestamp predates the completed run, but its monotonic
                // revision proves it was not part of that frozen Wiki snapshot.
                Assert.Equal(0, await store.RetireSemanticIndexesAsync());
                await using (var newerPass = new NpgsqlConnection(connectionString))
                {
                    await newerPass.OpenAsync();
                    await using var includeNewPage = new NpgsqlCommand("""
                        UPDATE memory_maintenance_runs
                        SET target_revision=(SELECT revision
                            FROM agent_memory_wiki_pages
                            WHERE owner_user_id=@owner AND agent_id=@agent
                              AND path='facts/concurrent')
                        WHERE id=@consolidation;
                        """, newerPass);
                    includeNewPage.Parameters.AddWithValue("consolidation", consolidation);
                    includeNewPage.Parameters.AddWithValue("owner", owner.Id);
                    includeNewPage.Parameters.AddWithValue("agent", agent);
                    Assert.Equal(1, await includeNewPage.ExecuteNonQueryAsync());
                }
                // A message the memory review recorded unprocessable never certifies retirement.
                Assert.Equal(2L, (await store.GetStatusAsync(owner.Id)).EligibleSemanticIndexCount);
                Assert.Equal(2, await store.RetireSemanticIndexesAsync());
                var status = await store.GetStatusAsync(owner.Id);
                Assert.Equal(StorageGovernanceStore.MinimumAgeDays, status.MinimumAgeDays);
                Assert.Equal(2L, status.RetiredSemanticIndexCount);
                Assert.False(status.CanonicalHistoryAutomaticDeletion);

                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync();
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", eligible));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM messages WHERE id=@id", eligible));
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id",
                    eligibleSibling));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id",
                    eligibleSibling));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", recent));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", unreviewed));
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", unreviewed));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", blocked));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id",
                    blockedSibling));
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
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id",
                    eligibleSibling));
                Assert.Equal(0L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_dream_receipts WHERE source_message_id=@id",
                    eligibleSibling));
                Assert.Equal(1L, await ScalarAsync(verify,
                    "SELECT count(*) FROM memory_index_jobs WHERE source_message_id=@id",
                    eligibleSibling));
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

    // Conversation deletion locks the conversation, then cascades: deleting a message locks it and
    // its BEFORE DELETE trigger deletes the message's dream page. The order of the conversation's
    // cascades follows its FK trigger names (OIDs), which differ between databases, so both orders
    // are exercised: the cascade as this database orders it, and messages before pages. Semantic
    // retirement must never wait on a row the deleter holds while holding a page the deleter needs.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SemanticRetirementAndConcurrentConversationDeletionDoNotDeadlock(bool messagesFirst)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-race-{Guid.NewGuid():N}", "Governance race"));
        var agent = Guid.NewGuid();
        var kept = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var dream = Guid.NewGuid();
        var keptPage = Guid.NewGuid();
        var deletedPage = Guid.NewGuid();
        var now = DateTime.UtcNow;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(deadline.Token);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'governed race', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@kept, @owner, @agent, 'kept'), (@deleted, @owner, @agent, 'deleted');
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (@first, @owner, @kept, 'user', 'first durable fact', @old - interval '1 day'),
                           (@second, @owner, @deleted, 'user', 'second durable fact', @old);
                    INSERT INTO agent_memories (
                        memory_id, owner_user_id, agent_id, conversation_id, source_message_id,
                        role, content, content_hash, embedding, embedding_provider,
                        embedding_model, embedding_dimensions, index_version, created_at)
                    SELECT gen_random_uuid(), @owner, @agent, message.conversation_id, message.id,
                           message.role, message.content, sha256(convert_to(message.content, 'UTF8')),
                           '[1,0,0]'::public.vector, 'test', 'test', 3, @projection_version, message.created_at
                    FROM messages message WHERE message.id IN (@first, @second);
                    INSERT INTO memory_maintenance_runs (
                        id, owner_user_id, agent_id, conversation_id, kind, status, cutoff_at,
                        completed_at, created_at, updated_at, target_revision,
                        target_page_count, provider_call_limit, consolidation_complete)
                    VALUES
                      (@dream, @owner, @agent, @kept, 'dream', 'failed', @dream_at,
                       @dream_at, @dream_at, @dream_at, NULL, 0, 6, FALSE),
                      (gen_random_uuid(), @owner, @agent, NULL, 'consolidate', 'succeeded', @consolidated_at,
                       @consolidated_at, @consolidated_at, @consolidated_at, 0, 0, 6, TRUE);
                    INSERT INTO memory_dream_pages (
                        id, owner_user_id, agent_id, conversation_id, current_stage,
                        stage_one_completed_at, completed_at, available_at, created_at, updated_at)
                    SELECT page.id, @owner, @agent, page.conversation_id, 1,
                           @dream_at, @dream_at, @dream_at, @dream_at - interval '2 days', @dream_at
                    FROM (VALUES (@kept_page, @kept), (@deleted_page, @deleted)) page(id, conversation_id);
                    INSERT INTO memory_dream_page_messages (page_id, ordinal, source_message_id)
                    VALUES (@kept_page, 0, @first), (@deleted_page, 0, @second);
                    INSERT INTO memory_dream_receipts (
                        source_message_id, owner_user_id, agent_id, maintenance_run_id,
                        outcome, content_hash, created_at, stage, page_id, projection_version)
                    SELECT message.id, @owner, @agent, @dream, 'processed',
                           sha256(convert_to(message.content, 'UTF8')), @dream_at, stage,
                           CASE WHEN message.id=@first THEN @kept_page ELSE @deleted_page END,
                           @projection_version
                    FROM messages message CROSS JOIN generate_series(1, 1) stage
                    WHERE message.id IN (@first, @second);
                    """, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("kept", kept);
                command.Parameters.AddWithValue("deleted", deleted);
                command.Parameters.AddWithValue("first", first);
                command.Parameters.AddWithValue("second", second);
                command.Parameters.AddWithValue("dream", dream);
                command.Parameters.AddWithValue("kept_page", keptPage);
                command.Parameters.AddWithValue("deleted_page", deletedPage);
                command.Parameters.AddWithValue("projection_version", AttachmentIndexProjection.Version);
                command.Parameters.AddWithValue("old", now.AddDays(-121));
                command.Parameters.AddWithValue("dream_at", now.AddDays(-2));
                command.Parameters.AddWithValue("consolidated_at", now.AddDays(-1));
                await command.ExecuteNonQueryAsync(deadline.Token);
            }

            var workspace = Path.Combine(Path.GetTempPath(), $"harness-governance-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workspace);
            try
            {
                var retireApplication = $"governance-retire-{Guid.NewGuid():N}";
                var deleteApplication = $"governance-delete-{Guid.NewGuid():N}";
                var store = new StorageGovernanceStore(
                    new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = retireApplication }.ConnectionString,
                    TestWorkspaces.Create(workspace).AgentRoots(), TimeProvider.System);
                await using var monitor = new NpgsqlConnection(connectionString);
                await monitor.OpenAsync(deadline.Token);
                async Task WaitForLockWaitAsync(string application, int? blocker)
                {
                    await using var waiting = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name=@application
                            AND wait_event_type='Lock'
                            AND (@blocker::integer IS NULL OR @blocker=ANY(pg_blocking_pids(pid))));
                        """, monitor);
                    waiting.Parameters.AddWithValue("application", application);
                    waiting.Parameters.Add(new NpgsqlParameter("blocker", NpgsqlTypes.NpgsqlDbType.Integer)
                    { Value = (object?)blocker ?? DBNull.Value });
                    while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
                        await Task.Delay(10, deadline.Token);
                }

                // Barrier: hold the first candidate's index job so retirement stops after it has
                // selected (and locked) both dream pages but before it touches the second source.
                await using var barrier = new NpgsqlConnection(connectionString);
                await barrier.OpenAsync(deadline.Token);
                await using var barrierTransaction = await barrier.BeginTransactionAsync(deadline.Token);
                await using (var hold = new NpgsqlCommand(
                    "SELECT 1 FROM memory_index_jobs WHERE source_message_id=@first FOR UPDATE",
                    barrier, barrierTransaction))
                {
                    hold.Parameters.AddWithValue("first", first);
                    Assert.Equal(1, await hold.ExecuteScalarAsync(deadline.Token));
                }
                var retirement = store.RetireSemanticIndexesAsync(deadline.Token);
                await WaitForLockWaitAsync(retireApplication, barrier.ProcessID);

                var deletionSettlement = new ConversationDeletionSettlement(
                    PostgresTestSupport.Configuration(connectionString, deleteApplication, "Deletion"),
                    new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance);
                await using var deleter = new NpgsqlConnection(
                    new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = deleteApplication }.ConnectionString);
                await deleter.OpenAsync(deadline.Token);
                await using var deleteTransaction = await deleter.BeginTransactionAsync(deadline.Token);
                var deletion = Task.Run(async () =>
                {
                    var admission = await deletionSettlement.LockRootAsync(
                        deleter, deleteTransaction, owner.Id, deleted, deadline.Token);
                    Assert.Equal(ConversationDeletionStatus.Confirmed, admission.Status);
                    await using var delete = new NpgsqlCommand((messagesFirst
                        ? "DELETE FROM messages WHERE conversation_id=@conversation AND owner_user_id=@owner;" : "")
                        + "DELETE FROM conversations WHERE id=@conversation AND owner_user_id=@owner",
                        deleter, deleteTransaction);
                    delete.Parameters.AddWithValue("conversation", deleted);
                    delete.Parameters.AddWithValue("owner", owner.Id);
                    return await delete.ExecuteNonQueryAsync(deadline.Token);
                }, deadline.Token);
                await WaitForLockWaitAsync(deleteApplication, null);
                await barrierTransaction.CommitAsync(deadline.Token);

                // Neither side may become a deadlock victim (40P01).
                Assert.Equal(2, await retirement);
                Assert.Equal(messagesFirst ? 2 : 1, await deletion);
                await deleteTransaction.CommitAsync(deadline.Token);

                Assert.Equal(1L, await ScalarAsync(monitor,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", first));
                Assert.Equal(0L, await ScalarAsync(monitor,
                    "SELECT count(*) FROM agent_memories WHERE source_message_id=@id", first));
                Assert.Equal(0L, await ScalarAsync(monitor,
                    "SELECT count(*) FROM messages WHERE conversation_id=@id", deleted));
                Assert.Equal(0L, await ScalarAsync(monitor,
                    "SELECT count(*) FROM memory_index_retirements WHERE source_message_id=@id", second));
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

    // Terminal maintenance runs older than 30 days are pruned, except what other rows or readers need:
    // runs referenced by Dream receipts or write candidates, the newest terminal and newest succeeded
    // run of each (agent, kind, conversation), the newest certifying consolidation, active runs and
    // anything recent.
    [PostgreSqlFact]
    public async Task TerminalMaintenanceRunsArePrunedExceptReferencedNewestAndActiveRuns()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-runs-{Guid.NewGuid():N}", "Governance runs"));
        var agent = Guid.NewGuid(); var dreamed = Guid.NewGuid(); var recent = Guid.NewGuid(); var message = Guid.NewGuid();
        var runs = new Dictionary<char, Guid>();
        foreach (var name in "abcdefhijkl") runs[name] = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            // Every foreign key that references a run is one the retention predicate checks, or Dream attempt
            // records, which cascade with their run: runs are kept 30 days and the self-tuning reads 7, so no
            // attempt it can still read goes with a pruned run.
            await using (var references = new NpgsqlCommand("""
                SELECT string_agg(DISTINCT conrelid::regclass::text, ',' ORDER BY conrelid::regclass::text)
                FROM pg_constraint WHERE contype='f' AND confrelid='memory_maintenance_runs'::regclass;
                """, connection))
                Assert.Equal("memory_dream_attempts,memory_dream_receipts,memory_write_candidates", await references.ExecuteScalarAsync());
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'runs', '');
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@dreamed, @owner, @agent, 'dreamed'), (@recent, @owner, @agent, 'recent');
                INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
                VALUES (@message, @owner, @dreamed, 'user', 'dreamed evidence');
                INSERT INTO memory_maintenance_runs (id, owner_user_id, agent_id, conversation_id, kind, status,
                    cutoff_at, created_at, updated_at, completed_at, target_revision, consolidation_complete)
                SELECT run.id, @owner, @agent, run.conversation, run.kind, run.status, at_time.at, at_time.at, at_time.at,
                       CASE WHEN run.status IN ('succeeded','failed') THEN at_time.at END, run.target, run.complete
                FROM (VALUES
                    (@a, @dreamed, 'dream', 'failed', 70, NULL::bigint, FALSE),
                    (@b, @dreamed, 'dream', 'succeeded', 65, NULL, FALSE),
                    (@c, @dreamed, 'dream', 'succeeded', 60, NULL, FALSE),
                    (@d, @dreamed, 'dream', 'succeeded', 55, NULL, FALSE),
                    (@e, @dreamed, 'dream', 'succeeded', 50, NULL, FALSE),
                    (@f, @dreamed, 'dream', 'failed', 40, NULL, FALSE),
                    (@h, @dreamed, 'dream', 'pending', 80, NULL, FALSE),
                    (@i, NULL, 'consolidate', 'succeeded', 60, 1, TRUE),
                    (@j, NULL, 'consolidate', 'succeeded', 40, 2, FALSE),
                    (@k, NULL, 'consolidate', 'failed', 70, 1, FALSE),
                    (@l, @recent, 'dream', 'failed', 1, NULL, FALSE)
                ) run(id, conversation, kind, status, days, target, complete)
                CROSS JOIN LATERAL (SELECT clock_timestamp() - run.days * interval '1 day' AS at) at_time;
                INSERT INTO memory_dream_receipts (source_message_id, owner_user_id, agent_id, maintenance_run_id,
                    outcome, content_hash, stage)
                VALUES (@message, @owner, @agent, @c, 'processed', sha256(convert_to('dreamed evidence', 'UTF8')), 1);
                INSERT INTO memory_write_candidates (id, owner_user_id, agent_id, action, content, content_hash, origin,
                    evidence_message_ids, dream_maintenance_run_id, status)
                VALUES (gen_random_uuid(), @owner, @agent, 'remember', 'A curated fact.',
                    sha256(convert_to('A curated fact.', 'UTF8')), 'dream', ARRAY[@message], @d, 'curated');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("dreamed", dreamed);
                seed.Parameters.AddWithValue("recent", recent);
                seed.Parameters.AddWithValue("message", message);
                foreach (var (name, id) in runs) seed.Parameters.AddWithValue(name.ToString(), id);
                await seed.ExecuteNonQueryAsync();
            }
            var store = new StorageGovernanceStore(connectionString,
                TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System);
            Assert.True(await store.RemoveTerminalMaintenanceRunsAsync() >= 3);
            await using var remaining = new NpgsqlCommand(
                "SELECT array_agg(id) FROM memory_maintenance_runs WHERE owner_user_id=@owner", connection);
            remaining.Parameters.AddWithValue("owner", owner.Id);
            var kept = ((Guid[])(await remaining.ExecuteScalarAsync())!).ToHashSet();
            Assert.Equal("cdefhijl".Select(name => runs[name]).ToHashSet(), kept);
            // Nothing else is eligible: a second pass removes none of this owner's runs.
            await store.RemoveTerminalMaintenanceRunsAsync();
            Assert.Equal(kept, ((Guid[])(await remaining.ExecuteScalarAsync())!).ToHashSet());
            Assert.Equal(1L, await ScalarAsync(connection,
                "SELECT count(*) FROM memory_dream_receipts WHERE maintenance_run_id=@id", runs['c']));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The storage status is each account's own figures. Two of its facts cover every account (the database size, and
    // the last housekeeping pass with its removed-item count and failed steps): an Administrator sees them, a User does not.
    [PostgreSqlFact]
    public async Task InstanceWideStorageFiguresAreForAdministratorsOnly()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var account = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-role-{Guid.NewGuid():N}", "Governance role"));
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"governance-role-{Guid.NewGuid():N}");
        try
        {
            foreach (var role in new[] { AccountRoles.User, AccountRoles.Administrator })
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, account with { Role = role }, workspaceRoot);
                factory.Services.GetRequiredService<StorageGovernanceStore>().RecordHousekeepingPass(14, ["staged-file"], TimeSpan.FromHours(6));
                using var client = factory.CreateClient();
                using var payload = JsonDocument.Parse(await client.GetStringAsync("/api/storage"));
                var status = payload.RootElement;
                // The account's own counts are there for both roles.
                Assert.Equal(JsonValueKind.Number, status.GetProperty("messageCount").ValueKind);
                Assert.Equal(JsonValueKind.Number, status.GetProperty("wikiPageCount").ValueKind);
                if (role == AccountRoles.Administrator)
                {
                    Assert.True(status.GetProperty("databaseBytes").GetInt64() > 0);
                    var housekeeping = status.GetProperty("housekeeping");
                    Assert.Equal(14, housekeeping.GetProperty("lastRemoved").GetInt64());
                    Assert.Equal("staged-file", Assert.Single(housekeeping.GetProperty("lastFailedSteps").EnumerateArray()).GetString());
                }
                else
                {
                    Assert.Equal(JsonValueKind.Null, status.GetProperty("databaseBytes").ValueKind);
                    Assert.Equal(JsonValueKind.Null, status.GetProperty("housekeeping").ValueKind);
                    Assert.DoesNotContain("staged-file", status.GetRawText(), StringComparison.Ordinal);
                    Assert.DoesNotContain("lastRemoved", status.GetRawText(), StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, account.Id);
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    // Status says when housekeeping last finished in this process, what it removed, which steps failed and
    // when the next pass is due; before the first pass finishes those are unknown, not zero.
    [PostgreSqlFact]
    public async Task StatusReportsTheLastHousekeepingPassOfThisProcess()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"governance-pass-{Guid.NewGuid():N}", "Governance pass"));
        try
        {
            var time = new HousekeepingClock(new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
            var store = new StorageGovernanceStore(connectionString, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), time);
            var before = (await store.GetStatusAsync(owner.Id)).Housekeeping!;
            Assert.Equal(6, before.IntervalHours);
            Assert.Null(before.LastCompletedAt);
            Assert.Null(before.LastRemoved);
            Assert.Null(before.NextRunAt);
            Assert.Empty(before.LastFailedSteps);

            store.RecordHousekeepingPass(14, [], TimeSpan.FromHours(6));
            var clean = (await store.GetStatusAsync(owner.Id)).Housekeeping!;
            Assert.Equal(time.GetUtcNow().UtcDateTime, clean.LastCompletedAt);
            Assert.Equal(14, clean.LastRemoved);
            Assert.Equal(time.GetUtcNow().UtcDateTime.AddHours(6), clean.NextRunAt);
            Assert.Empty(clean.LastFailedSteps);

            time.Now = time.Now.AddHours(6);
            store.RecordHousekeepingPass(0, ["staged-file"], TimeSpan.FromMinutes(5));
            var failed = (await store.GetStatusAsync(owner.Id)).Housekeeping!;
            Assert.Equal(time.GetUtcNow().UtcDateTime, failed.LastCompletedAt);
            Assert.Equal(0, failed.LastRemoved);
            Assert.Equal(["staged-file"], failed.LastFailedSteps);
            Assert.Equal(time.GetUtcNow().UtcDateTime.AddMinutes(5), failed.NextRunAt);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private sealed class HousekeepingClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
