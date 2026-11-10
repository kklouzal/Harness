using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelSourceGenerationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task SemanticRevisionIsIndependentOfTurnIdentityAndCannotBeTamperedWith()
    {
        await using var fixture = await SourceFixture.CreateAsync();
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET content='B' WHERE id=@id");
        Assert.Equal(1L, await fixture.RevisionAsync());
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET content='B',turn_revision=turn_revision+1 WHERE id=@id");
        Assert.Equal(1L, await fixture.RevisionAsync());
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET content='C' WHERE id=@id");
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET content='B' WHERE id=@id");
        Assert.Equal(3L, await fixture.RevisionAsync());
        await fixture.ExecuteAsync("UPDATE channel_inbound_events SET native_attachments='[{\"id\":\"file\"}]' WHERE id=@id");
        Assert.Equal(4L, await fixture.RevisionAsync());
        var tampering = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(
            "UPDATE channel_inbound_events SET content='corrupt',source_mutation_revision=0 WHERE id=@id"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, tampering.SqlState);
        Assert.Equal(4L, await fixture.RevisionAsync());
        Assert.Equal("B", await fixture.TextAsync());
        var old = new ChannelSourceGeneration(fixture.Owner, fixture.Account, fixture.Source, 1);
        var current = old with { Revision = 4 };
        Assert.False(await fixture.CheckAsync(old));
        Assert.True(await fixture.CheckAsync(current));
        Assert.False(await fixture.CheckAsync(current with { AccountId = Guid.NewGuid() }));
        Assert.False(await fixture.CheckAsync(current with { AttemptCount = 2, TurnRevision = 1 }));
        Assert.True(await fixture.CheckAsync(current with { AttemptCount = 1, TurnRevision = 1 }));
    }

    [PostgreSqlFact]
    public async Task MigrationReplayPreservesSourceIdentityAndOverflowRejectsWholeMutation()
    {
        await using var fixture = await SourceFixture.CreateAsync(long.MaxValue);
        await fixture.ExecuteAsync(ChannelSourceGeneration.SchemaSql);
        await fixture.ExecuteAsync(ChannelSourceGeneration.SchemaSql);
        Assert.Equal(long.MaxValue, await fixture.RevisionAsync());
        var overflow = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(
            "UPDATE channel_inbound_events SET content='changed',turn_revision=turn_revision+1 WHERE id=@id"));
        Assert.Equal(PostgresErrorCodes.NumericValueOutOfRange, overflow.SqlState);
        Assert.Equal(long.MaxValue, await fixture.RevisionAsync());
        Assert.Equal("A", await fixture.TextAsync());
    }

    [PostgreSqlFact]
    public async Task InvalidRetainedRevisionFailsMigrationWithoutCoercionOrRowMutation()
    {
        await using var fixture = await SourceFixture.CreateAsync();
        await fixture.ExecuteAsync("""
            DROP TRIGGER channel_inbound_source_revision ON channel_inbound_events;
            ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_source_mutation_revision_check;
            UPDATE channel_inbound_events SET source_mutation_revision=-1 WHERE id=@id;
            """);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.MigrateTransactionAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(-1L, await fixture.RevisionAsync());
        Assert.Equal("A", await fixture.TextAsync());
    }

    private sealed class SourceFixture(string rootConnectionString, string connectionString, string schema,
        Guid owner, Guid account, Guid source) : IAsyncDisposable
    {
        internal Guid Owner { get; } = owner;
        internal Guid Account { get; } = account;
        internal Guid Source { get; } = source;

        internal static async Task<SourceFixture> CreateAsync(long revision = 0)
        {
            var root = PostgreSqlFactAttribute.ConnectionString!;
            var schema = "source_generation_" + Guid.NewGuid().ToString("N");
            await using (var connection = new NpgsqlConnection(root))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
                await create.ExecuteNonQueryAsync();
            }
            var cs = new NpgsqlConnectionStringBuilder(root) { SearchPath = schema }.ConnectionString;
            var fixture = new SourceFixture(root, cs, schema, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            try
            {
                await fixture.ExecuteAsync("""
                    CREATE TABLE users(id uuid PRIMARY KEY);
                    CREATE TABLE channel_inbound_events(id uuid PRIMARY KEY,owner_user_id uuid,account_id uuid,
                        content text,native_attachments jsonb NOT NULL DEFAULT '[]',status text NOT NULL DEFAULT 'processing',
                        attempt_count integer NOT NULL DEFAULT 1,turn_revision integer NOT NULL DEFAULT 0,
                        source_mutation_revision bigint NOT NULL DEFAULT 0);
                    INSERT INTO users VALUES(@owner);
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,content,source_mutation_revision)
                        VALUES(@id,@owner,@account,'A',@revision);
                    """, revision);
                await fixture.ExecuteAsync(ChannelSourceGeneration.SchemaSql);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        internal async Task ExecuteAsync(string sql, long revision = 0)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command, revision);
            await command.ExecuteNonQueryAsync();
        }

        internal async Task MigrateTransactionAsync()
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(ChannelSourceGeneration.SchemaSql, connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        internal async Task<bool> CheckAsync(ChannelSourceGeneration proof)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            return await proof.TryLockAsync(connection, transaction, CancellationToken.None);
        }

        internal Task<long> RevisionAsync() => ScalarAsync<long>("SELECT source_mutation_revision FROM channel_inbound_events WHERE id=@id");
        internal Task<string> TextAsync() => ScalarAsync<string>("SELECT content FROM channel_inbound_events WHERE id=@id");
        private async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            Add(command, 0);
            return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Missing owned fixture row."));
        }
        private void Add(NpgsqlCommand command, long revision)
        {
            command.Parameters.AddWithValue("id", Source);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("account", Account);
            command.Parameters.AddWithValue("revision", revision);
        }
        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(rootConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelSourceGenerationPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task MissedOldSteeringCannotCancelAnAcknowledgedNewerAbaEdit()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-aba-steer-{Guid.NewGuid():N}", "Channel ABA steering"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await ExecuteAsync(cs, """
                    INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                    VALUES (gen_random_uuid(), @owner, 'Steerable', 'codex', NULL, 'test-model', 120, TRUE, 0, '{}'::jsonb);
                    UPDATE conversations SET provider_id=(SELECT id FROM providers WHERE owner_user_id=@owner AND name='Steerable')
                    WHERE id=@id AND owner_user_id=@owner;
                    """, conversation.Id, owner.Id);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var steering = factory.Services.GetRequiredService<RunSteeringCoordinator>();
                await inbox.ReceiveAsync(account, Envelope("aba", "allowed", "A"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@id", run);
                using var lane = steering.Register(run);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
                var old = mutations.ReceiveAsync(account, new("B1", "edit", "aba", "server", "channel", "B"), deadline.Token);
                Assert.True(await reader.MoveNextAsync());
                var heldOld = reader.Current;
                foreach (var (key, content) in new[] { ("C", "C"), ("B2", "B") })
                {
                    var newer = mutations.ReceiveAsync(account, new(key, "edit", "aba", "server", "channel", content), deadline.Token);
                    Assert.True(await reader.MoveNextAsync());
                    reader.Current.Accept();
                    await newer;
                }
                heldOld.Close();
                await old;
                Assert.Equal("running", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", run));
                Assert.Equal("B", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
                Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT source_mutation_revision FROM channel_inbound_events WHERE id=@id", receipt.Id));
                Assert.Equal("running_edit_superseded_before_steer", await ScalarAsync<string>(cs,
                    "SELECT disposition FROM channel_message_mutations WHERE account_id=@id AND event_key='B1'", accountId));
                Assert.Equal("admitted", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", receipt.Id));
                steering.Complete(run);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        // An edit's commit reaches the conversation's open streams at once, not after the steering handoff that follows it
        // (up to 15 s, and a failure there would have withheld it). The handoff's own commit, here a missed steer that
        // cancels the run and re-admits the edit, is announced as well.
        [PostgreSqlFact]
        public async Task AnEditIsAnnouncedAtItsCommitBeforeTheSteeringHandoffAndAgainAfterItsReadmission()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-edit-notice-{Guid.NewGuid():N}", "Channel edit notice"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await ExecuteAsync(cs, """
                    INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                    VALUES (gen_random_uuid(), @owner, 'Steerable', 'codex', NULL, 'test-model', 120, TRUE, 0, '{}'::jsonb);
                    UPDATE conversations SET provider_id=(SELECT id FROM providers WHERE owner_user_id=@owner AND name='Steerable')
                    WHERE id=@id AND owner_user_id=@owner;
                    """, conversation.Id, owner.Id);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var steering = factory.Services.GetRequiredService<RunSteeringCoordinator>();
                await inbox.ReceiveAsync(account, Envelope("notice", "allowed", "A"), CancellationToken.None);
                var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                await CreateInboxWorker(factory, inbox).ProcessAsync(receipt, CancellationToken.None);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", receipt.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@id", run);
                using var subscription = Assert.IsType<AssistantDeltaBroadcaster.Subscription>(
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().Subscribe(owner.Id, conversation.Id));
                while (subscription.DurableStateChanges.TryRead(out _)) { }
                using var lane = steering.Register(run);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var reader = lane.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
                var edit = mutations.ReceiveAsync(account, new("B", "edit", "notice", "server", "channel", "B"), deadline.Token);
                // The handoff now waits for the run to take the replacement; the edit is already committed and announced.
                Assert.True(await reader.MoveNextAsync());
                Assert.Equal("B", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
                Assert.True(subscription.DurableStateChanges.TryRead(out _));
                reader.Current.Close();
                await edit;
                Assert.Equal("running_edit_requeued_after_steer_race", await ScalarAsync<string>(cs,
                    "SELECT disposition FROM channel_message_mutations WHERE account_id=@id AND event_key='B'", accountId));
                Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", run));
                Assert.True(subscription.DurableStateChanges.TryRead(out _));
                steering.Complete(run);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task DelayedOldAttachmentCleanupCannotUnlinkNewGenerationStagedCopy()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-cleanup-generation-{Guid.NewGuid():N}", "Channel cleanup generation"));
            var workspaceRoot = Path.Combine(Path.GetTempPath(), $"harness-owned-generation-{Guid.NewGuid():N}");
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner, workspaceRoot);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id, AttachmentPlugin.Type);
                var account = new ChannelAccountContext(accountId, owner.Id, AttachmentPlugin.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var ingress = new ChannelAttachmentIngressService(factory.Services.GetRequiredService<IConfiguration>(), factory.Services,
                    new ChannelAdapterCatalog([new AttachmentPlugin("owned bytes"u8.ToArray())]));
                await inbox.ReceiveAsync(account, Envelope("cleanup", "allowed", "old") with
                { Attachments = [new("file", "old.txt", "file", "text/plain", null, new("server", "channel", null))] }, CancellationToken.None);
                var old = Require(await inbox.ClaimAsync(CancellationToken.None));
                _ = await ingress.StageAsync(old, conversation.Id, conversation.AgentId, CancellationToken.None);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var staleCleanup = Task.Run(async () =>
                {
                    entered.SetResult();
                    await release.Task;
                    return await ingress.DiscardExceptAsync(ChannelSourceGeneration.FromReceipt(old), [], CancellationToken.None);
                });
                await entered.Task;
                await mutations.ReceiveAsync(account, new("edit-cleanup", "edit", "cleanup", "server", "channel", "new",
                    [new("file", "new.txt", "file", "text/plain")]), CancellationToken.None);
                await inbox.RequeueAsync(old, TimeSpan.Zero, "test_reclaim", CancellationToken.None);
                var current = Require(await inbox.ClaimAsync(CancellationToken.None));
                var staged = Assert.Single((await ingress.StageAsync(current, conversation.Id, conversation.AgentId, CancellationToken.None)).Ids);
                release.SetResult();
                Assert.False(await staleCleanup);
                Assert.Equal("new.txt", await ScalarAsync<string>(cs, "SELECT original_file_name FROM message_attachments WHERE id=@id", staged));
                var path = await ScalarAsync<string>(cs, "SELECT workspace_relative_path FROM message_attachments WHERE id=@id", staged);
                var workspace = factory.Services.GetRequiredService<WorkspaceSettings>().EnsureAgentWorkspace(conversation.OwnerUserId, conversation.AgentId);
                Assert.True(File.Exists(Path.Combine(workspace, path)));
                Assert.Equal("owned bytes", await File.ReadAllTextAsync(Path.Combine(workspace, path)));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
                if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }
}
