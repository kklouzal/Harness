using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A binding's Audience threshold (ChannelAudienceAdmission, docs/channels.md "Audience threshold"): live admission of a
// message the name rule would leave unaddressed.
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>A model whose answers the test chooses: P(agent), and the same probability for every other person.</summary>
    private sealed class FakeAudienceModel : IAudienceLiveModel
    {
        private int _calls;
        internal string? UnavailableReason { get; set; }
        internal Func<AudienceRequest, AudienceAnswer> Respond { get; set; } = request => Answer(request, 0.5, 0.1);
        internal int Calls => Volatile.Read(ref _calls);

        internal static AudienceAnswer Answer(AudienceRequest request, double agent, double others) =>
            new([agent, .. Enumerable.Repeat(others, request.Present.Count - 1)], 0.01, 0.01);

        public string? Unavailable() => UnavailableReason;

        public AudienceAnswer Answer(AudienceRequest request)
        {
            Interlocked.Increment(ref _calls);
            return Respond(request);
        }
    }

    private static ChannelAudienceAdmission CreateAudienceAdmission(DatabaseApplicationFactory factory, string connectionString,
        IAudienceLiveModel model, int timeoutMilliseconds = 2_000) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["Channels:Audience:LiveTimeoutMilliseconds"] = timeoutMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build(),
        model, factory.Services.GetRequiredService<UserNotificationBroadcaster>(), TimeProvider.System,
        NullLogger<ChannelAudienceAdmission>.Instance);

    private static ChannelInboxWorker CreateAudienceInboxWorker(DatabaseApplicationFactory factory, ChannelInboxStore inbox,
        ChannelAudienceAdmission audience) => new(
        inbox,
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
        audienceAdmission: audience);

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelAudienceAdmissionPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task TextAboveTheThresholdForTheAgentIsAnsweredAndEveryOtherOutcomeFallsBackToTheNameRule()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-{Guid.NewGuid():N}", "Channel audience"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    requireAgentName: true, multiUser: true);
                await ExecuteAsync(connectionString, """
                    UPDATE agents SET name='Nova' WHERE id=@id;
                    UPDATE channel_bindings SET audience_threshold=0.9 WHERE agent_id=@id;
                    INSERT INTO channel_allowed_users (id, owner_user_id, binding_id, native_user_id, display_name, enabled)
                        SELECT gen_random_uuid(), owner_user_id, id, 'other', 'Dana', TRUE FROM channel_bindings WHERE agent_id=@id;
                    """, conversation.AgentId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var model = new FakeAudienceModel();
                var audience = CreateAudienceAdmission(factory, connectionString, model, timeoutMilliseconds: 300);
                var worker = CreateAudienceInboxWorker(factory, inbox, audience);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                async Task<ChannelInboundReceipt> SendAsync(string id, string user, string text)
                {
                    await inbox.ReceiveAsync(account, Envelope(id, user, text), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    Assert.False(audience.IsScoring(receipt.Id));
                    return receipt;
                }
                Task<string> Disposition(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", id);
                Task<string> Row(Guid id) => ScalarAsync<string>(connectionString, """
                    SELECT concat_ws('/', live_decision, live_reason, legacy_decision, COALESCE(shadow_decision, '-'),
                        COALESCE(split_part(error, ':', 1), '-'))
                    FROM channel_addressee_scores WHERE event_id=@id
                    """, id);
                Task<long> Rows(Guid id) => ScalarAsync<long>(connectionString, "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@id", id);

                // Below the threshold: left unaddressed, as before, with the score recorded.
                model.Respond = request => FakeAudienceModel.Answer(request, 0.5, 0.1);
                var chatter = await SendAsync("one", "other", "anyone around?");
                Assert.Equal("ignored/agent_name_not_present", await Disposition(chatter.Id));
                Assert.Equal("ignore/none/ignore/ignore/-", await Row(chatter.Id));
                Assert.Equal(1, model.Calls);

                // The agent is the top person at or above the threshold: answered (reason "audience"), with the earlier
                // message carried as context like any addressed one. Legacy (the name anywhere) would not have answered.
                model.Respond = request =>
                {
                    // The request is the shadow worker's: the agent's text card first, then the week's other speakers.
                    Assert.Equal(["Nova", "other"], request.Present.Select(card => card.Label));
                    return FakeAudienceModel.Answer(request, 0.95, 0.1);
                };
                var answered = await SendAsync("two", "allowed", "what time is it there?");
                Assert.Equal("admitted/turn_admitted", await Disposition(answered.Id));
                Assert.Equal("respond/audience/ignore/ignore/-", await Row(answered.Id));
                Assert.Equal(answered.Id, await ScalarAsync<Guid>(connectionString,
                    "SELECT context_event_id FROM channel_inbound_events WHERE id=@id", chatter.Id));
                await CompleteRunAsync(connectionString,
                    await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", answered.Id),
                    owner.Id, conversation.Id, "Noon.");

                // Confident, but for someone else: not answered.
                model.Respond = request => FakeAudienceModel.Answer(request, 0.95, 0.97);
                var forDana = await SendAsync("three", "allowed", "did you see that?");
                Assert.Equal("ignored/agent_name_not_present", await Disposition(forDana.Id));
                Assert.Equal("ignore/none/ignore/ignore/-", await Row(forDana.Id));

                // A name call needs no score: answered by the name rule, left to the shadow worker.
                var calls = model.Calls;
                var named = await SendAsync("four", "allowed", "Nova, thanks");
                Assert.Equal("admitted/turn_admitted", await Disposition(named.Id));
                Assert.Equal(calls, model.Calls);
                Assert.Equal(0L, await Rows(named.Id));
                await CompleteRunAsync(connectionString,
                    await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", named.Id),
                    owner.Id, conversation.Id, "You're welcome.");

                // A failing, missing or late model: the name rule decides at once, and the row says why.
                model.Respond = _ => throw new InvalidOperationException("broken graph");
                var failed = await SendAsync("five", "allowed", "so what now");
                Assert.Equal("ignored/agent_name_not_present", await Disposition(failed.Id));
                Assert.Equal("ignore/none/ignore/-/inference_failed", await Row(failed.Id));
                model.UnavailableReason = "model_unavailable: the model is not loaded yet";
                var unavailable = await SendAsync("six", "allowed", "hello?");
                Assert.Equal("ignore/none/ignore/-/model_unavailable", await Row(unavailable.Id));
                model.UnavailableReason = null;
                model.Respond = request =>
                {
                    Thread.Sleep(TimeSpan.FromSeconds(3));
                    return FakeAudienceModel.Answer(request, 0.99, 0.01);
                };
                var clock = Stopwatch.StartNew();
                var late = await SendAsync("seven", "allowed", "is it working");
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"The late score held the message for {clock.Elapsed}.");
                Assert.Equal("ignored/agent_name_not_present", await Disposition(late.Id));
                Assert.Equal("ignore/none/ignore/-/timeout", await Row(late.Id));

                // The shadow worker scores what live scoring left (the name call) and never the scored ones again.
                await factory.Services.GetRequiredService<ChannelAddresseeShadowWorker>().ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None);
                Assert.Equal(1L, await Rows(named.Id));
                Assert.Equal("respond/audience/ignore/ignore/-", await Row(answered.Id));
                Assert.Equal("ignore/none/ignore/-/timeout", await Row(late.Id));

                // Without a threshold nothing is scored live: the name rule alone, as before.
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET audience_threshold=NULL WHERE id=@id", bindingId);
                model.Respond = request => FakeAudienceModel.Answer(request, 0.99, 0.01);
                calls = model.Calls;
                var plain = await SendAsync("eight", "allowed", "what time is it");
                Assert.Equal("ignored/agent_name_not_present", await Disposition(plain.Id));
                Assert.Equal(calls, model.Calls);
                Assert.Equal(0L, await Rows(plain.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task AVoiceUtteranceWaitingBehindATurnIsScoredOnItsOwnClaim()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-voice-{Guid.NewGuid():N}", "Channel audience voice"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true, voiceCoalescing: true);
                await ExecuteAsync(connectionString, """
                    UPDATE agents SET name='Nova' WHERE id=@id;
                    UPDATE channel_bindings SET audience_threshold=0.9 WHERE agent_id=@id;
                    """, conversation.AgentId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var model = new FakeAudienceModel { Respond = request => FakeAudienceModel.Answer(request, 0.97, 0.01) };
                var worker = CreateAudienceInboxWorker(factory, inbox, CreateAudienceAdmission(factory, connectionString, model));
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                Task<string> Disposition(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || COALESCE(disposition, '-') FROM channel_inbound_events WHERE id=@id", id);

                // The head calls the agent; the utterance behind it does not. Coalescing leaves that one for its own claim
                // (the name rule alone would have ignored it within the head's transaction).
                await inbox.ReceiveAsync(account, Envelope("v1", "allowed", "Nova, play some music") with { ChannelMode = "voice" },
                    CancellationToken.None);
                await inbox.ReceiveAsync(account, Envelope("v2", "allowed", "something upbeat") with { ChannelMode = "voice" },
                    CancellationToken.None);
                var head = Require(await inbox.ClaimAsync(CancellationToken.None));
                await worker.ProcessAsync(head, CancellationToken.None);
                Assert.Equal("admitted/turn_admitted", await Disposition(head.Id));
                Assert.Equal(0, model.Calls);
                var follow = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal("something upbeat", follow.Content);
                await worker.ProcessAsync(follow, CancellationToken.None);
                Assert.Equal(1, model.Calls);
                Assert.StartsWith("admitted/", await Disposition(follow.Id), StringComparison.Ordinal);
                Assert.Equal("respond/audience", await ScalarAsync<string>(connectionString,
                    "SELECT live_decision || '/' || live_reason FROM channel_addressee_scores WHERE event_id=@id", follow.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
