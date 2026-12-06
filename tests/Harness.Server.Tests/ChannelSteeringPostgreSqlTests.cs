using Npgsql;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

// Text-channel input that arrives while the conversation's run is active waits
// first in its inbox and joins that run at its next tool-group boundary when the
// run's tool loop is Harness-owned and the run came from the same channel
// address. Otherwise it stays an ordinary FIFO turn, exactly as before.
public sealed partial class ChannelTransportPostgreSqlTests
{
    private static ChannelInboxWorker SteeringInboxWorker(DatabaseApplicationFactory factory) => new(
        factory.Services.GetRequiredService<ChannelInboxStore>(),
        factory.Services.GetRequiredService<ChannelSubconversationRouter>(),
        factory.Services.GetRequiredService<ChannelCommandService>(),
        factory.Services.GetRequiredService<ChannelAttachmentIngressService>(),
        factory.Services.GetRequiredService<ConversationTurnAdmissionService>(),
        factory.Services.GetRequiredService<RunWorkerWakeSignal>(),
        factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
        factory.Services.GetRequiredService<ChannelInboxWakeSignal>(),
        factory.Services.GetRequiredService<ChannelTypingWakeSignal>(),
        factory.Services.GetRequiredService<ChannelActivityWakeSignal>(),
        factory.Services.GetRequiredService<DatabaseInitializationReadiness>(),
        NullLogger<ChannelInboxWorker>.Instance,
        factory.Services.GetRequiredService<ProviderPluginDescriptorCatalog>());

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelSteeringPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task BoundaryDeliveryReturnsChatterAndItsAlreadyCarriedPeerAfterCommit()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-steering-chatter-{Guid.NewGuid():N}", "Boundary chatter"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId, peer) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id, multiUser: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = SteeringInboxWorker(factory);
                await inbox.ReceiveAsync(account, Envelope("first", "allowed", "First message"), token);
                var first = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(first, token);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", first.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                var claim = new RunWorker.RunClaim(run, owner.Id, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                    null, "model", null, TimeSpan.FromSeconds(30));

