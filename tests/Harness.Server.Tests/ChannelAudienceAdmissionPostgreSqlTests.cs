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

    /// <summary>A voice presence source whose answer the test chooses (null: not known), recording the rooms and times asked.</summary>
    private sealed class FakeVoicePresence : IChannelVoicePresence
    {
        internal Func<ChannelVoiceRoom, DateTime, IReadOnlySet<string>?> Answer { get; set; } = (_, _) => null;
        internal List<(ChannelVoiceRoom Room, DateTime At)> Asked { get; } = [];

        public IReadOnlySet<string>? PresentAt(ChannelVoiceRoom room, DateTime at)
        {
            lock (Asked) Asked.Add((room, at));
            return Answer(room, at);
        }
    }

    private static AudienceRoster Roster(IChannelVoicePresence presence, int? crowdedPresent = null) => new(presence,
        new ConfigurationBuilder().AddInMemoryCollection(crowdedPresent is { } limit
            ? [new("Channels:Audience:CrowdedPresent", limit.ToString(System.Globalization.CultureInfo.InvariantCulture))]
            : Array.Empty<KeyValuePair<string, string?>>()).Build());

    private static ChannelAudienceAdmission CreateAudienceAdmission(DatabaseApplicationFactory factory, string connectionString,
        IAudienceLiveModel model, int timeoutMilliseconds = 2_000, AudienceRoster? roster = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["Channels:Audience:LiveTimeoutMilliseconds"] = timeoutMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build(),
        model, factory.Services.GetRequiredService<UserNotificationBroadcaster>(), TimeProvider.System,
        NullLogger<ChannelAudienceAdmission>.Instance, roster ?? factory.Services.GetRequiredService<AudienceRoster>());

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
        public async Task ALiveRowFollowsWhatAdmissionDidAndAnnouncesTheContextItCarried()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-row-{Guid.NewGuid():N}", "Channel audience row"));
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
                    """, conversation.AgentId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var model = new FakeAudienceModel();
                var worker = CreateAudienceInboxWorker(factory, inbox, CreateAudienceAdmission(factory, connectionString, model));
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                async Task<ChannelInboundReceipt> SendAsync(string id, string text)
                {
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text), CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }
                Task<string> Disposition(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", id);
                Task<long> Rows(Guid id) => ScalarAsync<long>(connectionString, "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@id", id);
                Task<string> Row(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT live_decision || '/' || live_reason FROM channel_addressee_scores WHERE event_id=@id", id);

                // Deleted while it was scored (the native delete of a queued message): ignored as deleted, and no row.
                model.Respond = request =>
                {
                    ExecuteAsync(connectionString, """
                        UPDATE channel_inbound_events SET status='ignored', disposition='message_deleted', content=NULL, lease_until=NULL
                        WHERE content='never mind that' AND owner_user_id=@id
                        """, owner.Id).GetAwaiter().GetResult();
                    return FakeAudienceModel.Answer(request, 0.5, 0.1);
                };
                var deleted = await SendAsync("deleted", "never mind that");
                Assert.Equal("ignored/message_deleted", await Disposition(deleted.Id));
                Assert.Equal(0L, await Rows(deleted.Id));
                // The insert itself writes only for the event's current text and turn revision (the shadow worker reads,
                // scores and writes in separate transactions, and the message can change in between).
                model.Respond = request => FakeAudienceModel.Answer(request, 0.5, 0.1);
                var stale = await SendAsync("stale", "hello there");
                await ExecuteAsync(connectionString, "DELETE FROM channel_addressee_scores WHERE event_id=@id", stale.Id);
                async Task<bool> InsertAsync(string text, int revision)
                {
                    var scene = new ShadowScene("text", "Nova", "allowed", text, DateTime.UtcNow, [], [], null);
                    await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner.Id, CancellationToken.None);
                    var written = await ChannelAddresseeShadowWorker.InsertAsync(ownerDb.Connection, owner.Id, bindingId,
                        new("text", "Nova", conversation.Id, null), stale.Id, revision, conversation.Id, scene.At, scene,
                        ChannelAddresseeRequests.Build(scene), null, null, new("ignore", "none", "ignore", null, null), "empty_text",
                        CancellationToken.None);
                    await ownerDb.CommitAsync(CancellationToken.None);
                    return written;
                }
                Assert.False(await InsertAsync("hello again", stale.TurnRevision));
                Assert.False(await InsertAsync("hello there", stale.TurnRevision + 1));
                Assert.Equal(0L, await Rows(stale.Id));
                Assert.True(await InsertAsync("hello there", stale.TurnRevision));
                Assert.Equal(1L, await Rows(stale.Id));

                // Unaddressed, then answered by the threshold, which carries it: the page hears that the carried one changed.
                model.Respond = request => FakeAudienceModel.Answer(request, 0.5, 0.1);
                var chatter = await SendAsync("chatter", "anyone around?");
                Assert.Equal("ignore/none", await Row(chatter.Id));
                using var subscription = factory.Services.GetRequiredService<UserNotificationBroadcaster>().Subscribe(owner.Id)!;
                model.Respond = request => FakeAudienceModel.Answer(request, 0.95, 0.1);
                var answered = await SendAsync("answered", "what time is it there?");
                Assert.Equal("admitted/turn_admitted", await Disposition(answered.Id));
                Assert.Equal(answered.Id, await ScalarAsync<Guid>(connectionString,
                    "SELECT context_event_id FROM channel_inbound_events WHERE id=@id", chatter.Id));
                var changed = new List<Guid>();
                while (subscription.Reader.TryRead(out var item))
                    if (item.Chatter is { } change) changed.Add(change.EventId);
                Assert.Contains(answered.Id, changed);
                Assert.Contains(chatter.Id, changed);

                // Answered by the threshold while the conversation is busy: it waits with its row saying respond. The owner
                // raises the threshold meanwhile; its next claim keeps the recorded decision, so the row and the outcome agree,
                // and the unaddressed message before it, carried only once it is admitted, is announced then.
                model.Respond = request => FakeAudienceModel.Answer(request, 0.5, 0.1);
                var aside = await SendAsync("aside", "brb");
                Assert.Equal("ignore/none", await Row(aside.Id));
                model.Respond = request => FakeAudienceModel.Answer(request, 0.95, 0.1);
                var waiting = await SendAsync("waiting", "and the weather?");
                Assert.Equal("received", await ScalarAsync<string>(connectionString, "SELECT status FROM channel_inbound_events WHERE id=@id", waiting.Id));
                Assert.Equal("respond/audience", await Row(waiting.Id));
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET audience_threshold=0.99 WHERE id=@id", bindingId);
                await CompleteRunAsync(connectionString,
                    await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", answered.Id),
                    owner.Id, conversation.Id, "Noon.");
                await ExecuteAsync(connectionString, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", waiting.Id);
                var calls = model.Calls;
                while (subscription.Reader.TryRead(out _)) { }
                var again = Require(await inbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(waiting.Id, again.Id);
                await worker.ProcessAsync(again, CancellationToken.None);
                Assert.Equal(calls, model.Calls);
                Assert.Equal("admitted/turn_admitted", await Disposition(waiting.Id));
                Assert.Equal("respond/audience", await Row(waiting.Id));
                Assert.Equal(waiting.Id, await ScalarAsync<Guid>(connectionString,
                    "SELECT context_event_id FROM channel_inbound_events WHERE id=@id", aside.Id));
                changed.Clear();
                while (subscription.Reader.TryRead(out var item))
                    if (item.Chatter is { } change) changed.Add(change.EventId);
                Assert.Contains(aside.Id, changed);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task AWaitingAnswerIsDecidedAgainAndAnEditedThresholdAdmissionKeepsItsReason()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-question-{Guid.NewGuid():N}", "Channel audience question"));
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
                    """, conversation.AgentId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var shadow = factory.Services.GetRequiredService<ChannelAddresseeShadowWorker>();
                var model = new FakeAudienceModel();
                var worker = CreateAudienceInboxWorker(factory, inbox, CreateAudienceAdmission(factory, connectionString, model));
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                async Task<ChannelInboundReceipt> ClaimAsync()
                {
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }
                async Task<ChannelInboundReceipt> SendAsync(string id, string text)
                {
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text), CancellationToken.None);
                    return await ClaimAsync();
                }
                Task<string> Event(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition || '/' || COALESCE(disposition_detail, '-') FROM channel_inbound_events WHERE id=@id", id);
                Task<string> Row(Guid id) => ScalarAsync<string>(connectionString,
                    "SELECT concat_ws('/', live_decision, live_reason, legacy_decision) FROM channel_addressee_scores WHERE event_id=@id", id);

                // The agent asks a question, and its conversation is busy (an active run that is not the answer's).
                var ask = await SendAsync("ask", "Nova, ask me something");
                var askRun = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", ask.Id);
                await CompleteRunAsync(connectionString, askRun, owner.Id, conversation.Id, "Which one?");
                await InsertAskUserExecutionAsync(connectionString, askRun, owner.Id, conversation.AgentId, conversation.Id);
                async Task AskWhileBusyAsync() => await ExecuteAsync(connectionString, """
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                        SELECT conversation_id, owner_user_id, run_id, id FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user'
                        ON CONFLICT DO NOTHING;
                    UPDATE runs SET status='running' WHERE id=@id;
                    """, askRun);
                // The question goes (the owner dismisses it in the web, or another answer takes it) and the run ends.
                async Task<ChannelInboundReceipt> AnsweredElsewhereAsync(Guid waiting)
                {
                    await ExecuteAsync(connectionString, """
                        DELETE FROM pending_user_questions WHERE run_id=@id;
                        UPDATE runs SET status='succeeded' WHERE id=@id;
                        """, askRun);
                    await ExecuteAsync(connectionString, "UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id", waiting);
                    var again = await ClaimAsync();
                    Assert.Equal(waiting, again.Id);
                    return again;
                }

                // A message while the question is pending passes as its answer; busy, it waits with its row saying so.
                await AskWhileBusyAsync();
                model.Respond = request => FakeAudienceModel.Answer(request, 0.5, 0.1);
                var late = await SendAsync("late", "sure, the blue one");
                Assert.Equal("received/waiting_for_active_run/-", await Event(late.Id));
                Assert.Equal("respond/always/respond", await Row(late.Id));
                var calls = model.Calls;
                // Its next claim finds no question: decided again (the threshold from its stored score, not scored again),
                // below the threshold it is unaddressed, and the shadow worker rewrites the row that no longer holds.
                await AnsweredElsewhereAsync(late.Id);
                Assert.Equal(calls, model.Calls);
                Assert.Equal("ignored/agent_name_not_present/-", await Event(late.Id));
                await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None);
                Assert.Equal("ignore/none/ignore", await Row(late.Id));

                // Above the threshold too: the pending question is its reason (legacy would also have answered it). Once the
                // question is gone, the stored score admits it by the threshold, which its event records and its row then says.
                await AskWhileBusyAsync();
                model.Respond = request => FakeAudienceModel.Answer(request, 0.95, 0.1);
                var second = await SendAsync("second", "or the green one maybe");
                Assert.Equal("respond/always/respond", await Row(second.Id));
                await AnsweredElsewhereAsync(second.Id);
                Assert.Equal(calls + 1, model.Calls);
                Assert.Equal("admitted/turn_admitted/audience", await Event(second.Id));
                await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None);
                Assert.Equal("respond/audience/ignore", await Row(second.Id));

                // Edited while its run is queued: still admitted (not decided again), so its new score keeps the reason.
                await mutations.ReceiveAsync(account, new ChannelMessageMutationEnvelope(
                    "edit:second-1", "edit", "second", "server", "channel", "or the green one, thinking about it"), CancellationToken.None);
                Assert.Equal("admitted/message_edited/audience", await Event(second.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString, "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@id", second.Id));
                await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None);
                Assert.Equal("respond/audience/ignore", await Row(second.Id));

                // Admitted by the threshold alone while busy: the waiting event says so, so a boundary delivery keeps it.
                var busy = await SendAsync("busy", "and what about the red one");
                Assert.Equal("received/waiting_for_active_run/audience", await Event(busy.Id));
                Assert.Equal("respond/audience/ignore", await Row(busy.Id));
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

        [PostgreSqlFact]
        public async Task AVoiceAnswerToTheAgentsQuestionPassesAndALineOverHerReplyDoesNot()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-reply-{Guid.NewGuid():N}", "Channel audience reply"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId, called, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                async Task SeedAsync(string sql, Guid reply)
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand(sql, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    seed.Parameters.AddWithValue("binding", bindingId);
                    seed.Parameters.AddWithValue("agent", conversation.AgentId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    seed.Parameters.AddWithValue("called", called);
                    seed.Parameters.AddWithValue("run", run);
                    seed.Parameters.AddWithValue("reply", reply);
                    await seed.ExecuteNonQueryAsync();
                }
                // The speaker called Nova; her reply to them, a question, finished playing four seconds ago.
                await SeedAsync("""
                    UPDATE agents SET name='Nova' WHERE id=@agent;
                    UPDATE channel_bindings SET audience_threshold=0.95 WHERE id=@binding;
                    INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                            native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                            disposition, channel_mode, binding_id, conversation_id, occurred_at, created_at)
                        VALUES (@called, @owner, @account, 'c1', 'message', 'group', 'server', 'channel', 'allowed', 'Kyle', 'c1',
                            'Nova, play a song', 'admitted', 'turn_admitted', 'voice', @binding, @conversation,
                            now() - interval '30 seconds', now() - interval '30 seconds');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, channel_origin_event_id)
                        VALUES (@run, @owner, @conversation, 'succeeded', now() - interval '29 seconds', @called);
                    INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                            native_scope_id, native_conversation_id, content, status, first_audio_at, completed_at, created_at)
                        VALUES (@reply, @owner, @account, @binding, @called, @run, 'server', 'channel', 'Which lamp should I dim?',
                            'played', now() - interval '20 seconds', now() - interval '4 seconds', now() - interval '25 seconds');
                    """, Guid.NewGuid());
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var probability = 0.2;
                var model = new FakeAudienceModel { Respond = request => FakeAudienceModel.Answer(request, probability, 0.01) };
                var worker = CreateAudienceInboxWorker(factory, inbox, CreateAudienceAdmission(factory, connectionString, model));
                async Task<string> SendAsync(string id, string text)
                {
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text) with { ChannelMode = "voice" }, CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return await ScalarAsync<string>(connectionString, """
                        SELECT e.status || '/' || s.live_decision || '/' || s.live_reason FROM channel_inbound_events e
                        JOIN channel_addressee_scores s ON s.event_id=e.id WHERE e.id=@id
                        """, receipt.Id);
                }

                // Her question answered within ten seconds, nobody else speaking since: addressed although the model is unsure.
                Assert.Equal("admitted/respond/audience", await SendAsync("a1", "the second one"));
                Assert.Equal(1, model.Calls);

                // A new reply of hers is still playing: a line over it is not for her, however sure the model is.
                await SeedAsync("""
                    WITH next AS (
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, channel_origin_event_id)
                            VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', now() - interval '3 seconds', @called) RETURNING id)
                    INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                            native_scope_id, native_conversation_id, content, status, first_audio_at, created_at)
                        SELECT @reply, @owner, @account, @binding, @called, next.id, 'server', 'channel', 'Here it comes.',
                            'playing', now() - interval '1 second', now() - interval '2 seconds' FROM next;
                    """, Guid.NewGuid());
                probability = 0.999;
                Assert.Equal("ignored/ignore/none", await SendAsync("a2", "oh that is so good"));

                // Its playback was lost (recovery settled it indeterminate, with no completion): it ended then, not at every later line.
                await SeedAsync("""
                    UPDATE channel_voice_outbox SET status='indeterminate', updated_at=now() - interval '1 second'
                    WHERE id=(SELECT id FROM channel_voice_outbox WHERE owner_user_id=@owner AND status='playing');
                    """, Guid.NewGuid());
                // (Admitted, or waiting for the conversation's earlier turn: the score row records the decision either way.)
                Assert.EndsWith("/respond/audience", await SendAsync("a3", "turn the lamp a little warmer"), StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task AVoiceLineOffersOnlyThePeoplePresentAtItsTimeAndACrowdedRoomNeverAdmits()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-audience-roster-{Guid.NewGuid():N}", "Channel audience roster"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                // A regular who spoke three days ago and is gone; Sam, who spoke half a minute ago; Quiet, named only by a text
                // message elsewhere on the account; the bot (its id as the runtime spells it).
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        UPDATE agents SET name='Nova' WHERE id=@agent;
                        UPDATE channel_bindings SET audience_threshold=0.9 WHERE id=@binding;
                        INSERT INTO channel_account_runtime (account_id, status, bot_id) VALUES (@account, 'ready', 'Bot-1');
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                                native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                                disposition, channel_mode, binding_id, occurred_at, created_at)
                            VALUES
                            (gen_random_uuid(), @owner, @account, 'r1', 'message', 'group', 'server', 'channel', 'regular', 'Regular', 'r1',
                                'see you all', 'ignored', 'agent_name_not_present', 'voice', @binding, now() - interval '3 days', now() - interval '3 days'),
                            (gen_random_uuid(), @owner, @account, 's1', 'message', 'group', 'server', 'channel', 'sam', 'Sam', 's1',
                                'that was fun', 'ignored', 'agent_name_not_present', 'voice', @binding, now() - interval '30 seconds', now() - interval '30 seconds'),
                            (gen_random_uuid(), @owner, @account, 'q1', 'message', 'group', 'server', 'lobby', 'quiet', 'Quiet', 'q1',
                                'hi', 'ignored', 'agent_name_not_present', 'text', NULL, now() - interval '1 day', now() - interval '1 day');
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    seed.Parameters.AddWithValue("binding", bindingId);
                    seed.Parameters.AddWithValue("agent", conversation.AgentId);
                    await seed.ExecuteNonQueryAsync();
                }
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var presence = new FakeVoicePresence();
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var room = new ChannelVoiceRoom(accountId, owner.Id, "server", "channel");
                var asked = new List<string>();
                var model = new FakeAudienceModel
                {
                    Respond = request =>
                    {
                        lock (asked) asked.Add(string.Join(",", request.Present.Select(card => card.Label)));
                        return FakeAudienceModel.Answer(request, 0.97, 0.01);
                    },
                };
                async Task<ChannelInboundReceipt> SendAsync(AudienceRoster roster, string id, string text)
                {
                    var worker = CreateAudienceInboxWorker(factory, inbox, CreateAudienceAdmission(factory, connectionString, model, roster: roster));
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text) with { ChannelMode = "voice" }, CancellationToken.None);
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }
                Task<string> Row(Guid id) => ScalarAsync<string>(connectionString, """
                    SELECT concat_ws('/', live_decision, live_reason, roster_source, COALESCE(present_count::text, '-'), active_speakers, crowded::text)
                    FROM channel_addressee_scores WHERE event_id=@id
                    """, id);

                // Present: the speaker, Sam, Quiet, a participant with no name anywhere, and the bot. The regular is not offered.
                presence.Answer = (asking, _) => asking == room ? new HashSet<string> { "allowed", "sam", "quiet", "ghost", "bot1" } : null;
                var line = await SendAsync(Roster(presence), "p1", "what time is it");
                Assert.Equal(["Nova,Sam,Quiet"], asked);
                Assert.Equal("respond/audience/presence/3/1/false", await Row(line.Id));
                Assert.Equal(room, presence.Asked[^1].Room);
                Assert.Equal(await ScalarAsync<DateTime>(connectionString,
                    "SELECT COALESCE(occurred_at, created_at) FROM channel_inbound_events WHERE id=@id", line.Id), presence.Asked[^1].At);
                await CompleteRunAsync(connectionString,
                    await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", line.Id),
                    owner.Id, conversation.Id, "Noon.");

                // More people in the room than the limit: scored and recorded as crowded, left to the name rule.
                var crowded = await SendAsync(Roster(presence, crowdedPresent: 2), "p2", "anyone know a good song");
                Assert.Equal("ignored/agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", crowded.Id));
                Assert.Equal("ignore/none/presence/3/1/true", await Row(crowded.Id));

                // The agent's pronouns, read with its name: a line about her without a "you" is left to the name rule, however
                // sure the model is (without pronouns, every line above had no such check).
                await ExecuteAsync(connectionString, "UPDATE agents SET pronouns='{she,her,hers}' WHERE id=@id", conversation.AgentId);
                var about = await SendAsync(Roster(presence), "p4", "she is so good at this");
                Assert.StartsWith("ignore/none/presence/3/", await Row(about.Id), StringComparison.Ordinal);

                // Presence not known for the line's time: the recent speakers (Sam), never the week's regulars.
                presence.Answer = (_, _) => null;
                asked.Clear();
                var unknown = await SendAsync(Roster(presence), "p3", "so what now");
                Assert.Equal(["Nova,Sam"], asked);
                Assert.StartsWith("respond/audience/recent_speakers/-/1/false", await Row(unknown.Id), StringComparison.Ordinal);

                // The chatter view carries the roster of each score.
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter");
                var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
                    .ToDictionary(item => item.GetProperty("eventId").GetGuid(), item => item.GetProperty("score").GetProperty("roster"));
                Assert.Equal(("presence", 3, 1, true), (items[crowded.Id].GetProperty("source").GetString(), items[crowded.Id].GetProperty("present").GetInt32(),
                    items[crowded.Id].GetProperty("speakers").GetInt32(), items[crowded.Id].GetProperty("crowded").GetBoolean()));
                Assert.Equal(JsonValueKind.Null, items[unknown.Id].GetProperty("present").ValueKind);
                Assert.Equal("recent_speakers", items[unknown.Id].GetProperty("source").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
