using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Binding-first routing over one global connection (spec 10, AC26, AC29-AC32, Cloak half of AC99).</summary>
public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class GlobalConnection : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _factories = [];
        private readonly List<IDisposable> _clients = [];
        internal required string Cs { get; init; }
        internal required CurrentUser Creator { get; init; }
        internal required CurrentUser Other { get; init; }
        internal required Guid Account { get; init; }
        internal required DatabaseApplicationFactory Factory { get; init; }
        internal ChannelInboxStore Inbox => Factory.Services.GetRequiredService<ChannelInboxStore>();
        internal ChannelOutboxStore Outbox => Factory.Services.GetRequiredService<ChannelOutboxStore>();
        internal ChannelRouteLifecycle Lifecycle => Factory.Services.GetRequiredService<ChannelRouteLifecycle>();
        internal ChannelInboxWorker Worker => CreateInboxWorker(Factory, Inbox);
        internal ChannelAccountContext Context(long? generation = null) => new(Account, Guid.NewGuid(), CloakChannelAdapter.Type,
            JsonSerializer.SerializeToElement(new { }), generation);

        internal static async Task<GlobalConnection> CreateAsync()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var creator = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"global-creator-{Guid.NewGuid():N}", "Creator"));
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"global-other-{Guid.NewGuid():N}", "Other"));
            var account = Guid.NewGuid();
            await Execute(cs, """
                INSERT INTO channel_accounts (id, created_by_user_id, name, type, configuration, authentication_state,
                    authentication_display_name, native_identity, enabled)
                VALUES (@account, @creator, 'Shared bot', 'cloak', '{}'::jsonb, 'authenticated', 'bot', 'bot-identity', TRUE);
                """, ("account", account), ("creator", creator.Id));
            return new()
            {
                Cs = cs,
                Creator = creator,
                Other = other,
                Account = account,
                // Account lifecycle resolves the owner roots; these tests only need a location for them.
                Factory = new DatabaseApplicationFactory(cs, creator, configureServices: services =>
                    services.AddSingleton(new WorkspaceSettings(Path.Combine(Path.GetTempPath(), "harness-channel-tests-unused"))))
            };
        }

        /// <summary>A binding of <paramref name="owner"/> on this connection with its own usable conversation.</summary>
        internal async Task<(Guid Binding, ConversationResponse Conversation)> BindAsync(
            CurrentUser owner, string channel, string allowed = "allowed", string? scope = "server", bool multiUser = false,
            string mode = "text")
        {
            var factory = owner.Id == Creator.Id ? Factory : new DatabaseApplicationFactory(Cs, owner);
            if (!ReferenceEquals(factory, Factory)) _factories.Add(factory);
            var client = factory.CreateClient();
            _clients.Add(client);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var binding = Guid.NewGuid();
            await Execute(Cs, """
                INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                    conversation_kind, native_scope_id, native_conversation_id, channel_mode, multi_user, enabled)
                VALUES (@binding, @owner, @account, @agent, @conversation, 'Shared route', 'group', @scope, @channel, @mode, @multi, TRUE);
                INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, display_name, enabled)
                VALUES (gen_random_uuid(), @owner, @binding, @allowed, NULL, TRUE);
                """, ("binding", binding), ("owner", owner.Id), ("account", Account), ("agent", conversation.AgentId),
                ("conversation", conversation.Id), ("scope", scope), ("channel", channel), ("mode", mode),
                ("multi", multiUser), ("allowed", allowed));
            return (binding, conversation);
        }

        internal async Task<ChannelInboundReceipt> ReceiveAndClaimAsync(string key, string channel, string user = "allowed", string text = "hello")
        {
            await Inbox.ReceiveAsync(Context(), Envelope(key, user, text) with { Address = new("server", channel, null) }, CancellationToken.None);
            return Require(await Inbox.ClaimAsync(CancellationToken.None));
        }

        internal Task<T?> Scalar<T>(string sql, params (string, object?)[] parameters) => ScalarOf<T>(Cs, sql, parameters);
        internal Task Exec(string sql, params (string, object?)[] parameters) => Execute(Cs, sql, parameters);

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients) client.Dispose();
            foreach (var factory in _factories) await factory.DisposeAsync();
            await Factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(Cs, Creator.Id, Other.Id);
        }
    }

    private static async Task Execute(string cs, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T?> ScalarOf<T>(string cs, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    private static Task<string?> ReceiptDispositionAsync(GlobalConnection fixture, string eventKey) =>
        fixture.Scalar<string>("SELECT disposition FROM channel_event_receipts WHERE account_id=@account AND stream='inbound' AND event_key=@key",
            ("account", fixture.Account), ("key", eventKey));

    private static async Task<(Guid Run, Guid Event)> AdmitTurnAsync(GlobalConnection fixture, string key, string channel)
    {
        var receipt = await fixture.ReceiveAndClaimAsync(key, channel);
        await fixture.Worker.ProcessAsync(receipt, CancellationToken.None);
        var run = await fixture.Scalar<Guid>("SELECT run_id FROM channel_inbound_events WHERE id=@id", ("id", receipt.Id));
        Assert.NotEqual(Guid.Empty, run);
        return (run, receipt.Id);
    }

    [PostgreSqlFact]
    public async Task OneConnectionServesTwoAdministratorsEachReceiptRunAndReplyUnderTheBindingOwner()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (creatorBinding, creatorConversation) = await fixture.BindAsync(fixture.Creator, "creator-room");
        var (otherBinding, otherConversation) = await fixture.BindAsync(fixture.Other, "other-room");

        var (otherRun, otherEvent) = await AdmitTurnAsync(fixture, "other-1", "other-room");
        var (creatorRun, creatorEvent) = await AdmitTurnAsync(fixture, "creator-1", "creator-room");

        // Each receipt, event and run has the binding owner's identity, not the connection creator's.
        foreach (var (eventId, binding, owner, run) in new[] {
            (otherEvent, otherBinding, fixture.Other.Id, otherRun), (creatorEvent, creatorBinding, fixture.Creator.Id, creatorRun) })
        {
            Assert.Equal(owner, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_event_receipts WHERE id=@id", ("id", eventId)));
            Assert.Equal(binding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_event_receipts WHERE id=@id", ("id", eventId)));
            Assert.Equal(1L, await fixture.Scalar<long>("SELECT route_generation FROM channel_event_receipts WHERE id=@id", ("id", eventId)));
            Assert.Equal(owner, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_inbound_events WHERE id=@id", ("id", eventId)));
            Assert.Equal(binding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_inbound_events WHERE id=@id", ("id", eventId)));
            Assert.Equal(owner, await fixture.Scalar<Guid>("SELECT owner_user_id FROM runs WHERE id=@id", ("id", run)));
        }

        // The result is delivered under that owner too, on that binding's lineage.
        await CompleteRunAsync(fixture.Cs, otherRun, fixture.Other.Id, otherConversation.Id, "other reply");
        await CompleteRunAsync(fixture.Cs, creatorRun, fixture.Creator.Id, creatorConversation.Id, "creator reply");
        var replyOwners = new HashSet<Guid>();
        while (await fixture.Outbox.ClaimAsync(CancellationToken.None) is { } delivery)
        {
            replyOwners.Add(delivery.OwnerUserId);
            Assert.Equal(delivery.OwnerUserId == fixture.Other.Id ? "other reply" : "creator reply", delivery.Delivery.Content);
            await fixture.Outbox.CompleteAsync(delivery, new(ChannelSendOutcome.Sent, ExternalMessageId: "native"), CancellationToken.None);
        }
        Assert.Equal([fixture.Other.Id, fixture.Creator.Id], replyOwners.OrderBy(id => id != fixture.Other.Id));
        Assert.Equal(otherBinding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_outbox WHERE source_event_id=@id", ("id", otherEvent)));

        // Private rows stay private: under row-level security the creator cannot read the other owner's event.
        await using var creatorDb = await OwnerDb.ScopeAsync(fixture.Cs, fixture.Creator.Id, CancellationToken.None);
        await using var read = new NpgsqlCommand("SELECT count(*) FROM channel_inbound_events WHERE id=@id", creatorDb.Connection);
        read.Parameters.AddWithValue("id", otherEvent);
        Assert.Equal(0L, await read.ExecuteScalarAsync());
    }

    [PostgreSqlFact]
    public async Task ConcurrentBindingsOfOneAddressNullSafeAcrossOwnersExactlyOneWins()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (_, creatorConversation) = await fixture.BindAsync(fixture.Creator, "seed-creator");
        var (_, otherConversation) = await fixture.BindAsync(fixture.Other, "seed-other");
        foreach (var (scope, thread) in new (string?, string?)[] { (null, null), ("server", null), (null, "thread"), ("server", "thread") })
        {
            async Task<bool> TryBindAsync(CurrentUser owner, ConversationResponse template)
            {
                var conversation = Guid.NewGuid();
                await using var ownerDb = await OwnerDb.BeginAsync(fixture.Cs, owner.Id, CancellationToken.None);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Race');
                    INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                        conversation_kind, native_scope_id, native_conversation_id, native_thread_id, enabled)
                    VALUES (gen_random_uuid(), @owner, @account, @agent, @conversation, 'Race', 'group', @scope, 'race', @thread, TRUE);
                    """, ownerDb.Connection, ownerDb.Transaction);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", template.AgentId);
                command.Parameters.AddWithValue("account", fixture.Account);
                command.Parameters.Add("scope", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)scope ?? DBNull.Value;
                command.Parameters.Add("thread", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)thread ?? DBNull.Value;
                try
                {
                    await command.ExecuteNonQueryAsync();
                    await ownerDb.CommitAsync(CancellationToken.None);
                    return true;
                }
                catch (PostgresException failure) when (failure.SqlState == PostgresErrorCodes.UniqueViolation) { return false; }
            }
            var outcomes = await Task.WhenAll(TryBindAsync(fixture.Creator, creatorConversation), TryBindAsync(fixture.Other, otherConversation));
            Assert.Single(outcomes, won => won);
            // The projection holds the winner, once.
            Assert.Equal(1L, await fixture.Scalar<long>("""
                SELECT count(*) FROM channel_routes WHERE account_id=@account AND native_conversation_id='race'
                  AND native_scope_id IS NOT DISTINCT FROM @scope::text AND native_thread_id IS NOT DISTINCT FROM @thread::text
                """, ("account", fixture.Account), ("scope", scope), ("thread", thread)));
        }
    }

    [PostgreSqlFact]
    public async Task ADelayedOrReplayedEventNeverRunsUnderTheAddressesNewOwner()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (firstBinding, firstConversation) = await fixture.BindAsync(fixture.Creator, "contested");

        // Previously unbound: a receipt and no private row, so a later binding finds nothing to run.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("unbound", "allowed", "secret") with
        { Address = new("server", "not-yet-bound", null) }, CancellationToken.None);
        Assert.Equal("no_route", await ReceiptDispositionAsync(fixture, "message:unbound"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE event_key='message:unbound' AND account_id=@a", ("a", fixture.Account)));
        var (lateBinding, _) = await fixture.BindAsync(fixture.Other, "not-yet-bound");
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("unbound", "allowed", "secret") with
        { Address = new("server", "not-yet-bound", null) }, CancellationToken.None);
        Assert.Null(await fixture.Inbox.ClaimAsync(CancellationToken.None));
        Assert.Equal("no_route", await ReceiptDispositionAsync(fixture, "message:unbound"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", lateBinding)));

        // Admitted under the first owner, with a reply still queued and more input still waiting.
        var (run, firstEvent) = await AdmitTurnAsync(fixture, "first", "contested");
        await CompleteRunAsync(fixture.Cs, run, fixture.Creator.Id, firstConversation.Id, "unsent reply");
        var beforeRebind = DateTime.UtcNow;
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("waiting", "allowed", "waiting") with
        { Address = new("server", "contested", null) }, CancellationToken.None);
        await Task.Delay(20);

        // The binding is removed and the address goes to the other administrator.
        await fixture.Exec("DELETE FROM channel_bindings WHERE id=@id", ("id", firstBinding));
        await Task.Delay(20);
        var (secondBinding, _) = await fixture.BindAsync(fixture.Other, "contested");

        // A replay stops at the receipt, which still names the original owner and route generation.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("first", "allowed", "replayed") with
        { Address = new("server", "contested", null) }, CancellationToken.None);
        Assert.Equal(fixture.Creator.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_event_receipts WHERE id=@id", ("id", firstEvent)));
        Assert.Equal(firstBinding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_event_receipts WHERE id=@id", ("id", firstEvent)));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", secondBinding)));

        // Never seen, but sent before this binding existed: refused for its provenance.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("delayed", "allowed", "from before") with
        { Address = new("server", "contested", null), OccurredAt = beforeRebind }, CancellationToken.None);
        Assert.Equal("provenance_too_old", await ReceiptDispositionAsync(fixture, "message:delayed"));
        // No timestamp cannot establish a generation this young.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("undated", "allowed", "when?") with
        { Address = new("server", "contested", null), OccurredAt = null }, CancellationToken.None);
        Assert.Equal("provenance_ambiguous", await ReceiptDispositionAsync(fixture, "message:undated"));
        // Past the replay horizon its receipt could be gone, so it is refused whatever the route's age.
        await AgeRoutesAsync(fixture.Cs, fixture.Account);
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("ancient", "allowed", "long ago") with
        { Address = new("server", "contested", null), OccurredAt = DateTime.UtcNow - ChannelEventRetention.AdapterReplayHorizon - TimeSpan.FromMinutes(1) }, CancellationToken.None);
        Assert.Equal("provenance_too_old", await ReceiptDispositionAsync(fixture, "message:ancient"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", secondBinding)));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE owner_user_id=@o AND content='from before'", ("o", fixture.Other.Id)));

        // What waited under the closed route is ignored, the unsent reply never goes out or adopts the new owner.
        await fixture.Worker.ProcessAsync(Require(await fixture.Inbox.ClaimAsync(CancellationToken.None)), CancellationToken.None);
        Assert.Equal("route_fenced", await fixture.Scalar<string>("SELECT disposition FROM channel_inbound_events WHERE event_key='message:waiting' AND account_id=@a", ("a", fixture.Account)));
        Assert.Null(await fixture.Outbox.ClaimAsync(CancellationToken.None));
        await fixture.Lifecycle.SettleOwnerAsync(fixture.Creator.Id, CancellationToken.None);
        Assert.Equal("failed", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE source_event_id=@id", ("id", firstEvent)));
        Assert.Equal(fixture.Creator.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_outbox WHERE source_event_id=@id", ("id", firstEvent)));
        // Canonical history stays with the owner who had it.
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM messages WHERE conversation_id=@c AND role='assistant'", ("c", firstConversation.Id)));

        // A new message of the new generation runs under the new owner.
        await Task.Delay(5);
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("fresh", "allowed", "new") with
        { Address = new("server", "contested", null) }, CancellationToken.None);
        Assert.Equal(fixture.Other.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_inbound_events WHERE binding_id=@b", ("b", secondBinding)));
        // The lineage of a stored delivery cannot be rewritten to reach it.
        await Assert.ThrowsAsync<PostgresException>(() => fixture.Exec(
            "UPDATE channel_outbox SET binding_id=@b WHERE source_event_id=@id", ("b", secondBinding), ("id", firstEvent)));
    }

    [PostgreSqlFact]
    public async Task DemotionFencesChannelWorkKeepsPrivateChatAndPromotionReplaysNothing()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, conversation) = await fixture.BindAsync(fixture.Other, "room");
        var (voiceBinding, _) = await fixture.BindAsync(fixture.Other, "voice-room", mode: "voice");
        await fixture.Exec("UPDATE channel_routes SET generation=generation WHERE binding_id=@id", ("id", voiceBinding));
        var (run, eventId) = await AdmitTurnAsync(fixture, "work", "room");
        var startedRun = await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", run));
        Assert.Equal("queued", startedRun);
        await CompleteRunAsync(fixture.Cs, run, fixture.Other.Id, conversation.Id, "first block");
        // A second run of the same address, still queued, is the channel-originated work demotion must stop.
        var (nextRun, nextEvent) = await AdmitTurnAsync(fixture, "work-2", "room");
        // A send in flight past its lease, and one voice response unsent.
        var sending = await fixture.Scalar<Guid>("SELECT id FROM channel_outbox WHERE source_event_id=@id", ("id", eventId));
        await fixture.Exec("UPDATE channel_outbox SET status='sending', attempt_count=1, presentation_pending=FALSE, lease_until=clock_timestamp()-interval '1 minute' WHERE id=@id", ("id", sending));
        await fixture.Exec("INSERT INTO channel_delivery_attempts (id, outbox_id, attempt_number, outcome) VALUES (gen_random_uuid(), @id, 1, 'sending')", ("id", sending));
        var queuedReply = Guid.NewGuid();
        await fixture.Exec("""
            INSERT INTO channel_outbox (id, owner_user_id, account_id, source_event_id, conversation_kind, native_scope_id,
                native_conversation_id, native_group_id, content)
            SELECT @id, owner_user_id, account_id, id, conversation_kind, native_scope_id, native_conversation_id, native_group_id, 'queued reply'
            FROM channel_inbound_events WHERE id=@event
            """, ("id", queuedReply), ("event", nextEvent));
        var voiceReply = Guid.NewGuid();
        await fixture.Exec("""
            INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, native_scope_id, native_conversation_id, content)
            SELECT @id, owner_user_id, account_id, binding_id, id, 'server', 'voice-room', 'spoken reply' FROM channel_inbound_events WHERE id=@event
            """, ("id", voiceReply), ("event", nextEvent));
        // A private chat run of the same owner.
        var factory = new DatabaseApplicationFactory(fixture.Cs, fixture.Other);
        await using (factory)
        {
            var client = factory.CreateClient();
            var chat = await PostgresTestSupport.CreateConversation(client);
            var admitted = await factory.Services.GetRequiredService<ConversationTurnAdmissionService>()
                .AdmitAsync(fixture.Other.Id, chat.Id, "A private question", "private-chat", null, CancellationToken.None);
            var chatRun = admitted.RunId!.Value;

            // Authority is read live: the role change alone fences, before any settlement has run.
            await fixture.Exec("UPDATE users SET role='User' WHERE id=@id", ("id", fixture.Other.Id));
            Assert.Null(await fixture.Outbox.ClaimAsync(CancellationToken.None));
            await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("after-demotion", "allowed", "hello") with
            { Address = new("server", "room", null) }, CancellationToken.None);
            Assert.Equal("owner_ineligible", await ReceiptDispositionAsync(fixture, "message:after-demotion"));
            // The queued channel run stays unclaimed even once the owner counts as active again before settling.
            await fixture.Exec("UPDATE users SET role='Administrator' WHERE id=@id", ("id", fixture.Other.Id));
            await fixture.Exec("UPDATE channel_accounts SET connection_generation=connection_generation+1, revision=revision+1 WHERE id=@id", ("id", fixture.Account));
            Assert.Null(await RunWorker.ClaimForOwnerAsync(fixture.Cs, fixture.Other.Id, CancellationToken.None, [chat.Id], [], []));
            Assert.Equal("queued", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", nextRun)));
            await fixture.Exec("UPDATE users SET role='User' WHERE id=@id", ("id", fixture.Other.Id));

            await fixture.Lifecycle.AfterRoleChangedAsync(fixture.Other.Id, AccountRoles.User, CancellationToken.None);
            Assert.False(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
            Assert.Equal("owner_ineligible", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
            Assert.False(await fixture.Scalar<bool>("SELECT enabled FROM channel_routes WHERE binding_id=@id", ("id", binding)));
            Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", nextRun)));
            Assert.Equal("failed", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE id=@id", ("id", queuedReply)));
            Assert.Equal("skipped", await fixture.Scalar<string>("SELECT status FROM channel_voice_outbox WHERE id=@id", ("id", voiceReply)));
            // The send that may have happened stays uncertain; it is never called failed or replayed.
            Assert.Equal("indeterminate", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE id=@id", ("id", sending)));
            Assert.Equal("indeterminate", await fixture.Scalar<string>("SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id", ("id", sending)));
            // The history is kept.
            Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM messages WHERE run_id=@id AND role='assistant'", ("id", run)));

            // Ordinary private chat is unaffected.
            Assert.Equal("queued", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", chatRun)));
            var claimedChat = await RunWorker.ClaimForOwnerAsync(fixture.Cs, fixture.Other.Id, CancellationToken.None, [], [], []);
            Assert.Equal(chatRun, Assert.IsType<RunWorker.RunClaim>(claimedChat).Id);
            await fixture.Exec("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", ("id", chatRun));
        }

        // Promotion replays nothing and re-enables nothing.
        await fixture.Exec("UPDATE users SET role='Administrator' WHERE id=@id", ("id", fixture.Other.Id));
        await fixture.Lifecycle.AfterRoleChangedAsync(fixture.Other.Id, AccountRoles.Administrator, CancellationToken.None);
        Assert.False(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("after-promotion", "allowed", "hello") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("route_disabled", await ReceiptDispositionAsync(fixture, "message:after-promotion"));
        Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", nextRun)));

        // The owner's explicit re-enable resumes new eligible events; the cancelled and failed stay what they were.
        await fixture.Exec("UPDATE channel_bindings SET enabled=TRUE, suspended_reason=NULL WHERE id=@id", ("id", binding));
        await Task.Delay(5);
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("resumed", "allowed", "hello again") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("admitted", await ReceiptDispositionAsync(fixture, "message:resumed"));
        Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", nextRun)));
        Assert.Equal("failed", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE id=@id", ("id", queuedReply)));
        Assert.Null(await fixture.Outbox.ClaimAsync(CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task TheSweepLeavesAPendingOwnersRoutesUntilActivationButSuspendsADisabledOwners()
    {
        // An upgraded instance: the old owner is a pending Administrator from the migration until the operator bootstraps them.
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");
        await fixture.Exec("UPDATE users SET state='pending' WHERE id=@id", ("id", fixture.Other.Id));
        await fixture.Lifecycle.SweepOwnersAsync(CancellationToken.None);
        Assert.True(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
        Assert.Null(await fixture.Scalar<string?>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
        // Nothing runs for them meanwhile: the event is refused and the route stays as it was.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("while-pending", "allowed", "hello") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("owner_ineligible", await ReceiptDispositionAsync(fixture, "message:while-pending"));
        Assert.True(await fixture.Scalar<bool>("SELECT enabled FROM channel_routes WHERE binding_id=@id", ("id", binding)));

        // Activating needs nothing re-enabled.
        await fixture.Exec("UPDATE users SET state='active' WHERE id=@id", ("id", fixture.Other.Id));
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("once-active", "allowed", "hello") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("admitted", await ReceiptDispositionAsync(fixture, "message:once-active"));

        // A crash after disabling still suspends.
        await fixture.Exec("UPDATE users SET state='disabled' WHERE id=@id", ("id", fixture.Other.Id));
        await fixture.Lifecycle.SweepOwnersAsync(CancellationToken.None);
        Assert.Equal("owner_ineligible", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
    }

    [PostgreSqlFact]
    public async Task DisablingAnOwnerSuspendsBindingsAndOwnerDeletionLeavesTheConnectionAndAnOpaqueClosedRoute()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");
        var (run, eventId) = await AdmitTurnAsync(fixture, "work", "room");

        await fixture.Exec("UPDATE users SET state='disabled' WHERE id=@id", ("id", fixture.Other.Id));
        await fixture.Factory.Services.GetRequiredService<AccountLifecycle>().AfterDisabledAsync(fixture.Other.Id);
        Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", run)));
        Assert.Equal("owner_ineligible", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));

        // Deleting the creator leaves the connection, without an owner to cascade from.
        var creatorKept = fixture.Creator.Id;
        await fixture.Exec("UPDATE channel_accounts SET created_by_user_id=@other WHERE id=@id", ("other", fixture.Other.Id), ("id", fixture.Account));
        await fixture.Exec("DELETE FROM users WHERE id=@id", ("id", fixture.Other.Id));
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_accounts WHERE id=@id AND created_by_user_id IS NULL AND retired_at IS NULL", ("id", fixture.Account)));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_routes WHERE binding_id=@id", ("id", binding)));
        // The private rows went with their owner; the compact tombstones did not, so a replay still stops.
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE id=@id", ("id", eventId)));
        Assert.Equal(binding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_event_receipts WHERE id=@id", ("id", eventId)));
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT last_generation FROM channel_route_tombstones WHERE binding_id=@id", ("id", binding)) - 1);
        var (newBinding, _) = await fixture.BindAsync(fixture.Creator, "room");
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("work", "allowed", "replayed") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", newBinding)));
        Assert.Equal(creatorKept, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_routes WHERE binding_id=@b", ("b", newBinding)));
    }

    [PostgreSqlFact]
    public async Task AUserSpeakingToAPublicBotIsOnlyANativeParticipantUnderTheBindingOwner()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        // A Harness User whose name and email match the native speaker.
        var person = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fixture.Cs, $"public-bot-user-{Guid.NewGuid():N}", "Pat Public"));
        await fixture.Exec("UPDATE users SET role='User', recovery_email='pat@example.test' WHERE id=@id", ("id", person.Id));
        try
        {
            var (binding, conversation) = await fixture.BindAsync(fixture.Creator, "public", allowed: "pat-native", multiUser: true);
            await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("pat", "pat-native", "hi") with
            {
                Address = new("server", "public", null),
                NativeUserDisplayName = "Pat Public",
                NativeUserName = "pat@example.test"
            }, CancellationToken.None);
            var receipt = Require(await fixture.Inbox.ClaimAsync(CancellationToken.None));
            await fixture.Worker.ProcessAsync(receipt, CancellationToken.None);

            // Only the binding's authority applies.
            Assert.Equal(fixture.Creator.Id, receipt.OwnerUserId);
            Assert.Equal(binding, receipt.BindingId);
            var run = await fixture.Scalar<Guid>("SELECT run_id FROM channel_inbound_events WHERE id=@id", ("id", receipt.Id));
            Assert.Equal(fixture.Creator.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM runs WHERE id=@id", ("id", run)));
            Assert.Equal(conversation.Id, await fixture.Scalar<Guid>("SELECT conversation_id FROM runs WHERE id=@id", ("id", run)));
            // Nothing reached the person's own account: no conversation, run, event or receipt names it.
            Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE owner_user_id=@id", ("id", person.Id)));
            Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_event_receipts WHERE owner_user_id=@id", ("id", person.Id)));
            Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM runs WHERE owner_user_id=@id", ("id", person.Id)));
            // The existing speaker label keeps showing the native name.
            Assert.StartsWith("[user: Pat Public", await fixture.Scalar<string>("SELECT content FROM messages WHERE run_id=@id AND role='user'", ("id", run)));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.Cs, person.Id); }
    }

    [PostgreSqlFact]
    public async Task APublicOrPrivateBotKeepsItsConfiguredAgentAndNativeAllowlist()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        // No forced separate agent: a public and a private route of one owner may share the owner's agent.
        var (publicBinding, publicConversation) = await fixture.BindAsync(fixture.Creator, "public", allowed: "guest");
        var privateConversation = Guid.NewGuid();
        var privateBinding = Guid.NewGuid();
        await fixture.Exec("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model)
            SELECT @conversation, owner_user_id, agent_id, 'Private', provider_id, selected_model FROM conversations WHERE id=@template;
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind,
                native_scope_id, native_conversation_id, enabled)
            SELECT @binding, owner_user_id, @account, agent_id, @conversation, 'Private', 'group', 'server', 'private', TRUE
            FROM conversations WHERE id=@template;
            INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, enabled)
            SELECT gen_random_uuid(), owner_user_id, @binding, 'owner-native', TRUE FROM conversations WHERE id=@template;
            """, ("conversation", privateConversation), ("template", publicConversation.Id), ("binding", privateBinding), ("account", fixture.Account));

        foreach (var (key, channel, user, conversation) in new[] {
            ("guest-1", "public", "guest", publicConversation.Id), ("owner-1", "private", "owner-native", privateConversation) })
        {
            var receipt = await fixture.ReceiveAndClaimAsync(key, channel, user);
            await fixture.Worker.ProcessAsync(receipt, CancellationToken.None);
            Assert.Equal(conversation, await fixture.Scalar<Guid>("SELECT conversation_id FROM channel_inbound_events WHERE id=@id", ("id", receipt.Id)));
        }
        Assert.Equal(publicConversation.AgentId, await fixture.Scalar<Guid>("SELECT agent_id FROM channel_bindings WHERE id=@id", ("id", privateBinding)));
        Assert.Equal(publicConversation.AgentId, await fixture.Scalar<Guid>("SELECT agent_id FROM channel_bindings WHERE id=@id", ("id", publicBinding)));

        // Each allowlist belongs to its binding: unauthorized native triggers are still denied, on each route.
        foreach (var (key, channel, user) in new[] { ("stranger-1", "public", "owner-native"), ("stranger-2", "private", "guest") })
        {
            await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope(key, user, "try") with { Address = new("server", channel, null) }, CancellationToken.None);
            await AssertRefusedAtIngressAsync(fixture.Cs, fixture.Account, $"message:{key}");
        }
        // Commands are operations under the same authorization.
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("stop", "stranger", null) with
        { Address = new("server", "public", null), Kind = "command", CommandName = "stop" }, CancellationToken.None);
        await AssertRefusedAtIngressAsync(fixture.Cs, fixture.Account, "message:stop");
        Assert.Null(await fixture.Inbox.ClaimAsync(CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task CloakToolsAreUnavailableToAUserAndDeniedAtDispatchRegardlessOfCatalog()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, conversation) = await fixture.BindAsync(fixture.Other, "room");
        await ApplyFullVisibilityForFixtureAsync(fixture.Cs, fixture.Other.Id, fixture.Account, null, true, null, DateTime.UtcNow.AddMinutes(1));
        var service = fixture.Factory.Services.GetRequiredService<ICloakToolService>();
        Assert.Equal(CloakToolScope.Bound, await service.ReadScopeAsync(fixture.Other.Id, conversation.Id, CancellationToken.None));
        var claim = new RunWorker.RunClaim(Guid.NewGuid(), fixture.Other.Id, conversation.Id, Guid.NewGuid(), "provider", "test", null, "model", null,
            TimeSpan.FromSeconds(30), AgentId: conversation.AgentId);

        // Demoted with the binding still enabled, as between the role commit and its settlement: a catalog built
        // before this point lists the tool, and dispatch still refuses before anything else happens.
        await fixture.Exec("UPDATE users SET role='User' WHERE id=@id", ("id", fixture.Other.Id));
        Assert.True(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
        foreach (var tool in new[] { "cloak_streams", "cloak_user", "cloak_capture", CloakTools.MusicName })
            await Assert.ThrowsAsync<CloakToolsDeniedException>(() => service.ExecuteAsync(claim, conversation.AgentId, Guid.NewGuid(),
                "/nonexistent", tool, new CloakToolArguments(binding, "user", "camera", "image"), false, false, false, CancellationToken.None));
        Assert.Equal(CloakToolScope.None, await service.ReadScopeAsync(fixture.Other.Id, conversation.Id, CancellationToken.None));
        var tools = await ConversationToolCatalog.ResolveAsync(false, fixture.Cs, fixture.Other.Id, conversation.Id, CancellationToken.None);
        Assert.DoesNotContain(tools, definition => definition.Name.StartsWith("cloak_", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task AConnectionDisableFencesEveryOwnerAndInterruptedCleanupResumesWithoutErasingHistory()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var idle = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fixture.Cs, $"global-idle-{Guid.NewGuid():N}", "Idle"));
        var disabledOwner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fixture.Cs, $"global-disabled-{Guid.NewGuid():N}", "Disabled"));
        try
        {
            var (activeBinding, activeConversation) = await fixture.BindAsync(fixture.Creator, "active");
            var (otherBinding, _) = await fixture.BindAsync(fixture.Other, "other");
            await fixture.BindAsync(idle, "idle");
            var (_, disabledConversation) = await fixture.BindAsync(disabledOwner, "disabled-owner");
            var (run, eventId) = await AdmitTurnAsync(fixture, "active-1", "active");
            await CompleteRunAsync(fixture.Cs, run, fixture.Creator.Id, activeConversation.Id, "unsent");
            var (nextRun, _) = await AdmitTurnAsync(fixture, "active-2", "active");
            var (otherRun, otherEvent) = await AdmitTurnAsync(fixture, "other-1", "other");
            var (disabledRun, disabledEvent) = await AdmitTurnAsync(fixture, "disabled-1", "disabled-owner");
            await CompleteRunAsync(fixture.Cs, disabledRun, disabledOwner.Id, disabledConversation.Id, "unsent too");
            // Replies left unsent by a disabled owner, as their account is disabled.
            await fixture.Exec("UPDATE users SET state='disabled' WHERE id=@id", ("id", disabledOwner.Id));
            var staleContext = fixture.Context(1);
            var historyBefore = await fixture.Scalar<long>("SELECT count(*) FROM messages WHERE conversation_id=@c", ("c", activeConversation.Id));

            await fixture.Exec("UPDATE channel_accounts SET enabled=FALSE, revision=revision+1 WHERE id=@id", ("id", fixture.Account));

            // The fence covers every owner in that commit, before any cleanup.
            Assert.Equal(2L, await fixture.Scalar<long>("SELECT connection_generation FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
            Assert.Null(await fixture.Outbox.ClaimAsync(CancellationToken.None));
            await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("while-disabled", "allowed", "hello") with
            { Address = new("server", "active", null) }, CancellationToken.None);
            Assert.Equal("connection_fenced", await ReceiptDispositionAsync(fixture, "message:while-disabled"));
            // One resumable row per affected owner, active, idle or disabled.
            Assert.Equal(4L, await fixture.Scalar<long>("SELECT count(*) FROM channel_connection_maintenance WHERE account_id=@a", ("a", fixture.Account)));

            // Interrupted: a claim whose worker died keeps its row and is not repeated until its lease ends.
            await fixture.Exec("""
                UPDATE channel_connection_maintenance SET lease_until=clock_timestamp()+interval '1 hour', attempt_count=1
                WHERE account_id=@a AND owner_user_id=@o
                """, ("a", fixture.Account), ("o", fixture.Other.Id));
            await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
            Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_connection_maintenance WHERE account_id=@a", ("a", fixture.Account)));
            Assert.Equal("running", await fixture.Scalar<string>("SELECT CASE WHEN status IN ('queued','running') THEN 'running' ELSE status END FROM runs WHERE id=@id", ("id", otherRun)));
            await fixture.Exec("UPDATE channel_connection_maintenance SET lease_until=clock_timestamp()-interval '1 second' WHERE account_id=@a", ("a", fixture.Account));
            await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
            Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_connection_maintenance WHERE account_id=@a", ("a", fixture.Account)));

            // Everything settled across owners: unsent delivery failed, admitted work cancelled.
            Assert.Equal("failed", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE source_event_id=@id", ("id", eventId)));
            Assert.Equal("failed", await fixture.Scalar<string>("SELECT status FROM channel_outbox WHERE source_event_id=@id", ("id", disabledEvent)));
            Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", nextRun)));
            Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", otherRun)));
            // No broad cascade: history, receipts and each binding remain, with no reroute.
            Assert.Equal(historyBefore, await fixture.Scalar<long>("SELECT count(*) FROM messages WHERE conversation_id=@c", ("c", activeConversation.Id)));
            Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE id=@id", ("id", otherEvent)));
            Assert.Equal(fixture.Other.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_event_receipts WHERE id=@id", ("id", otherEvent)));
            Assert.True(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", otherBinding)));
            // A disabled account was settled without being reactivated.
            Assert.Equal("disabled", await fixture.Scalar<string>("SELECT state FROM users WHERE id=@id", ("id", disabledOwner.Id)));

            // Re-enabled: unsent work stays settled, a stale callback from before the fence stays rejected, new
            // events under the current connection generation route as configured.
            await fixture.Exec("UPDATE channel_accounts SET enabled=TRUE, revision=revision+1 WHERE id=@id", ("id", fixture.Account));
            Assert.Null(await fixture.Outbox.ClaimAsync(CancellationToken.None));
            await fixture.Inbox.ReceiveAsync(staleContext, Envelope("stale-callback", "allowed", "late") with
            { Address = new("server", "active", null) }, CancellationToken.None);
            Assert.Equal("connection_fenced", await ReceiptDispositionAsync(fixture, "message:stale-callback"));
            await fixture.Inbox.ReceiveAsync(fixture.Context(2), Envelope("new-after", "allowed", "new") with
            { Address = new("server", "active", null) }, CancellationToken.None);
            Assert.Equal("admitted", await ReceiptDispositionAsync(fixture, "message:new-after"));
            Assert.Equal(activeBinding, await fixture.Scalar<Guid>("SELECT binding_id FROM channel_inbound_events WHERE event_key='message:new-after' AND account_id=@a", ("a", fixture.Account)));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.Cs, idle.Id, disabledOwner.Id); }
    }

    [PostgreSqlFact]
    public async Task ConnectionDeletionAndIdentityChangeSuspendEveryOwnersBindingsWithoutARoute()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (creatorBinding, _) = await fixture.BindAsync(fixture.Creator, "creator-room");
        var (otherBinding, _) = await fixture.BindAsync(fixture.Other, "other-room");
        var (run, eventId) = await AdmitTurnAsync(fixture, "work", "other-room");

        // A different authenticated identity: native addresses no longer prove the same destinations.
        await fixture.Exec("UPDATE channel_accounts SET native_identity='another-bot', revision=revision+1 WHERE id=@id", ("id", fixture.Account));
        Assert.Equal(2L, await fixture.Scalar<long>("SELECT connection_generation FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
        await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
        foreach (var binding in new[] { creatorBinding, otherBinding })
        {
            Assert.False(await fixture.Scalar<bool>("SELECT enabled FROM channel_bindings WHERE id=@id", ("id", binding)));
            Assert.Equal("connection_identity_changed", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
        }
        Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", run)));

        // The first identity an empty row reports is recorded without any fence.
        await fixture.Exec("UPDATE channel_bindings SET enabled=TRUE, suspended_reason=NULL");
        await fixture.Exec("UPDATE channel_accounts SET native_identity=NULL WHERE id=@id", ("id", fixture.Account));
        await CloakRuntimeHost.WriteStatusAsync(fixture.Cs, fixture.Context(), "ready", "first-bot", "bot", null, CancellationToken.None);
        Assert.Equal("first-bot", await fixture.Scalar<string>("SELECT native_identity FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
        Assert.Equal(2L, await fixture.Scalar<long>("SELECT connection_generation FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
        // A different one reported by the bridge reconciles, through the same path.
        await CloakRuntimeHost.WriteStatusAsync(fixture.Cs, fixture.Context(), "ready", "second-bot", "bot", null, CancellationToken.None);
        Assert.Equal(3L, await fixture.Scalar<long>("SELECT connection_generation FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
        await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
        Assert.Equal("connection_identity_changed", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", otherBinding)));

        // Deleted: the row remains as a tombstone without secrets, private bindings and history remain.
        await fixture.Exec("UPDATE channel_bindings SET enabled=TRUE, suspended_reason=NULL");
        await fixture.Exec("""
            UPDATE channel_accounts SET retired_at=clock_timestamp(), enabled=FALSE, configuration='{}'::jsonb,
                authentication_state='unconfigured', authentication_display_name=NULL, revision=revision+1 WHERE id=@id
            """, ("id", fixture.Account));
        await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
        Assert.Equal("connection_deleted", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", otherBinding)));
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE id=@id", ("id", eventId)));
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_event_receipts WHERE id=@id", ("id", eventId)));
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("after-delete", "allowed", "hello") with
        { Address = new("server", "other-room", null) }, CancellationToken.None);
        Assert.Equal("connection_fenced", await ReceiptDispositionAsync(fixture, "message:after-delete"));
    }

    [PostgreSqlFact]
    public async Task ANewIdentityReachesNoOldBindingBeforeItsSuspensionIsApplied()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");

        // The restarted bridge reports another identity: the generation ends at once, the bindings stay enabled
        // until the lifecycle worker suspends them, and the caller is told so it can wake that worker.
        Assert.True(await CloakRuntimeHost.WriteStatusAsync(fixture.Cs, fixture.Context(), "ready", "replacement-bot", "bot", null, CancellationToken.None));
        Assert.False(await CloakRuntimeHost.WriteStatusAsync(fixture.Cs, fixture.Context(), "ready", "replacement-bot", "bot", null, CancellationToken.None));
        Assert.Equal(2L, await fixture.Scalar<long>("SELECT connection_generation FROM channel_accounts WHERE id=@id", ("id", fixture.Account)));
        Assert.True(await fixture.Scalar<bool>("SELECT enabled FROM channel_routes WHERE binding_id=@id", ("id", binding)));

        // An event the new identity delivers before then, on the new generation, is refused, and no lineage of
        // that route on that generation is current.
        await fixture.Inbox.ReceiveAsync(fixture.Context(2), Envelope("before-suspension", "allowed", "hello") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("connection_fenced", await ReceiptDispositionAsync(fixture, "message:before-suspension"));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", binding)));
        Assert.False(await fixture.Scalar<bool>("SELECT harness_channel_lineage_current(@b, 1, 2)", ("b", binding)));

        // Applied: the binding is suspended for its owner to re-enable, after which new events route again.
        await fixture.Lifecycle.RunConnectionMaintenanceAsync(CancellationToken.None);
        Assert.Equal("connection_identity_changed", await fixture.Scalar<string>("SELECT suspended_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
        await fixture.Exec("UPDATE channel_bindings SET enabled=TRUE, suspended_reason=NULL WHERE id=@id", ("id", binding));
        await fixture.Inbox.ReceiveAsync(fixture.Context(2), Envelope("after-reenable", "allowed", "hello") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        Assert.Equal("admitted", await ReceiptDispositionAsync(fixture, "message:after-reenable"));
    }

    [PostgreSqlFact]
    public async Task KnownSpeakerNamesAreCachedPerRoomOwner()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        await fixture.BindAsync(fixture.Creator, "creator-room");
        await fixture.BindAsync(fixture.Other, "other-room", mode: "voice");
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("named", "allowed", "hi") with
        { Address = new("server", "creator-room", null), NativeUserDisplayName = "Kyle", NativeUserName = "schwi" }, CancellationToken.None);
        var names = fixture.Factory.Services.GetRequiredService<ChannelKnownNames>();

        // The creator's stored name, cached; the other owner's room in the same server reads only its own rows.
        Assert.Equal(("Kyle", "schwi"), await names.ReadAsync(fixture.Creator.Id, fixture.Account, "server", "allowed", CancellationToken.None));
        Assert.Equal((null, null), await names.ReadAsync(fixture.Other.Id, fixture.Account, "server", "allowed", CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task AConnectionObservationIsLoggedOnlyForAnEnabledRouteOfAnEligibleOwner()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "voice-room", mode: "voice");
        var log = fixture.Factory.Services.GetRequiredService<ChannelVoiceActivityLog>();
        Task RecordAsync(string user) => log.RecordAsync(new(null, fixture.Account, "utterance", DateTime.UtcNow, "server",
            "voice-room", user, Detail: new { outcome = "dropped_no_voice_context" }), CancellationToken.None);
        Task<long> CountAsync(string user) => fixture.Scalar<long>(
            "SELECT count(*) FROM channel_voice_activity WHERE account_id=@a AND native_user_id=@u", ("a", fixture.Account), ("u", user));

        await RecordAsync("while-enabled");
        Assert.Equal(1L, await CountAsync("while-enabled"));
        await fixture.Exec("UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", ("id", binding));
        await RecordAsync("while-disabled");
        await fixture.Exec("UPDATE channel_bindings SET enabled=TRUE WHERE id=@id", ("id", binding));
        await fixture.Exec("UPDATE users SET role='User' WHERE id=@id", ("id", fixture.Other.Id));
        await RecordAsync("while-demoted");
        Assert.Equal(0L, await CountAsync("while-disabled"));
        Assert.Equal(0L, await CountAsync("while-demoted"));
    }

    [PostgreSqlFact]
    public async Task SettlingAFencedRunWaitsForItsPersistenceWithoutBlockingThatPersistencesOwnerReferences()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");
        var (run, _) = await AdmitTurnAsync(fixture, "work", "room");
        await fixture.Exec("UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", ("id", binding));

        // Run persistence: the run row locked, then rows whose foreign keys reference the owner (KEY SHARE).
        await using var persistence = new NpgsqlConnection(fixture.Cs);
        await persistence.OpenAsync();
        await using var transaction = await persistence.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("SET LOCAL statement_timeout='20s'; SELECT 1 FROM runs WHERE id=@run FOR UPDATE",
            persistence, transaction))
        {
            setup.Parameters.AddWithValue("run", run);
            await setup.ExecuteScalarAsync();
        }
        await using var pid = new NpgsqlCommand("SELECT pg_backend_pid()", persistence, transaction);
        var persistencePid = (int)(await pid.ExecuteScalarAsync())!;

        // Settlement takes the owner row, then waits for the run.
        var settling = fixture.Lifecycle.SettleOwnerAsync(fixture.Other.Id, CancellationToken.None);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await using var monitor = new NpgsqlConnection(fixture.Cs);
            await monitor.OpenAsync(deadline.Token);
            await using var blocked = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid)))", monitor);
            blocked.Parameters.AddWithValue("pid", persistencePid);
            while (await blocked.ExecuteScalarAsync(deadline.Token) is not true && !settling.IsCompleted)
                await Task.Delay(5, deadline.Token);
        }
        Assert.False(settling.IsCompleted);

        // The persistence's owner reference is not blocked by the settlement's owner lock: no 40P01 either side.
        await using (var reference = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR KEY SHARE", persistence, transaction))
        {
            reference.Parameters.AddWithValue("owner", fixture.Other.Id);
            await reference.ExecuteScalarAsync();
        }
        await transaction.CommitAsync();
        Assert.True(await settling.WaitAsync(TimeSpan.FromSeconds(10)) > 0);
        Assert.Equal("cancelled", await fixture.Scalar<string>("SELECT status FROM runs WHERE id=@id", ("id", run)));
    }

    [PostgreSqlFact]
    public async Task ClosedRouteTombstonesExpireWithChannelHistoryAndNeverHideALiveRoute()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");
        var age = StorageGovernanceStore.MinimumAgeDays;
        await fixture.Exec($"""
            INSERT INTO channel_route_tombstones (binding_id, account_id, last_generation, closed_at)
            SELECT gen_random_uuid(), @account, 1, clock_timestamp() - interval '1 day' FROM generate_series(1, 1001);
            INSERT INTO channel_route_tombstones (binding_id, account_id, last_generation, closed_at)
            SELECT gen_random_uuid(), @account, 1, clock_timestamp() - make_interval(days => {age}, hours => 1) FROM generate_series(1, 3);
            INSERT INTO channel_route_tombstones (binding_id, account_id, last_generation, closed_at)
            VALUES (gen_random_uuid(), @account, 1, clock_timestamp() - make_interval(days => {age - 1}));
            """, ("account", fixture.Account));

        // More closed routes than the listing holds: the live one is still listed, first.
        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync($"/api/channel-accounts/{fixture.Account}/routes");
        var routes = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().ToArray();
        Assert.Equal(1000, routes.Length);
        Assert.Equal((binding, "enabled"), (routes[0].GetProperty("bindingId").GetGuid(), routes[0].GetProperty("status").GetString()));

        // Past the governance floor they go, through the narrow definer; younger ones stay.
        var store = fixture.Factory.Services.GetRequiredService<StorageGovernanceStore>();
        Assert.True(await store.RemoveExpiredChannelReceiptsAsync() >= 3);
        Assert.Equal(0L, await fixture.Scalar<long>(
            "SELECT count(*) FROM channel_route_tombstones WHERE account_id=@a AND closed_at < clock_timestamp() - make_interval(days => @d)",
            ("a", fixture.Account), ("d", age)));
        Assert.Equal(1002L, await fixture.Scalar<long>("SELECT count(*) FROM channel_route_tombstones WHERE account_id=@a", ("a", fixture.Account)));
        Assert.True(await fixture.Scalar<bool>("""
            SELECT p.prosecdef AND array_to_string(p.proconfig, ',') LIKE 'search_path=%'
               AND NOT EXISTS (SELECT 1 FROM aclexplode(p.proacl) acl WHERE acl.grantee = 0)
            FROM pg_proc p WHERE p.proname='harness_prune_channel_route_tombstones' AND p.pronamespace=current_schema()::regnamespace
            """));
    }

    [PostgreSqlFact]
    public async Task TheProjectionHasNoPrivateContentAndOnlyItsBindingWritesIt()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Other, "room");
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", binding)));

        // Transactionally maintained: a rolled-back re-address leaves it alone, and each change is one generation.
        await using (var ownerDb = await OwnerDb.BeginAsync(fixture.Cs, fixture.Other.Id, CancellationToken.None))
        {
            await using var move = new NpgsqlCommand("UPDATE channel_bindings SET native_conversation_id='moved' WHERE id=@id", ownerDb.Connection, ownerDb.Transaction);
            move.Parameters.AddWithValue("id", binding);
            await move.ExecuteNonQueryAsync();
        }
        Assert.Equal("room", await fixture.Scalar<string>("SELECT native_conversation_id FROM channel_routes WHERE binding_id=@id", ("id", binding)));
        await using (var ownerDb = await OwnerDb.BeginAsync(fixture.Cs, fixture.Other.Id, CancellationToken.None))
        {
            await using var move = new NpgsqlCommand("UPDATE channel_bindings SET native_conversation_id='moved', native_available=native_available WHERE id=@id", ownerDb.Connection, ownerDb.Transaction);
            move.Parameters.AddWithValue("id", binding);
            await move.ExecuteNonQueryAsync();
            await ownerDb.CommitAsync(CancellationToken.None);
        }
        Assert.Equal("moved", await fixture.Scalar<string>("SELECT native_conversation_id FROM channel_routes WHERE binding_id=@id", ("id", binding)));
        Assert.Equal(2L, await fixture.Scalar<long>("SELECT generation FROM channel_routes WHERE binding_id=@id", ("id", binding)));

        // An owner can never be swapped on the private row, and the serving role cannot write the projection.
        await Assert.ThrowsAsync<PostgresException>(() => fixture.Exec("UPDATE channel_bindings SET owner_user_id=@o WHERE id=@id", ("o", fixture.Creator.Id), ("id", binding)));
        await using var system = await SystemDb.OpenAsync(fixture.Cs, CancellationToken.None);
        foreach (var statement in new[] {
            "UPDATE channel_routes SET owner_user_id=owner_user_id", "DELETE FROM channel_routes",
            "UPDATE channel_event_receipts SET owner_user_id=NULL" })
        {
            await using var command = new NpgsqlCommand(statement, system);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        // Classification: the global rows have no RLS, the private content does, under the owner.
        foreach (var table in new[] { "channel_routes", "channel_event_receipts", "channel_route_tombstones", "channel_topology_events",
            "channel_accounts", "channel_account_runtime", "channel_native_scope_permissions", "channel_connection_maintenance" })
        {
            Assert.Contains(table, RowLevelSecurity.UnprotectedTables);
            Assert.False(await fixture.Scalar<bool>("SELECT relrowsecurity FROM pg_class WHERE oid=@t::regclass", ("t", table)));
            Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM pg_attribute WHERE attrelid=@t::regclass AND attname='content' AND NOT attisdropped", ("t", table)));
        }
        foreach (var table in new[] { "channel_inbound_events", "channel_message_mutations", "channel_outbox", "channel_bindings" })
        {
            Assert.Contains(table, RowLevelSecurity.OwnerColumnTables);
            Assert.True(await fixture.Scalar<bool>("SELECT relrowsecurity FROM pg_class WHERE oid=@t::regclass", ("t", table)));
        }
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM pg_attribute WHERE attrelid='channel_accounts'::regclass AND attname='owner_user_id' AND NOT attisdropped"));
    }

    [PostgreSqlFact]
    public async Task AnEditFollowsItsOriginalReceiptNeverWhoeverHoldsTheAddressNow()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (binding, _) = await fixture.BindAsync(fixture.Creator, "room");
        await fixture.Inbox.ReceiveAsync(fixture.Context(), Envelope("original", "allowed", "first text") with
        { Address = new("server", "room", null) }, CancellationToken.None);
        var mutations = fixture.Factory.Services.GetRequiredService<ChannelMessageMutationService>();

        // Applied under the original owner while the route is current.
        await mutations.ReceiveAsync(fixture.Context(), new("edit:1", "edit", "original", "server", "room", "edited text"), CancellationToken.None);
        Assert.Equal("edited text", await fixture.Scalar<string>("SELECT content FROM channel_inbound_events WHERE event_key='message:original' AND account_id=@a", ("a", fixture.Account)));

        // An edit with no admitted original leaves only its receipt.
        await mutations.ReceiveAsync(fixture.Context(), new("edit:ghost", "edit", "never-seen", "server", "room", "secret"), CancellationToken.None);
        Assert.Equal("source_not_found", await fixture.Scalar<string>("SELECT disposition FROM channel_event_receipts WHERE stream='mutation' AND event_key='edit:ghost' AND account_id=@a", ("a", fixture.Account)));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_message_mutations WHERE event_key='edit:ghost' AND account_id=@a", ("a", fixture.Account)));

        // After a rebind to someone else it cannot revive the original or reach the new owner.
        await fixture.Exec("DELETE FROM channel_bindings WHERE id=@id", ("id", binding));
        var (rebound, _) = await fixture.BindAsync(fixture.Other, "room");
        await mutations.ReceiveAsync(fixture.Context(), new("edit:2", "edit", "original", "server", "room", "too late"), CancellationToken.None);
        Assert.Equal(fixture.Creator.Id, await fixture.Scalar<Guid>("SELECT owner_user_id FROM channel_message_mutations WHERE event_key='edit:2' AND account_id=@a", ("a", fixture.Account)));
        Assert.Equal("route_fenced", await fixture.Scalar<string>("SELECT disposition FROM channel_message_mutations WHERE event_key='edit:2' AND account_id=@a", ("a", fixture.Account)));
        Assert.Equal("edited text", await fixture.Scalar<string>("SELECT content FROM channel_inbound_events WHERE event_key='message:original' AND account_id=@a", ("a", fixture.Account)));
        Assert.Equal(0L, await fixture.Scalar<long>("SELECT count(*) FROM channel_inbound_events WHERE binding_id=@b", ("b", rebound)));
    }

    [PostgreSqlFact]
    public async Task OneTopologyAndOneScopeFactReachEveryOwnersBindingsOnTheConnection()
    {
        await using var fixture = await GlobalConnection.CreateAsync();
        var (creatorBinding, _) = await fixture.BindAsync(fixture.Creator, "creator-room");
        var (otherBinding, _) = await fixture.BindAsync(fixture.Other, "other-room");
        var at = DateTime.UtcNow.AddMinutes(1);

        await ChannelNativeAvailability.ApplyScopePermissionObservationAsync(fixture.Cs, fixture.Account, "server", false, at, CancellationToken.None);
        foreach (var binding in new[] { creatorBinding, otherBinding })
            Assert.Equal("view_permission_missing", await fixture.Scalar<string>("SELECT native_availability_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
        await ChannelNativeAvailability.ApplyScopePermissionObservationAsync(fixture.Cs, fixture.Account, "server", true, at.AddSeconds(1), CancellationToken.None);

        var topology = fixture.Factory.Services.GetRequiredService<ChannelTopologyStore>();
        await topology.ReceiveAsync(fixture.Context(), new("topology:scope", "scope_unavailable", "server", null, null, null, at.AddSeconds(2)), CancellationToken.None);
        // Delivered twice: its own row is the receipt.
        await topology.ReceiveAsync(fixture.Context(), new("topology:scope", "scope_unavailable", "server", null, null, null, at.AddSeconds(2)), CancellationToken.None);
        Assert.Equal(1L, await fixture.Scalar<long>("SELECT count(*) FROM channel_topology_events WHERE account_id=@a", ("a", fixture.Account)));
        await topology.ApplyAsync(await ClaimTopologyAsync(topology, fixture.Account), CancellationToken.None);
        foreach (var binding in new[] { creatorBinding, otherBinding })
            Assert.Equal("scope_unavailable", await fixture.Scalar<string>("SELECT native_availability_reason FROM channel_bindings WHERE id=@id", ("id", binding)));
    }

    [PostgreSqlFact]
    public async Task ConversionKeepsIdsAndRefusesAmbiguousMultiOwnerConnectionsWithoutMerging()
    {
        var root = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"channel_conversion_{Guid.NewGuid():N}";
        var scoped = new NpgsqlConnectionStringBuilder(root) { SearchPath = schema }.ConnectionString;
        await Execute(root, $"CREATE SCHEMA \"{schema}\"");
        try
        {
            var (ownerA, ownerB, accountA, accountB) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await Execute(scoped, """
                CREATE TABLE users (id uuid PRIMARY KEY);
                CREATE TABLE channel_accounts (id uuid PRIMARY KEY, owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
                    type text NOT NULL, configuration jsonb NOT NULL DEFAULT '{}', authentication_state text NOT NULL,
                    authentication_display_name text, enabled boolean NOT NULL DEFAULT FALSE, UNIQUE (id, owner_user_id));
                CREATE TABLE channel_account_runtime (account_id uuid NOT NULL, owner_user_id uuid NOT NULL, bot_id text,
                    PRIMARY KEY (account_id, owner_user_id),
                    FOREIGN KEY (account_id, owner_user_id) REFERENCES channel_accounts (id, owner_user_id) ON DELETE CASCADE);
                CREATE TABLE channel_native_scope_permissions (owner_user_id uuid NOT NULL, account_id uuid NOT NULL, native_scope_id text NOT NULL,
                    view_text boolean NOT NULL, CONSTRAINT channel_native_scope_permissions_pkey PRIMARY KEY (owner_user_id, account_id, native_scope_id),
                    CONSTRAINT channel_native_scope_permissions_account_fkey FOREIGN KEY (account_id, owner_user_id) REFERENCES channel_accounts (id, owner_user_id) ON DELETE CASCADE);
                CREATE TABLE channel_bindings (id uuid PRIMARY KEY, owner_user_id uuid NOT NULL, account_id uuid NOT NULL,
                    FOREIGN KEY (account_id, owner_user_id) REFERENCES channel_accounts (id, owner_user_id) ON DELETE CASCADE);
                INSERT INTO users VALUES (@a), (@b);
                INSERT INTO channel_accounts (id, owner_user_id, type, authentication_state) VALUES (@account_a, @a, 'cloak', 'authenticated'), (@account_b, @b, 'cloak', 'authenticated');
                INSERT INTO channel_account_runtime VALUES (@account_a, @a, 'same-bot'), (@account_b, @b, 'same-bot');
                INSERT INTO channel_native_scope_permissions VALUES (@a, @account_a, 'scope', TRUE);
                INSERT INTO channel_bindings VALUES (gen_random_uuid(), @a, @account_a);
                """, ("a", ownerA), ("b", ownerB), ("account_a", accountA), ("account_b", accountB));

            // One bot authenticated by two owners cannot be one configuration: refuse, naming both, change nothing.
            var refused = await Assert.ThrowsAsync<PostgresException>(() => Execute(scoped, ChannelRouteSchema.OwnerConversionSql));
            Assert.Contains(accountA.ToString(), refused.MessageText);
            Assert.Contains(accountB.ToString(), refused.MessageText);
            Assert.Equal(1L, await ScalarOf<long>(scoped, "SELECT count(*) FROM pg_attribute WHERE attrelid='channel_accounts'::regclass AND attname='owner_user_id'"));

            // Indistinguishable without any reported identity: refused the same way.
            await Execute(scoped, """
                UPDATE channel_account_runtime SET bot_id=NULL;
                UPDATE channel_accounts SET authentication_display_name='Same display';
                """);
            await Assert.ThrowsAsync<PostgresException>(() => Execute(scoped, ChannelRouteSchema.OwnerConversionSql));

            // Resolved by the operator: IDs, state namespace and the creator's audit attribute are kept.
            await Execute(scoped, """
                UPDATE channel_accounts SET authentication_display_name=NULL;
                UPDATE channel_account_runtime SET bot_id='bot-a' WHERE account_id=@account;
                """, ("account", accountA));
            await Execute(scoped, ChannelRouteSchema.OwnerConversionSql);
            Assert.Equal(ownerA, await ScalarOf<Guid>(scoped, "SELECT state_namespace FROM channel_accounts WHERE id=@id", ("id", accountA)));
            Assert.Equal(ownerB, await ScalarOf<Guid>(scoped, "SELECT created_by_user_id FROM channel_accounts WHERE id=@id", ("id", accountB)));
            Assert.Equal("bot-a", await ScalarOf<string>(scoped, "SELECT native_identity FROM channel_accounts WHERE id=@id", ("id", accountA)));
            Assert.Equal(2L, await ScalarOf<long>(scoped, "SELECT count(*) FROM channel_accounts"));
            Assert.Equal(0L, await ScalarOf<long>(scoped, """
                SELECT count(*) FROM pg_attribute WHERE attname='owner_user_id' AND NOT attisdropped
                  AND attrelid IN ('channel_accounts'::regclass, 'channel_account_runtime'::regclass, 'channel_native_scope_permissions'::regclass)
                """));
            Assert.Equal(1L, await ScalarOf<long>(scoped, "SELECT count(*) FROM channel_native_scope_permissions WHERE account_id=@id", ("id", accountA)));
            // Global connections survive a creator's deletion, and repeating the conversion changes nothing.
            await Execute(scoped, "DELETE FROM channel_bindings; DELETE FROM users WHERE id=@a", ("a", ownerA));
            Assert.Equal(2L, await ScalarOf<long>(scoped, "SELECT count(*) FROM channel_accounts"));
            Assert.Equal(0L, await ScalarOf<long>(scoped, "SELECT count(*) FROM channel_accounts WHERE id=@id AND created_by_user_id IS NOT NULL", ("id", accountA)));
            await Execute(scoped, ChannelRouteSchema.OwnerConversionSql);
        }
        finally { await Execute(root, $"DROP SCHEMA \"{schema}\" CASCADE"); }
    }
}