                await inbox.ReceiveAsync(account, Envelope("second", "allowed", "Boundary message"), token);
                var waiting = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(waiting, token);
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync(token);
                    await using var carry = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                            native_scope_id, native_conversation_id, native_user_id, native_message_id, content,
                            status, disposition, binding_id, conversation_id, context_event_id)
                        VALUES (@peer, @owner, @account, 'already-carried', 'message', 'group', 'server', 'channel', 'allowed',
                            'already-carried', 'Carried context', 'ignored', 'agent_name_not_present', @binding, @conversation, @waiting);
                        """, connection);
                    carry.Parameters.AddWithValue("peer", peer);
                    carry.Parameters.AddWithValue("owner", owner.Id);
                    carry.Parameters.AddWithValue("account", accountId);
                    carry.Parameters.AddWithValue("binding", bindingId);
                    carry.Parameters.AddWithValue("conversation", conversation.Id);
                    carry.Parameters.AddWithValue("waiting", waiting.Id);
                    await carry.ExecuteNonQueryAsync(token);
                }

                var delivery = Assert.IsType<RunSteeringStore.BoundaryDelivery>(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal([new(conversation.Id, waiting.Id), new(conversation.Id, peer)], delivery.Chatter);
                Assert.Equal("admitted", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task TextInputDuringAnActiveRunSteersItAtTheNextBoundaryOrStaysTheNextTurn()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-steering-{Guid.NewGuid():N}", "Channel Steering"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = SteeringInboxWorker(factory);
                var token = TestContext.Current.CancellationToken;

                await inbox.ReceiveAsync(account, Envelope("first", "allowed", "Refactor the parser"), token);
                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE event_key='message:first' AND owner_user_id=@id", owner.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                var claim = new RunWorker.RunClaim(run, owner.Id, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                    null, "model", null, TimeSpan.FromSeconds(30));

                // Nothing waits yet: the boundary delivers nothing and changes nothing.
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));

                await inbox.ReceiveAsync(account, Envelope("second", "allowed", "Keep the public API stable") with
                {
                    RepliedTo = new ChannelNativeReply("first", "allowed", DateTime.UtcNow, "Refactor the parser")
                }, token);
                var waiting = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(waiting, token);
                Assert.Equal(("received", "waiting_for_steering_boundary", run), (
                    await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id),
                    await ScalarAsync<string>(cs, "SELECT disposition FROM channel_inbound_events WHERE id=@id", waiting.Id),
                    await ScalarAsync<Guid>(cs, "SELECT steering_run_id FROM channel_inbound_events WHERE id=@id", waiting.Id)));

                // An edit while it waits still applies to the queued message itself.
                await factory.Services.GetRequiredService<ChannelMessageMutationService>().ReceiveAsync(account,
                    new ChannelMessageMutationEnvelope("edit:second", "edit", "second", "server", "channel",
                        "Keep the public API stable and documented"), token);

                var delivered = Assert.IsType<RunSteeringStore.BoundaryDelivery>(
                    await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                const string projected = "[Reply to a message from Allowed]\nRefactor the parser\n\n" +
                    "Keep the public API stable and documented";
                Assert.Equal("[User steering follow-up]\n" + projected, delivered.Content);
                // Steering decides the reply author's name and stores it like admission does.
                Assert.Equal("Allowed", await ScalarAsync<string>(cs,
                    "SELECT reply_label FROM channel_inbound_events WHERE id=@id", waiting.Id));
                Assert.Equal("always", await ScalarAsync<string>(cs,
                    "SELECT disposition_detail FROM channel_inbound_events WHERE id=@id", waiting.Id));
                Assert.Equal("Refactor the parser\n\n[User steering follow-up]\n" + projected, await ScalarAsync<string>(cs,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
                var revision = await ScalarAsync<int>(cs, "SELECT turn_revision FROM channel_inbound_events WHERE id=@id", waiting.Id);
                Assert.Equal($"user_steering:channel:{waiting.Id:N}:{revision}", await ScalarAsync<string>(cs, """
                    SELECT appended.origin || ':' || appended.receipt FROM conversation_input_appends appended
                    JOIN messages message ON message.id=appended.message_id WHERE message.run_id=@id;
                    """, run));
                Assert.Equal(("admitted", "steered_at_boundary", true), (
                    await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id),
                    await ScalarAsync<string>(cs, "SELECT disposition FROM channel_inbound_events WHERE id=@id", waiting.Id),
                    await ScalarAsync<bool>(cs, "SELECT run_id IS NULL AND conversation_id IS NOT NULL FROM channel_inbound_events WHERE id=@id", waiting.Id)));
                // Delivered once: a later boundary has nothing more, and a later edit is too late.
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                await factory.Services.GetRequiredService<ChannelMessageMutationService>().ReceiveAsync(account,
                    new ChannelMessageMutationEnvelope("edit:second-late", "edit", "second", "server", "channel", "Changed my mind"), token);
                Assert.Equal("too_late", await ScalarAsync<string>(cs,
                    "SELECT disposition FROM channel_message_mutations WHERE event_key='edit:second-late' AND owner_user_id=@id", owner.Id));
                Assert.Equal("Refactor the parser\n\n[User steering follow-up]\n" + projected, await ScalarAsync<string>(cs,
                    "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));

                // The inbox copy of a delivered message is a duplicate of the run's input:
                // storage governance prunes it like an admitted turn's payload.
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET created_at=clock_timestamp() - interval '200 days', updated_at=clock_timestamp() WHERE id=@id", waiting.Id, owner.Id);
                await new StorageGovernanceStore(cs, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System)
                    .PruneDuplicateChannelPayloadsAsync(token);
                Assert.True(await ScalarAsync<bool>(cs,
                    "SELECT content IS NULL AND payload_pruned_at IS NOT NULL FROM channel_inbound_events WHERE id=@id", waiting.Id));

                // A run started elsewhere (here the Web: no channel origin) is not steered from
                // the channel; the message stays queued and becomes the next turn when it ends.
                await ExecuteAsync(cs, "UPDATE runs SET channel_origin_event_id=NULL WHERE id=@id", run, owner.Id);
                await inbox.ReceiveAsync(account, Envelope("third", "allowed", "One more thing"), token);
                var queued = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(queued, token);
                Assert.Equal("waiting_for_active_run", await ScalarAsync<string>(cs,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", queued.Id));
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", queued.Id, owner.Id);
                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                Assert.Equal("admitted", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", queued.Id));
                Assert.Equal("One more thing", await ScalarAsync<string>(cs, """
                    SELECT message.content FROM channel_inbound_events event
                    JOIN messages message ON message.run_id=event.run_id AND message.role='user' WHERE event.id=@id;
                    """, queued.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task EditingAnAddressedWaiterRequiresTheInboxToAddressItAgain()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var token = TestContext.Current.CancellationToken;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-steering-edited-{Guid.NewGuid():N}", "Edited boundary waiter"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id,
                    requireAgentName: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = SteeringInboxWorker(factory);
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();

                const string origin = "Runner, start the review";
                await inbox.ReceiveAsync(account, Envelope("first", "allowed", origin), token);
                var first = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(first, token);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", first.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                var claim = new RunWorker.RunClaim(run, owner.Id, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                    null, "model", null, TimeSpan.FromSeconds(30));

                await inbox.ReceiveAsync(account, Envelope("second", "allowed", "Runner, also check the tests"), token);
                var waiting = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(waiting, token);
                Assert.Equal("waiting_for_steering_boundary", await ScalarAsync<string>(cs,
                    "SELECT disposition FROM channel_inbound_events WHERE id=@id", waiting.Id));

                await mutations.ReceiveAsync(account, new("edit:second", "edit", "second", "server", "channel",
                    "Someone already checked the tests"), token);

                // The provider reaches its boundary before the inbox worker can check the edited text.
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal(origin, await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", waiting.Id, owner.Id);
                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                Assert.Equal("ignored/agent_name_not_present", await ScalarAsync<string>(cs,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", waiting.Id));

                const string addressed = "Runner, the tests did fail";
                await mutations.ReceiveAsync(account, new("edit:second-again", "edit", "second", "server", "channel", addressed), token);
                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                var delivered = Assert.IsType<RunSteeringStore.BoundaryDelivery>(
                    await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal("[User steering follow-up]\n" + addressed, delivered.Content);
                Assert.Equal("admitted/call", await ScalarAsync<string>(cs,
                    "SELECT status || '/' || disposition_detail FROM channel_inbound_events WHERE id=@id", waiting.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task RevokedAccessOrDisabledBindingsKeepWaitingInputOutOfTheRun()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-steering-guards-{Guid.NewGuid():N}", "Channel Steering Guards"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = SteeringInboxWorker(factory);
                var token = TestContext.Current.CancellationToken;
                await inbox.ReceiveAsync(account, Envelope("first", "allowed", "Start"), token);
                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE event_key='message:first' AND owner_user_id=@id", owner.Id);
                await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@id", run, owner.Id);
                var claim = new RunWorker.RunClaim(run, owner.Id, conversation.Id, Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
                    null, "model", null, TimeSpan.FromSeconds(30));

                // A message marked for steering whose sender lost access stays queued, unread by the run.
                await inbox.ReceiveAsync(account, Envelope("second", "allowed", "Secret change"), token);
                var waiting = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(waiting, token);
                Assert.Equal(run, await ScalarAsync<Guid>(cs, "SELECT steering_run_id FROM channel_inbound_events WHERE id=@id", waiting.Id));
                await ExecuteAsync(cs, "UPDATE channel_allowed_users SET enabled=FALSE WHERE binding_id=@id", bindingId, owner.Id);
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal("Start", await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", run));
                Assert.Equal("received", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));

                // Restored access delivers it.
                await ExecuteAsync(cs, "UPDATE channel_allowed_users SET enabled=TRUE WHERE binding_id=@id", bindingId, owner.Id);
                Assert.NotNull(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal("admitted", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));

                // Closing a binding ends its route generation: input that waited through it is not delivered, even
                // once the binding is open again (spec 10.3).
                await inbox.ReceiveAsync(account, Envelope("fenced", "allowed", "Delayed"), token);
                var fenced = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(fenced, token);
                Assert.Equal(run, await ScalarAsync<Guid>(cs, "SELECT steering_run_id FROM channel_inbound_events WHERE id=@id", fenced.Id));
                await ExecuteAsync(cs, "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", bindingId, owner.Id);
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                await ExecuteAsync(cs, "UPDATE channel_bindings SET enabled=TRUE WHERE id=@id", bindingId, owner.Id);
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(cs, claim, token));
                Assert.Equal("received", await ScalarAsync<string>(cs, "SELECT status FROM channel_inbound_events WHERE id=@id", fenced.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
