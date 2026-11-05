using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

[Collection(InstanceScope.Name)]
public sealed class ProviderDeletionTests
{
    [PostgreSqlFact]
    public Task DeleteBlocksStartedSkillSnapshotAfterDefaultSwitchAndAllowsSettledRemoval() => WithFixture(async fixture =>
    {
        var conversation = await fixture.CreateConversation();
        var jobId = Guid.NewGuid();
        var callId = Guid.NewGuid();
        var state = JsonSerializer.Serialize(new SkillLearningState([], [], 0, null, [], []));
        await fixture.Execute("""
            -- This is the durable dispatch receipt, not proof of model output.
            INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state)
            SELECT @job,scope.id,scope.evidence_epoch,'shadow','discovery',@state::jsonb
            FROM execution_scopes scope WHERE scope.owner_user_id=@owner AND scope.conversation_id=@conversation;
            INSERT INTO skill_learning_calls(id,job_id,stage,provider_id,status)
            VALUES(@call,@job,'discovery',@old,'started');
            UPDATE provider_defaults SET default_skill_learning_provider_id=@default WHERE owner_user_id IS NULL;
            """, ("conversation", conversation.Id), ("job", jobId), ("call", callId), ("state", state));
        var preview = await fixture.Preview();
        Assert.Empty(preview.DefaultRoles);
        Assert.True(preview.ActiveWork);
        Assert.NotNull(preview.Blocker);
        await AssertStatus(HttpStatusCode.Conflict, fixture.Delete());
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        await fixture.Execute("""
            UPDATE skill_learning_calls SET status='completed',completed_at=clock_timestamp(),
                prompt_tokens=10,completion_tokens=2,total_tokens=12 WHERE id=@call;
            UPDATE skill_learning_jobs SET stage='done',updated_at=clock_timestamp() WHERE id=@job;
            """, ("call", callId), ("job", jobId));
        Assert.False((await fixture.Preview()).ActiveWork);
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        Assert.Equal(fixture.OldProvider, await fixture.Scalar<Guid>(
            "SELECT provider_id FROM skill_learning_calls WHERE job_id IN (SELECT id FROM skill_learning_jobs WHERE scope_id IN (SELECT id FROM execution_scopes WHERE owner_user_id=@owner))"));
    });

    [PostgreSqlFact]
    public Task DeleteClearsAProjectPinnedToTheProviderAndItsModel() => WithFixture(async fixture =>
    {
        var project = Guid.NewGuid();
        await fixture.Execute("""
            INSERT INTO projects(id, owner_user_id, name, default_branch, state, main_commit,
                default_provider_id, default_model, revision)
            VALUES (@project, @owner, 'Pinned project', 'main', 'ready', repeat('a', 40), @old, 'retired-model', 3)
            """, ("project", project));
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        Assert.Equal(1L, await fixture.Scalar<long>($"""
            SELECT count(*) FROM projects WHERE id='{project}' AND default_provider_id IS NULL
                AND default_model IS NULL AND revision=4
            """));
    });

