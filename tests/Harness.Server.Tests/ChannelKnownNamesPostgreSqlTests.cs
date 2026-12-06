using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelKnownNamesPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceRosterNamesUsePriorEvidenceForPresentPeersInTheSameServer()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"voice-roster-names-{Guid.NewGuid():N}", "Voice roster names"), token);
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, account, Guid.NewGuid(), conversation.AgentId, conversation.Id,
                    channelMode: "voice");
                await AddTestRouteAsync(cs, owner.Id, account, "another-server", "channel", allowedUser: "alex");
                await AgeRoutesAsync(cs, account);
                var context = new ChannelAccountContext(account, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var at = DateTime.UtcNow;
                async Task Observe(string id, string user, string label, DateTime occurred,
                    string scope = "server", string? username = null, string mode = "voice")
                {
                    await inbox.ReceiveAsync(context, Envelope(id, user, "A prior observation") with
                    {
                        Address = new(scope, "channel", null),
                        ChannelMode = mode,
                        NativeUserDisplayName = label,
                        NativeUserName = username,
                        OccurredAt = occurred,
                        VoiceOthersSpeaking = mode == "voice" ? false : null
                    }, token);
                }

                await Observe("present", "alex", "Alex", at.AddSeconds(-5), username: "alex-on-call");
                await Observe("elsewhere", "alex", "Wrong nickname", at.AddSeconds(-4), scope: "another-server", mode: "text");
                await Observe("future-audio", "alex", "From future audio", at.AddSeconds(5));
                var longName = new string('A', 67) + " Smith";
                await Observe("long", "long", longName, at.AddSeconds(-3));
                await Observe("outside", "away", "Away", at.AddSeconds(-3));
                await Observe("bot", "b-ot", "Bot", at.AddSeconds(-2));
                await Observe("same-person", "allowed", "Focal Speaker", at.AddSeconds(-1));
                await Observe("target", "allowed", "Focal Speaker", at);
                var eventId = await ScalarAsync<Guid>(cs,
                    "SELECT id FROM channel_inbound_events WHERE account_id=@id AND event_key='message:target'", account);
                await Observe("late-receipt", "alex", "Arrived too late", at.AddSeconds(-2));
                var receipt = new ChannelInboundReceipt(eventId, owner.Id, account, "message:target", "message", "group",
                    new("server", "channel", null), "allowed", null, "target", null, "Could you check?", at, "voice",
                    null, [], [], 1, 0);
                var present = new HashSet<string>(StringComparer.Ordinal) { "alex", "b-ot", "allowed", "long", "unknown" };
                await using var db = await OwnerDb.ScopeAsync(cs, owner.Id, token);

                var names = await ChannelKnownNames.ReadOtherPeopleAsync(db.Connection, receipt, "BOT", present, at, token);

                Assert.Equal(1L, await ScalarAsync<long>(cs,
                    "SELECT count(*) FROM channel_inbound_events WHERE account_id=@id AND event_key='message:elsewhere'", account));
                Assert.Equal([longName, "Alex", "alex-on-call"], names.Order(StringComparer.Ordinal));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task ANamelessVoiceSpeakerIsNamedFromTheirLatestStoredMessage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"known-names-{Guid.NewGuid():N}", "Known names"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, account, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var names = factory.Services.GetRequiredService<ChannelKnownNames>();
                var context = new ChannelAccountContext(account, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));

                Assert.Equal((null, null), await names.ReadAsync(owner.Id, account, "server", "kyle", CancellationToken.None));

                // Another server's nickname, then this server's: this server wins, and the latest one there.
                await AddTestRouteAsync(connectionString, owner.Id, account, "other-server", "channel", allowedUser: "kyle");
                await inbox.ReceiveAsync(context, Envelope("elsewhere", "kyle", "hi") with
                {
                    Address = new("other-server", "channel", null),
                    NativeUserDisplayName = "Kyle Elsewhere",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("old", "kyle", "hi") with
                {
                    NativeUserDisplayName = "Old Kyle",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("new", "kyle", "hi") with
                {
                    NativeUserDisplayName = "Kyle",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("nameless", "kyle", "hi") with { NativeUserDisplayName = null },
                    CancellationToken.None);

                // A fresh reader (the earlier miss is cached for a while by design).
                var fresh = new ChannelKnownNames(factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                    TimeProvider.System);
                Assert.Equal(("Kyle", "schwi"), await fresh.ReadAsync(owner.Id, account, "server", "kyle", CancellationToken.None));
                Assert.Equal(("Kyle Elsewhere", "schwi"),
                    await fresh.ReadAsync(owner.Id, account, "other-server", "kyle", CancellationToken.None));
                Assert.Equal((null, null), await fresh.ReadAsync(owner.Id, account, "server", "nobody", CancellationToken.None));
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                var hostRetired = factory is null;
                if (factory is not null)
                    try { await factory.DisposeAsync(); hostRetired = true; }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                if (hostRetired)
                    try { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count > 0)
                    throw new AggregateException("Known names test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }
    }
}
