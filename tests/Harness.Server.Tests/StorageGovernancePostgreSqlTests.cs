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

    // Terminal maintenance runs older than 30 days are pruned, except what other rows or readers need:
    // runs referenced by Dream receipts or write candidates, the newest terminal and newest succeeded
    // run of each (agent, kind, conversation), active runs and anything recent.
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
            Assert.True(await store.RemoveTerminalMaintenanceRunsAsync() >= 4);
            await using var remaining = new NpgsqlCommand(
                "SELECT array_agg(id) FROM memory_maintenance_runs WHERE owner_user_id=@owner", connection);
            remaining.Parameters.AddWithValue("owner", owner.Id);
            var kept = ((Guid[])(await remaining.ExecuteScalarAsync())!).ToHashSet();
            Assert.Equal("cdefhjl".Select(name => runs[name]).ToHashSet(), kept);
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
