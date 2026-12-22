using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    // The bridge's own event path, as its reader delivers events. No process is launched.
    private static Task RaiseCloakEventAsync(CloakRuntimeHost host, ChannelAccountContext account, string json)
    {
        var handler = Assert.IsAssignableFrom<MethodInfo>(typeof(CloakRuntimeHost).GetMethod(
            "HandleEventAsync", BindingFlags.Instance | BindingFlags.NonPublic));
        using var document = JsonDocument.Parse(json);
        return Assert.IsAssignableFrom<Task>(handler.Invoke(host, [account, 1L, document.RootElement.Clone()]));
    }

    // An inert runtime record (revision 1, no process, not ready) for the account, so the host accepts its events. It is
    // removed before the factory is disposed. The host must not be asked to send while it is registered.
    private sealed class InertCloakRuntime : IDisposable
    {
        private readonly IDictionary _running;
        private readonly Guid _account;

        internal InertCloakRuntime(CloakRuntimeHost host, ChannelAccountContext account)
        {
            var type = typeof(CloakRuntimeHost);
            var field = Assert.IsAssignableFrom<FieldInfo>(type.GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic));
            _running = Assert.IsAssignableFrom<IDictionary>(field.GetValue(host));
            var record = Assert.IsAssignableFrom<Type>(type.GetNestedType("RunningAccount", BindingFlags.NonPublic));
            var value = Activator.CreateInstance(record, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, args: [account.Id, 1L, null, account, false, false], culture: null);
            Assert.NotNull(value);
            _account = account.Id;
            _running.Add(_account, value);
        }

        public void Dispose() => _running.Remove(_account);
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelOutboxAccountUnavailablePostgreSqlCases
    {
        // A connection that becomes ready asks once for its bindings' channel names (ChannelBindingNames.BackfillAsync);
        // its transport reconnecting, or a repeated ready, does not ask again. Hosted services do not run here, so the
        // request stays on the signal for the test to take.
        [PostgreSqlFact]
        public async Task AReadyConnectionAsksForItsChannelNamesOnce()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-names-ready-{Guid.NewGuid():N}", "Names on ready"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                var host = factory.Services.GetRequiredService<CloakRuntimeHost>();
                var names = factory.Services.GetRequiredService<ChannelBindingNameBackfillSignal>();
                var account = new ChannelAccountContext(Guid.NewGuid(), owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                // Without a runtime for the account, a ready event asks nothing.
                await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                Assert.Empty(names.TakeConnectedAccounts());
                using (new InertCloakRuntime(host, account))
                {
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                    Assert.Equal(account.Id, Assert.Single(names.TakeConnectedAccounts()));
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"reconnecting"}""");
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                    Assert.Empty(names.TakeConnectedAccounts());
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A Cloak account that is not connected (a bridge restart, a Cloak outage, a network loss) is an outage, not a failed
        // attempt. The reply waits, without using any of its eight attempts however long the outage lasts, and later replies
        // to its address wait behind it. The account's reconnection makes it claimable at once; closing its route ends the wait.
        [PostgreSqlFact]
        public async Task AReplyForADisconnectedAccountWaitsInOrderWithoutAnAttemptUntilItReconnects()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-unavailable-{Guid.NewGuid():N}", "Disconnected account"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var host = factory.Services.GetRequiredService<CloakRuntimeHost>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                foreach (var (message, reply) in new[] { ("offline-first", "first reply"), ("offline-second", "second reply") })
                {
                    await inbox.ReceiveAsync(account, Envelope(message, "allowed", message), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.True(await inbox.FinishWithResponseAsync(receipt, "ignored", "test_reply", reply, CancellationToken.None));
                }

                // Ten refusals, more than the eight attempts a retryable failure has. The host has no runtime for the account.
                Guid? firstId = null;
                for (var refusal = 1; refusal <= 10; refusal++)
                {
                    var item = Require(await outbox.ClaimAsync(CancellationToken.None));
                    firstId ??= item.Id;
                    Assert.Equal(firstId, item.Id);
                    Assert.Equal("first reply", item.Delivery.Content);
                    Assert.Equal(1, item.AttemptNumber);
                    var refused = await host.SendAsync(accountId, item.Delivery, CancellationToken.None);
                    await outbox.CompleteAsync(item, refused, CancellationToken.None);
                    Assert.Equal("queued", await ScalarAsync<string>(connectionString,
                        "SELECT status FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(0, await ScalarAsync<int>(connectionString,
                        "SELECT attempt_count FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.Equal(ChannelSendOutcome.AccountUnavailable, refused.Outcome);
                    Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                        "SELECT count(*) FROM channel_delivery_attempts WHERE outbox_id=@id", item.Id));
                    Assert.Equal(ChannelOutboxStore.AccountUnavailableError, await ScalarAsync<string>(connectionString,
                        "SELECT last_error FROM channel_outbox WHERE id=@id", item.Id));
                    Assert.True(await ScalarAsync<bool>(connectionString, """
                        SELECT available_at > clock_timestamp() + interval '20 seconds' AND lease_until IS NULL
                        FROM channel_outbox WHERE id=@id
                        """, item.Id));
                    // Nothing is claimable: the first reply waits for its delay, and the second, though due, waits behind it.
                    Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                    if (refusal < 10)
                        await ExecuteAsync(connectionString,
                            "UPDATE channel_outbox SET available_at=clock_timestamp() WHERE id=@id", item.Id);
                }

                // The account connects again: the waiting reply is claimable at once, still first and still on attempt 1, and
                // question cards waiting for the account to be retired are woken too.
                var cardWake = factory.Services.GetRequiredService<ChannelMcpElicitationCardWakeSignal>();
                Assert.Empty(cardWake.TakeConnectedAccounts());
                using (new InertCloakRuntime(host, account))
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                Assert.Equal(accountId, Assert.Single(cardWake.TakeConnectedAccounts()));
                var released = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(firstId, released.Id);
                Assert.Equal(1, released.AttemptNumber);
                await outbox.CompleteAsync(released, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-first"), CancellationToken.None);
                Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                    "SELECT outcome FROM channel_delivery_attempts WHERE outbox_id=@id AND attempt_number=1", released.Id));

                // The second reply waits the same way. Disabling the account closes its route: route maintenance fails the
                // reply unsent, and a later reconnection does not bring it back.
                var second = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("second reply", second.Delivery.Content);
                Assert.Equal(1, second.AttemptNumber);
                await outbox.CompleteAsync(second, await host.SendAsync(accountId, second.Delivery, CancellationToken.None),
                    CancellationToken.None);
                Assert.Equal(0, await ScalarAsync<int>(connectionString,
                    "SELECT attempt_count FROM channel_outbox WHERE id=@id", second.Id));
                await ExecuteAsync(connectionString, "UPDATE channel_accounts SET enabled=FALSE WHERE id=@id", accountId);
                await factory.Services.GetRequiredService<ChannelRouteLifecycle>().SettleOwnerAsync(owner.Id, CancellationToken.None);
                await outbox.ReleaseAccountAsync(accountId, CancellationToken.None);
                Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("failed", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", second.Id));
                Assert.Equal("The channel route closed before this reply was sent; it was not sent.", await ScalarAsync<string>(connectionString,
                    "SELECT last_error FROM channel_outbox WHERE id=@id", second.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_delivery_attempts WHERE outbox_id=@id", second.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // A reply waiting behind an earlier one of its address is due but cannot be prepared. The worker's pass must not ask
        // for another pass because of it, or it would run without pause for as long as the earlier reply waits.
        [PostgreSqlFact]
        public async Task AReplyWaitingBehindAnEarlierOneDoesNotWakeTheOutboxAgain()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-idle-{Guid.NewGuid():N}", "Idle outbox"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var wake = factory.Services.GetRequiredService<ChannelTransportWakeSignal>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                foreach (var message in new[] { "idle-first", "idle-second" })
                {
                    await inbox.ReceiveAsync(account, Envelope(message, "allowed", message), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.True(await inbox.FinishWithResponseAsync(receipt, "ignored", "test_reply", message, CancellationToken.None));
                }

                async Task<ChannelOutboxItem?> PassAsync()
                {
                    await outbox.ProjectResponsesAsync(CancellationToken.None);
                    return await outbox.ClaimAsync(CancellationToken.None);
                }

                // The first reply is being sent, then waits for its account: the second is still to be prepared behind it.
                var first = Require(await PassAsync());
                Assert.Equal("idle-first", first.Delivery.Content);
                await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None);
                Assert.Null(await PassAsync());
                Assert.False(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                await outbox.CompleteAsync(first, new(ChannelSendOutcome.AccountUnavailable), CancellationToken.None);
                await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None);
                Assert.Null(await PassAsync());
                Assert.False(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                Assert.True(await ScalarAsync<bool>(connectionString, """
                    SELECT presentation_pending AND available_at <= clock_timestamp()
                    FROM channel_outbox WHERE owner_user_id=@id AND content='idle-second'
                    """, owner.Id));

                // Once the first is sent, the next pass prepares and claims the second.
                await ExecuteAsync(connectionString,
                    "UPDATE channel_outbox SET available_at=clock_timestamp() WHERE id=@id", first.Id);
                await outbox.CompleteAsync(Require(await PassAsync()), new(ChannelSendOutcome.Sent, ExternalMessageId: "native-idle"),
                    CancellationToken.None);
                Assert.Equal("idle-second", Require(await PassAsync()).Delivery.Content);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // Runs go on while an account is disconnected, so an outage could queue replies without limit and deliver them days
        // old. A reply still queued an hour after it was written fails unsent instead, without an attempt, and no longer
        // holds the later replies of its address; one just inside the hour is sent. Reconnecting does not bring it back.
        [PostgreSqlFact]
        public async Task AReplyStillQueuedAnHourAfterItWasWrittenFailsUnsentAndReleasesItsAddress()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-stale-{Guid.NewGuid():N}", "Stale reply"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(), conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var host = factory.Services.GetRequiredService<CloakRuntimeHost>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                foreach (var (message, reply) in new[] { ("stale-first", "first reply"), ("stale-second", "second reply") })
                {
                    await inbox.ReceiveAsync(account, Envelope(message, "allowed", message), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    Assert.True(await inbox.FinishWithResponseAsync(receipt, "ignored", "test_reply", reply, CancellationToken.None));
                }

                // The outage: the first reply waits on the disconnected account; the second waits behind it.
                var waiting = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("first reply", waiting.Delivery.Content);
                await outbox.CompleteAsync(waiting, await host.SendAsync(accountId, waiting.Delivery, CancellationToken.None),
                    CancellationToken.None);
                Assert.Equal("queued", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", waiting.Id));
                var secondId = await ScalarAsync<Guid>(connectionString,
                    "SELECT id FROM channel_outbox WHERE content='second reply' AND owner_user_id=@id", owner.Id);
                // The first was written just over the hour ago, the second just inside it.
                await ExecuteAsync(connectionString, """
                    UPDATE channel_outbox SET created_at=clock_timestamp() - interval '61 minutes', available_at=clock_timestamp()
                    WHERE id=@id
                    """, waiting.Id);
                await ExecuteAsync(connectionString,
                    "UPDATE channel_outbox SET created_at=clock_timestamp() - interval '55 minutes' WHERE id=@id", secondId);

                // The account reconnects: the stale reply fails unsent, and the same claim takes the next one at once.
                using (new InertCloakRuntime(host, account))
                    await RaiseCloakEventAsync(host, account, """{"type":"lifecycle","status":"ready"}""");
                var next = Require(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(secondId, next.Id);
                Assert.Equal("second reply", next.Delivery.Content);
                Assert.Equal(1, next.AttemptNumber);
                Assert.Equal("failed", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", waiting.Id));
                Assert.Equal(ChannelOutboxStore.StaleReplyError, await ScalarAsync<string>(connectionString,
                    "SELECT last_error FROM channel_outbox WHERE id=@id", waiting.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_delivery_attempts WHERE outbox_id=@id", waiting.Id));
                await outbox.CompleteAsync(next, new(ChannelSendOutcome.Sent, ExternalMessageId: "native-second"), CancellationToken.None);
                Assert.Equal("sent", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", secondId));

                // Nothing brings the stale reply back.
                await outbox.ReleaseAccountAsync(accountId, CancellationToken.None);
                Assert.Null(await outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("failed", await ScalarAsync<string>(connectionString,
                    "SELECT status FROM channel_outbox WHERE id=@id", waiting.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