    [PostgreSqlFact]
    public Task DefaultSelectionWithoutADefaultsRowIsSavedOrRefusedNeverSilentlyDropped() => WithFixture(async fixture =>
    {
        // An instance with no shared Chat service still has its row, so a role selection is saved rather than dropped.
        await fixture.Execute("UPDATE provider_defaults SET default_chat_provider_id=NULL, default_compaction_provider_id=NULL WHERE owner_user_id IS NULL");
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/providers/default-compaction/{fixture.DefaultProvider}", null));
        Assert.Equal(fixture.DefaultProvider, await fixture.Scalar<Guid>(
            "SELECT default_compaction_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));

        // An account has no private row until it states a preference, which is then saved and can name a shared service too.
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM provider_defaults WHERE owner_user_id=@owner"));
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/providers/default-chat/{fixture.OldProvider}", null));
        Assert.Equal(fixture.OldProvider, await fixture.Scalar<Guid>(
            "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner"));
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/providers/default-chat/{fixture.DefaultProvider}", null));
        Assert.Equal(fixture.DefaultProvider, await fixture.Scalar<Guid>(
            "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner"));
        Assert.Equal(1L, await fixture.Scalar<long>(
            "SELECT count(*) FROM provider_defaults WHERE owner_user_id IS NULL AND default_chat_provider_id IS NULL"));
        await AssertStatus(HttpStatusCode.NoContent, fixture.Client.DeleteAsync("/api/providers/default-chat"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM provider_defaults WHERE owner_user_id=@owner"));

        // The instance's Chat default takes a shared service and refuses a native one instead of ignoring it.
        await AssertStatus(HttpStatusCode.NotFound,
            fixture.Client.PutAsync($"/api/admin/providers/default-chat/{fixture.OldProvider}", null));
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/admin/providers/default-chat/{fixture.DefaultProvider}", null));
        Assert.Equal(fixture.DefaultProvider, await fixture.Scalar<Guid>(
            "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
    });

    [PostgreSqlFact]
    public Task Delete_MigratesConversationsAndInvalidatesDependentEditors() => WithFixture(async fixture =>
    {
        var ordinary = await fixture.CreateConversation();
        var scheduled = await fixture.CreateConversation();
        var channel = await fixture.CreateConversation();
        await fixture.Execute("""
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt,
                interval_seconds, max_run_duration_seconds, schedule_offset_seconds, next_run_at, revision)
            VALUES (gen_random_uuid(), @owner, @scheduled_agent, @scheduled, 'Scheduled work',
                3600, 600, 0, clock_timestamp() + interval '1 day', 7);
            INSERT INTO channel_accounts (id, state_namespace, name, type, authentication_state)
            VALUES (@account, @owner, 'Account', 'test', 'not_required');
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id,
                display_name, conversation_kind, native_conversation_id, revision)
            VALUES (gen_random_uuid(), @owner, @account, @channel_agent, @channel,
                'Binding', 'direct', 'native-conversation', 11);
            """, ("scheduled_agent", scheduled.AgentId), ("scheduled", scheduled.Id),
            ("account", Guid.NewGuid()), ("channel_agent", channel.AgentId), ("channel", channel.Id));

        var preview = await fixture.Preview();
        Assert.Equal(fixture.OldProvider, preview.ProviderId);
        Assert.Equal("Retired", preview.ProviderName);
        Assert.Equal(3, preview.ConversationCount);
        Assert.Empty(preview.DefaultRoles);
        Assert.False(preview.ActiveWork);
        Assert.Null(preview.Blocker);
        Assert.Equal(fixture.DefaultProvider, preview.ReplacementProviderId);
        Assert.Equal("test-model", preview.ReplacementModel);

        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
        Assert.Equal(3L, await fixture.Scalar<long>("""
            SELECT count(*) FROM conversations WHERE owner_user_id=@owner
                AND provider_id=@default AND selected_model='test-model' AND reasoning_effort IS NULL
                AND NOT EXISTS(SELECT 1 FROM execution_scopes scope WHERE scope.conversation_id=conversations.id
                    AND (scope.provider_continuation_id IS NOT NULL OR scope.provider_continuation_fingerprint IS NOT NULL))
            """));
        Assert.Equal(8L, await fixture.Scalar<long>("SELECT revision FROM cron_jobs WHERE owner_user_id=@owner"));
        Assert.Equal(12L, await fixture.Scalar<long>("SELECT revision FROM channel_bindings WHERE owner_user_id=@owner"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        using var unchanged = await fixture.Client.GetAsync($"/api/conversations/{ordinary.Id}/messages");
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        await AssertStatus(HttpStatusCode.NotFound, fixture.Delete());
    });

    [PostgreSqlFact]
    public Task Delete_PreservesHistoricalSnapshotsAcrossRestart() => WithFixture(async fixture =>
    {
        var conversation = await fixture.CreateConversation();
        var run = Guid.NewGuid();
        var message = Guid.NewGuid();
        await fixture.Execute("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run, @owner, @conversation, 'succeeded');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            VALUES (@message, @owner, @conversation, 'user', 'Old task');
            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count,
                source_rendered_tokens, source_digest, model, completed_at, error,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration)
            SELECT gen_random_uuid(), @owner, @conversation, 'failed', 'ordinary_turn', @message,
                clock_timestamp(), 1, 2, repeat('a', 64), 'historic-compaction-model',
                clock_timestamp(), 'Historic failure', id, name, type, base_url,
                'historic-compaction-model', request_timeout_seconds, configuration
            FROM providers WHERE id=@old;
            INSERT INTO conversation_goal_ledger_updates (id, owner_user_id, conversation_id,
                run_id, execution_scope_id, revision, status, isolated, source_message_id, source_message_created_at,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration, prompt_version,
                schema_version, started_at, completed_at, error)
            SELECT gen_random_uuid(), @owner, @conversation, @run,
                (SELECT execution_scope_id FROM runs WHERE id=@run), 1, 'failed', false, @message,
                clock_timestamp(), id, name, type, base_url, 'historic-ledger-model',
                request_timeout_seconds, configuration, 1, 1, clock_timestamp(), clock_timestamp(),
                'Historic failure' FROM providers WHERE id=@old;
            """, ("conversation", conversation.Id), ("run", run), ("message", message));
        var before = await fixture.Scalar<string>(HistoricalSnapshots);

        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
        Assert.Equal(before, await fixture.Scalar<string>(HistoricalSnapshots));
        await DatabaseInitializer.MigrateAsync(fixture.Configuration);
        await DatabaseInitializer.MigrateAsync(fixture.Configuration);
        Assert.Equal(before, await fixture.Scalar<string>(HistoricalSnapshots));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        Assert.Equal(fixture.DefaultProvider, await fixture.Scalar<Guid>(
            "SELECT provider_id FROM conversations WHERE owner_user_id=@owner"));
    });

    [PostgreSqlFact]
    public Task Delete_LegacyHttpSnapshotsUseTheirOwnTransportAfterRestart() => WithFixture(async fixture =>
    {
        // Only a shared kind has an HTTP transport, and a shared provider's removal runs to the end when no work holds it.
        var retired = Guid.NewGuid();
        await fixture.Execute("""
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model,
                request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@retired, NULL, 'Retired HTTP', 'llama.cpp', 'https://retired.invalid/', 'retired-model', 30, true, 10,
                '{"baseUrl":"https://retired.invalid/"}'::jsonb)
            """, ("retired", retired));
        var conversation = await fixture.CreateConversation();
        await fixture.Execute("""
            UPDATE conversations SET provider_id=@retired WHERE id=@conversation;
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded');
            UPDATE runs SET provider_configuration='{}'::jsonb WHERE owner_user_id=@owner;
            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count,
                source_rendered_tokens, source_digest, model, completed_at, error,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration)
            SELECT gen_random_uuid(), @owner, @conversation, 'failed', 'ordinary_turn', gen_random_uuid(),
                clock_timestamp(), 1, 2, repeat('a', 64), 'historic-compaction-model',
                clock_timestamp(), 'Historic failure', id, name, type, base_url,
                'historic-compaction-model', request_timeout_seconds, '{}'::jsonb
            FROM providers WHERE id=@retired
            """, ("conversation", conversation.Id), ("retired", retired));
        const string snapshots = """
            SELECT jsonb_build_object(
                'run', (SELECT to_jsonb(r)-'provider_configuration' FROM runs r WHERE owner_user_id=@owner),
                'compaction', (SELECT to_jsonb(c)-'provider_configuration' FROM conversation_compactions c WHERE owner_user_id=@owner))::text
            """;
        var before = await fixture.Scalar<string>(snapshots);
        await AssertStatus(HttpStatusCode.NoContent, fixture.Client.DeleteAsync($"/api/providers/{retired}"));
        Assert.Equal(fixture.DefaultProvider, await fixture.Scalar<Guid>(
            "SELECT provider_id FROM conversations WHERE owner_user_id=@owner"));
        await DatabaseInitializer.MigrateAsync(fixture.Configuration);
        await DatabaseInitializer.MigrateAsync(fixture.Configuration);
        Assert.Equal(before, await fixture.Scalar<string>(snapshots));
        Assert.Equal("https://retired.invalid/", await fixture.Scalar<string>(
            "SELECT provider_configuration->>'baseUrl' FROM runs WHERE owner_user_id=@owner"));
        Assert.Equal("https://retired.invalid/", await fixture.Scalar<string>(
            "SELECT provider_configuration->>'baseUrl' FROM conversation_compactions WHERE owner_user_id=@owner"));
    });

    [PostgreSqlFact]
    public Task Delete_BusyCronEditorReturnsConflictWithoutWaitingOrPartialMigration() => WithFixture(async fixture =>
    {
        var conversation = await fixture.CreateConversation();
        await fixture.Execute("""
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt,
                interval_seconds, max_run_duration_seconds, schedule_offset_seconds, next_run_at)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'Scheduled work',
                3600, 600, 0, clock_timestamp() + interval '1 day')
            """, ("agent", conversation.AgentId), ("conversation", conversation.Id));
        await using (var editor = new NpgsqlConnection(fixture.ConnectionString))
        {
            await editor.OpenAsync();
            await using var transaction = await editor.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(
                "SELECT id FROM cron_jobs WHERE owner_user_id=@owner FOR UPDATE", editor, transaction);
            command.Parameters.AddWithValue("owner", fixture.Owner);
            await command.ExecuteScalarAsync();
            await AssertStatus(HttpStatusCode.Conflict, fixture.Delete().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(fixture.OldProvider, await fixture.Scalar<Guid>(
                "SELECT provider_id FROM conversations WHERE owner_user_id=@owner"));
            await transaction.RollbackAsync();
        }
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
    });

    [PostgreSqlFact]
    public Task Delete_RevalidatesPreviewAndRollsBackForQueuedOrRunningWork() => WithFixture(async fixture =>
    {
        var conversation = await fixture.CreateConversation();
        Assert.Null((await fixture.Preview()).Blocker);
        var run = Guid.NewGuid();
        await fixture.Execute("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run, @owner, @conversation, 'queued')
            """, ("run", run), ("conversation", conversation.Id));
        foreach (var status in new[] { "queued", "running" })
        {
            await fixture.Execute("UPDATE runs SET status=@status WHERE id=@run", ("run", run), ("status", status));
            Assert.True((await fixture.Preview()).ActiveWork);
            await AssertStatus(HttpStatusCode.Conflict, fixture.Delete());
            Assert.Equal(fixture.OldProvider, await fixture.Scalar<Guid>(
                "SELECT provider_id FROM conversations WHERE owner_user_id=@owner"));
            Assert.Equal("high", await fixture.Scalar<string>(
                "SELECT reasoning_effort FROM conversations WHERE owner_user_id=@owner"));
        }
        await fixture.Execute("UPDATE runs SET status='cancelled' WHERE id=@run", ("run", run));
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
    });

    [PostgreSqlFact]
    public Task Delete_BlocksPendingObserversCompactionsAndBackgroundExecution() => WithFixture(async fixture =>
    {
        var conversation = await fixture.CreateConversation();
        var run = Guid.NewGuid();
        var message = Guid.NewGuid();
        await fixture.Execute("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run, @owner, @conversation, 'succeeded');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            VALUES (@message, @owner, @conversation, 'user', 'Task');
            INSERT INTO conversation_goal_ledger_updates (id, owner_user_id, conversation_id,
                run_id, execution_scope_id, revision, status, isolated, source_message_id, source_message_created_at,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration, prompt_version,
                schema_version, started_at)
            SELECT gen_random_uuid(), @owner, @conversation, @run,
                (SELECT execution_scope_id FROM runs WHERE id=@run), 1, 'pending', false, @message,
                clock_timestamp(), id, name, type, base_url, model, request_timeout_seconds,
                configuration, 1, 1, clock_timestamp() FROM providers WHERE id=@old;
            """, ("run", run), ("conversation", conversation.Id), ("message", message));
        await AssertBlocked();
        await fixture.Execute("""
            UPDATE conversation_goal_ledger_updates
            SET status='failed', error='Finished', completed_at=clock_timestamp() WHERE owner_user_id=@owner;
            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at, source_unit_count,
                source_rendered_tokens, source_digest, model,
                provider_id, provider_name, provider_type, provider_base_url, provider_model,
                provider_request_timeout_seconds, provider_configuration)
            SELECT gen_random_uuid(), @owner, @conversation, 'pending', 'ordinary_turn', @message,
                clock_timestamp(), 1, 2, repeat('a', 64), model,
                id, name, type, base_url, model, request_timeout_seconds, configuration
            FROM providers WHERE id=@old;
            """, ("conversation", conversation.Id), ("message", message));
        await AssertBlocked();
        var tool = Guid.NewGuid();
        await fixture.Execute("""
            UPDATE conversation_compactions SET status='failed', error='Finished', completed_at=clock_timestamp()
            WHERE owner_user_id=@owner;
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, command, status)
            VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'background', 'true', 'pending');
            INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, status)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, @run, @tool, 'true', 'queued');
            """, ("tool", tool), ("agent", conversation.AgentId), ("conversation", conversation.Id), ("run", run));
        await AssertBlocked();
        await fixture.Execute("""
            UPDATE exec_jobs SET status='cancelled', completed_at=clock_timestamp() WHERE owner_user_id=@owner
            """);
        // A terminal receipt is not proof that a dispatched process has stopped.
        await fixture.Execute("UPDATE exec_jobs SET started_at=clock_timestamp() WHERE owner_user_id=@owner");
        await AssertBlocked();
        await fixture.Execute("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE owner_user_id=@owner");
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());

        async Task AssertBlocked()
        {
            var preview = await fixture.Preview();
            Assert.True(preview.ActiveWork);
            Assert.NotNull(preview.Blocker);
            await AssertStatus(HttpStatusCode.Conflict, fixture.Delete());
        }
    });

    [PostgreSqlFact]
    public Task Delete_BlocksDefaultRolesAndInvalidReplacementButAllowsUnreferencedCleanup() => WithFixture(async fixture =>
    {
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/providers/default-chat/{fixture.OldProvider}", null));
        Assert.NotEmpty((await fixture.Preview()).DefaultRoles);
        await AssertStatus(HttpStatusCode.Conflict, fixture.Delete());
        await AssertStatus(HttpStatusCode.NoContent,
            fixture.Client.PutAsync($"/api/providers/default-chat/{fixture.DefaultProvider}", null));
        var conversation = await fixture.CreateConversation();
        await fixture.Execute("UPDATE providers SET enabled=false WHERE id=@default");
        Assert.NotNull((await fixture.Preview()).Blocker);
        await AssertStatus(HttpStatusCode.Conflict, fixture.Delete());
        await fixture.Execute("DELETE FROM conversations WHERE id=@conversation", ("conversation", conversation.Id));
        Assert.Null((await fixture.Preview()).Blocker);
        await AssertStatus(HttpStatusCode.NoContent, fixture.Delete());
    });

    [PostgreSqlFact]
    public Task Delete_RequiresReconfirmationWhenConversationCountOrReplacementChanges() => WithFixture(async fixture =>
    {
        await fixture.CreateConversation();
        var firstPreview = await fixture.Preview();
        await fixture.CreateConversation();
        await AssertStatus(HttpStatusCode.Conflict, DeleteConfirmed(firstPreview));
        var secondPreview = await fixture.Preview();
        Assert.Equal(2, secondPreview.ConversationCount);
        await fixture.Execute("UPDATE providers SET model='replacement-model-v2' WHERE id=@default");
        await AssertStatus(HttpStatusCode.Conflict, DeleteConfirmed(secondPreview));
        var thirdPreview = await fixture.Preview();
        Assert.Equal("replacement-model-v2", thirdPreview.ReplacementModel);
        await AssertStatus(HttpStatusCode.Conflict,
            DeleteConfirmed(thirdPreview with { ReplacementProviderId = Guid.NewGuid() }));
        Assert.Equal(2L, await fixture.Scalar<long>(
            "SELECT count(*) FROM conversations WHERE owner_user_id=@owner AND provider_id=@old"));
        await AssertStatus(HttpStatusCode.NoContent, DeleteConfirmed(thirdPreview));
        Assert.Equal(2L, await fixture.Scalar<long>("""
            SELECT count(*) FROM conversations WHERE owner_user_id=@owner
                AND provider_id=@default AND selected_model='replacement-model-v2'
            """));

        Task<HttpResponseMessage> DeleteConfirmed(PreviewResponse preview) => fixture.Client.DeleteAsync(
            $"/api/providers/{fixture.OldProvider}?expectedConversationCount={preview.ConversationCount}"
            + $"&expectedReplacementProviderId={preview.ReplacementProviderId}"
            + $"&expectedReplacementModel={Uri.EscapeDataString(preview.ReplacementModel!)}");
    });

    [PostgreSqlFact]
    public Task PreviewAndDelete_DoNotExposeOtherOwners() => WithFixture(async fixture =>
    {
        var otherConfiguration = PostgresTestSupport.Configuration(
            fixture.ConnectionString, $"provider-deletion-other-{Guid.NewGuid():N}", "Other");
        var other = await TestDatabase.InitializeAsync(otherConfiguration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString, other);
            using var client = factory.CreateClient();
            await AssertStatus(HttpStatusCode.NotFound,
                client.GetAsync($"/api/providers/{fixture.OldProvider}/deletion-preview"));
            await AssertStatus(HttpStatusCode.NotFound, client.DeleteAsync($"/api/providers/{fixture.OldProvider}"));
            await AssertStatus(HttpStatusCode.NotFound,
                fixture.Client.GetAsync($"/api/providers/{Guid.NewGuid()}/deletion-preview"));
            Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM providers WHERE id=@old"));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, other.Id);
        }
    });

    private const string HistoricalSnapshots = """
        SELECT jsonb_build_object(
            'runs', (SELECT jsonb_agg(to_jsonb(r) ORDER BY id) FROM runs r WHERE owner_user_id=@owner),
            'compactions', (SELECT jsonb_agg(to_jsonb(c) ORDER BY id) FROM conversation_compactions c WHERE owner_user_id=@owner),
            'ledgers', (SELECT jsonb_agg(to_jsonb(l) ORDER BY id) FROM conversation_goal_ledger_updates l WHERE owner_user_id=@owner))::text
        """;

    private static async Task WithFixture(Func<Fixture, Task> scenario)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"provider-deletion-{Guid.NewGuid():N}", "Deletion tests");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var getDefault = new NpgsqlCommand(
                "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id IS NULL", connection);
            getDefault.Parameters.AddWithValue("owner", owner.Id);
            var fixture = new Fixture(client, connection, configuration, owner.Id,
                (Guid)(await getDefault.ExecuteScalarAsync())!, Guid.NewGuid());
            await fixture.Execute("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order)
                VALUES (@old, @owner, 'Retired', 'codex', NULL, 'retired-model', 30, true, 10)
                """);
            await scenario(fixture);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task AssertStatus(HttpStatusCode expected, Task<HttpResponseMessage> responseTask)
    {
        using var response = await responseTask;
        Assert.True(expected == response.StatusCode,
            $"Expected {expected}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private sealed record PreviewResponse(Guid ProviderId, string ProviderName, long ConversationCount,
        string[] DefaultRoles, bool ActiveWork, Guid? ReplacementProviderId,
        string? ReplacementProviderName, string? ReplacementModel, string? Blocker);

    private sealed record Fixture(HttpClient Client, NpgsqlConnection Connection, IConfiguration Configuration,
        Guid Owner, Guid DefaultProvider, Guid OldProvider)
    {
        public string ConnectionString => Configuration.GetConnectionString("Postgres")!;

        public Task<HttpResponseMessage> Delete() => Client.DeleteAsync($"/api/providers/{OldProvider}");

        public async Task<PreviewResponse> Preview() =>
            (await Client.GetFromJsonAsync<PreviewResponse>($"/api/providers/{OldProvider}/deletion-preview"))!;

        public async Task<ConversationResponse> CreateConversation()
        {
            var conversation = await PostgresTestSupport.CreateConversation(Client);
            await Execute("""
                UPDATE conversations SET provider_id=@old, selected_model='historic-selected-model',
                    reasoning_effort='high' WHERE id=@conversation;
                UPDATE execution_scopes SET provider_continuation_id='old-native-thread',
                    provider_continuation_fingerprint=repeat('a', 64) WHERE conversation_id=@conversation
                """, ("conversation", conversation.Id));
            return conversation;
        }

        public async Task Execute(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql, parameters);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<T> Scalar<T>(string sql)
        {
            await using var command = Command(sql, []);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        private NpgsqlCommand Command(string sql, (string Name, object Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, Connection);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("old", OldProvider);
            command.Parameters.AddWithValue("default", DefaultProvider);
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            return command;
        }
    }
}
