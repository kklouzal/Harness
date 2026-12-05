using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    public sealed class VoiceSidechatAdmissionPostgreSqlTests
    {
        [PostgreSqlFact]
        public async Task SidechatReplacesTheSelectedVoiceGateAndRecordsItsOwnDecision()
        {
            var token = TestContext.Current.CancellationToken;
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-sidechat-{Guid.NewGuid():N}", "Voice Sidechat"), token);
            try
            {
                var missingModel = new AudienceModelHost(Path.Combine(Path.GetTempPath(), $"missing-audience-{Guid.NewGuid():N}"),
                    1, TimeProvider.System);
                await using var factory = new DatabaseApplicationFactory(connectionString, owner,
                    configureServices: services => services.AddSingleton(missingModel));
                using var client = factory.CreateClient();
                var selected = await PostgresTestSupport.CreateConversation(client);
                var unselected = await PostgresTestSupport.CreateConversation(client);
                var firstContact = await PostgresTestSupport.CreateConversation(client);
                var selectedAccount = Guid.NewGuid();
                var unselectedAccount = Guid.NewGuid();
                var firstContactAccount = Guid.NewGuid();
                var selectedBinding = Guid.NewGuid();
                var unselectedBinding = Guid.NewGuid();
                var firstContactBinding = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, selectedAccount, selectedBinding, selected.AgentId, selected.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                await InsertRoutingAsync(connectionString, owner.Id, unselectedAccount, unselectedBinding, unselected.AgentId, unselected.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                await InsertRoutingAsync(connectionString, owner.Id, firstContactAccount, firstContactBinding, firstContact.AgentId, firstContact.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                await ExecuteAsync(connectionString, """
                    UPDATE agents SET name='Nova' WHERE id=@id;
                    UPDATE channel_bindings SET audience_threshold=0.99 WHERE agent_id=@id;
                    """, selected.AgentId);
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET audience_threshold=0.99 WHERE id=@id", unselectedBinding);
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET audience_threshold=0.99 WHERE id=@id", firstContactBinding);

                const string cold = "Could you please tell me what time the nearby library opens tomorrow morning and whether it has a quiet room available for study sessions?";
                const string unavailable = cold + " I'd appreciate it.";
                const string delayed = cold + " It would help me plan.";
                const string firstContactRevision = "22c9979ce4fbcdc5acdc310c6641c32797eff1aa980b8f7a2db8a8ea23429a48";
                const double firstContactThreshold = 0.1663823351264;
                const int firstContactSpeechMilliseconds = 10_000;
                var nativeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var nativeFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var releaseNative = new ManualResetEventSlim();
                var requests = new ConcurrentQueue<(bool FirstContact, VoiceSidechatRequest Scene)>();
                double Score(VoiceSidechatRequest scene, bool isFirstContact, double threshold)
                {
                    requests.Enqueue((isFirstContact, scene));
                    switch (scene.Utterance)
                    {
                        case unavailable:
                            throw new IOException("Synthetic inference failure.");
                        case delayed:
                            nativeStarted.TrySetResult();
                            try
                            {
                                if (!releaseNative.Wait(TimeSpan.FromSeconds(10), token))
                                    throw new IOException("The synthetic native inference was not released.");
                            }
                            finally { nativeFinished.TrySetResult(); }
                            break;
                    }
                    return threshold;
                }
                var continuationModel = new VoiceSidechatModelSpec(VoiceSidechatPolicy.ModelRevision, VoiceSidechatPolicy.Threshold,
                    () => new FakeSidechatModel(scene => Score(scene, false, VoiceSidechatPolicy.Threshold)));
                var firstContactModel = new VoiceSidechatModelSpec(firstContactRevision, firstContactThreshold,
                    () => new FakeSidechatModel(scene => Score(scene, true, firstContactThreshold)));
                IConfiguration GateConfiguration(bool enableFirstContact, params Guid[] bindings)
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Postgres"] = connectionString,
                        ["Channels:Audience:LiveTimeoutMilliseconds"] = "2000",
                        ["Channels:Sidechat:FirstContactEnabled"] = enableFirstContact ? "true" : "false",
                    };
                    for (var index = 0; index < bindings.Length; index++)
                        settings[$"Channels:Sidechat:BindingIds:{index}"] = bindings[index].ToString("D");
                    return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
                }
                var configuration = GateConfiguration(true, selectedBinding, firstContactBinding);
                var disabledConfiguration = GateConfiguration(false, selectedBinding, firstContactBinding);
                var audienceOnlyConfiguration = GateConfiguration(true);
                // The target speaker and a silent listener are present. Only the target has a receipt.
                var roster = Roster(new FakeVoicePresence { Answer = (_, _) => new HashSet<string> { "allowed", "quiet" } });
                VoiceSidechatAdmission Sidechat(IConfiguration settings) => new(settings, roster, TimeProvider.System,
                    NullLogger<VoiceSidechatAdmission>.Instance, continuationModel, firstContactModel);
                await using var sidechat = Sidechat(configuration);
                await using var sidechatWithoutFirstContact = Sidechat(disabledConfiguration);
                await using var sidechatWithoutBindings = Sidechat(audienceOnlyConfiguration);
                await Task.WhenAll(sidechat.WarmupCompletion, sidechatWithoutFirstContact.WarmupCompletion,
                    sidechatWithoutBindings.WarmupCompletion).WaitAsync(TimeSpan.FromSeconds(5), token);
                var legacy = new FakeAudienceModel { Respond = request => FakeAudienceModel.Answer(request, 0.999, 0.01) };
                ChannelAudienceAdmission Admission(IConfiguration settings, VoiceSidechatAdmission voiceGate,
                    IAudienceLiveModel? audienceModel = null) => new(settings, audienceModel ?? legacy,
                    factory.Services.GetRequiredService<UserNotificationBroadcaster>(), TimeProvider.System,
                    NullLogger<ChannelAudienceAdmission>.Instance, roster, voiceGate);
                var audience = Admission(configuration, sidechat);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateAudienceInboxWorker(factory, inbox, audience);
                var audienceOnly = CreateAudienceInboxWorker(factory, inbox, Admission(audienceOnlyConfiguration, sidechatWithoutBindings));
                // The synthetic audio sequence starts after the route generations created above. Give each event
                // its logical timestamp so process speed cannot accidentally exhaust the continuation window.
                var epoch = DateTime.UtcNow;
                async Task<ChannelInboundReceipt> SayAsync(Guid accountId, string id, string text, int milliseconds, bool overlap,
                    ChannelInboxWorker? processor = null, int? speechMilliseconds = null)
                {
                    var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                        JsonSerializer.SerializeToElement(new { }));
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text) with
                    {
                        ChannelMode = "voice",
                        OccurredAt = epoch.AddMilliseconds(milliseconds),
                        VoiceOthersSpeaking = overlap,
                        VoiceSpeechMilliseconds = speechMilliseconds,
                    }, token);
                    var receipt = Require(await inbox.ClaimAsync(token));
                    Assert.Equal(accountId, receipt.AccountId);
                    Assert.Equal(overlap, receipt.VoiceOthersSpeaking);
                    Assert.Equal(speechMilliseconds, receipt.VoiceSpeechMilliseconds);
                    await (processor ?? worker).ProcessAsync(receipt, token);
                    return receipt;
                }

                var called = await SayAsync(selectedAccount, "named", "Nova, what's the weather?", 0, false);
                Assert.Equal("admitted/-", await Status(connectionString, called.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_voice_sidechat_scores WHERE event_id=@id", called.Id));
                Assert.Empty(requests);
                Assert.Equal(0, legacy.Calls);
                var run = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", called.Id);
                const string playedReply = "The weather is sunny.";
                await CompleteRunAsync(connectionString, run, owner.Id, selected.Id, playedReply);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                            native_scope_id, native_conversation_id, content, status, first_audio_at, completed_at, created_at)
                        SELECT gen_random_uuid(), owner_user_id, account_id, binding_id, id, run_id,
                            native_scope_id, native_conversation_id, @reply, 'played',
                            @at + interval '2 milliseconds', @at + interval '3 milliseconds', @at + interval '1 millisecond'
                        FROM channel_inbound_events WHERE id=@id;
                        """, connection);
                    command.Parameters.AddWithValue("id", called.Id);
                    command.Parameters.AddWithValue("reply", playedReply);
                    command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, epoch);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                }

                var overlapped = await SayAsync(selectedAccount, "overlap", "Maybe elsewhere.", 5, true);
                Assert.Equal("ignored/-", await Status(connectionString, overlapped.Id));
                Assert.Equal("overlap/false/false/-", await Decision(connectionString, overlapped.Id));
                Assert.Empty(requests);

                const string followup = "What about tomorrow?";
                var followed = await SayAsync(selectedAccount, "follow", followup, 7, false);
                Assert.Equal("admitted/sidechat", await Status(connectionString, followed.Id));
                Assert.Equal("scored/true/true/sidechat", await Decision(connectionString, followed.Id));
                Assert.Equal(VoiceSidechatPolicy.ModelRevision, await ScalarAsync<string>(connectionString,
                    "SELECT model_revision FROM channel_voice_sidechat_scores WHERE event_id=@id", followed.Id));
                Assert.Equal(VoiceSidechatPolicy.Threshold, await ScalarAsync<double>(connectionString,
                    "SELECT score FROM channel_voice_sidechat_scores WHERE event_id=@id", followed.Id));
                var request = Assert.Single(requests);
                Assert.False(request.FirstContact);
                Assert.Equal("Nova", request.Scene.Agent);
                Assert.Equal(followup, request.Scene.Utterance);
                var speaker = request.Scene.Speaker;
                Assert.NotEqual("allowed", speaker);
                var history = request.Scene.History;
                Assert.Equal(new[] { "human", "agent", "human" }, history.Select(turn => turn.Role));
                Assert.Equal(playedReply, history[1].Text);
                Assert.Equal(speaker, history[0].Speaker);
                Assert.Equal(speaker, history[2].Speaker);
                Assert.Equal(0, legacy.Calls);

                var preserved = await SayAsync(unselectedAccount, "legacy", "Anyone here?", 8, false);
                Assert.Equal("admitted/audience", await Status(connectionString, preserved.Id));
                Assert.Equal(1, legacy.Calls);
                Assert.Single(requests);
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_voice_sidechat_scores WHERE event_id=@id", preserved.Id));

                var waiting = await SayAsync(selectedAccount, "waiting", "Is it sunny next week too?", 9, false);
                Assert.Equal("received/sidechat", await Status(connectionString, waiting.Id));
                Assert.Equal(2, requests.Count);
                // An earlier claim can record a model decline while an explicit address admitted the
                // turn. That first audit must not override a later committed Sidechat wake on retry.
                await ExecuteAsync(connectionString, """
                    UPDATE channel_voice_sidechat_scores SET admits=FALSE, score=0.01, disposition_detail=NULL WHERE event_id=@id;
                    UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id;
                    """, waiting.Id);
                var followedRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", followed.Id);
                await CompleteRunAsync(connectionString, followedRun, owner.Id, selected.Id, "Sunny tomorrow.");
                var retried = Require(await inbox.ClaimAsync(token));
                Assert.Equal(waiting.Id, retried.Id);
                await audienceOnly.ProcessAsync(retried, token);
                Assert.Equal("admitted/sidechat", await Status(connectionString, waiting.Id));
                Assert.Equal(2, requests.Count);
                Assert.Equal(1, legacy.Calls);

                var audienceWaiting = await SayAsync(selectedAccount, "audience-waiting", "And on Saturday as well?", 10, false, audienceOnly);
                Assert.Equal("received/audience", await Status(connectionString, audienceWaiting.Id));
                Assert.Equal(2, legacy.Calls);
                await ExecuteAsync(connectionString, """
                    DELETE FROM channel_addressee_scores WHERE event_id=@id;
                    UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id;
                    """, audienceWaiting.Id);
                var waitingRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", waiting.Id);
                await CompleteRunAsync(connectionString, waitingRun, owner.Id, selected.Id, "Sunny next week too.");
                var audienceRetried = Require(await inbox.ClaimAsync(token));
                Assert.Equal(audienceWaiting.Id, audienceRetried.Id);
                await worker.ProcessAsync(audienceRetried, token);
                Assert.Equal("admitted/audience", await Status(connectionString, audienceWaiting.Id));
                Assert.Equal(2, requests.Count);
                Assert.Equal(2, legacy.Calls);

                var disabled = await SayAsync(firstContactAccount, "first-contact-disabled", cold, 10, false,
                    CreateAudienceInboxWorker(factory, inbox, Admission(disabledConfiguration, sidechatWithoutFirstContact)),
                    firstContactSpeechMilliseconds);
                Assert.Equal("ignored/-", await Status(connectionString, disabled.Id));
                Assert.Equal("outside_continuation/false/false/-", await Decision(connectionString, disabled.Id));
                Assert.Equal(2, requests.Count);

                var enabled = await SayAsync(firstContactAccount, "first-contact-enabled", cold, 11, false,
                    speechMilliseconds: firstContactSpeechMilliseconds);
                Assert.Equal("admitted/sidechat", await Status(connectionString, enabled.Id));
                Assert.Equal("scored/true/true/sidechat", await Decision(connectionString, enabled.Id));
                Assert.Equal(firstContactRevision, await ScalarAsync<string>(connectionString,
                    "SELECT model_revision FROM channel_voice_sidechat_scores WHERE event_id=@id", enabled.Id));
                Assert.Equal(firstContactThreshold, await ScalarAsync<double>(connectionString,
                    "SELECT score FROM channel_voice_sidechat_scores WHERE event_id=@id", enabled.Id));
                Assert.Equal(3, requests.Count);
                var directRequest = requests.Last();
                Assert.True(directRequest.FirstContact);
                Assert.Equal(cold, directRequest.Scene.Utterance);
                Assert.False(directRequest.Scene.Alone);
                Assert.Single(directRequest.Scene.History, turn => turn.Role == "human");

                var firstContactRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", enabled.Id);
                await CompleteRunAsync(connectionString, firstContactRun, owner.Id, firstContact.Id, "The library opens at nine.");

                var noDuration = await SayAsync(firstContactAccount, "first-contact-no-duration", cold, 12, false);
                Assert.Equal("ignored/-", await Status(connectionString, noDuration.Id));
                Assert.Equal("outside_continuation/false/false/-", await Decision(connectionString, noDuration.Id));
                Assert.Equal(3, requests.Count);

                var failed = await SayAsync(firstContactAccount, "first-contact-unavailable", unavailable, 13, false,
                    speechMilliseconds: firstContactSpeechMilliseconds);
                Assert.Equal("ignored/-", await Status(connectionString, failed.Id));
                Assert.Equal("inference_unavailable/false/false/-", await Decision(connectionString, failed.Id));

                try
                {
                    var expired = await SayAsync(firstContactAccount, "first-contact-delayed", delayed, 14, false,
                        speechMilliseconds: firstContactSpeechMilliseconds)
                        .WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(nativeStarted.Task.IsCompletedSuccessfully);
                    Assert.False(nativeFinished.Task.IsCompleted);
                    Assert.Equal("ignored/-", await Status(connectionString, expired.Id));
                    Assert.Equal("timeout/false/false/-", await Decision(connectionString, expired.Id));
                }
                finally { releaseNative.Set(); }
                await nativeFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

                var (model, error) = missingModel.Get();
                Assert.Null(model);
                Assert.StartsWith("model_unavailable:", error, StringComparison.Ordinal);
                var unavailableAudience = factory.Services.GetRequiredService<IAudienceLiveModel>();
                var recoveryWorker = CreateAudienceInboxWorker(factory, inbox, Admission(configuration, sidechat, unavailableAudience));
                var recoveryStarted = TimeProvider.System.GetTimestamp();
                var attempt = 0;
                ChannelInboundReceipt recovered;
                string recoveryDecision;
                do
                {
                    // The fake can signal completion just before the runner releases its native slot.
                    recovered = await SayAsync(firstContactAccount, $"first-contact-recovered-{attempt}", cold, 15 + attempt, false,
                        recoveryWorker, firstContactSpeechMilliseconds);
                    recoveryDecision = await Decision(connectionString, recovered.Id);
                    if (recoveryDecision != "busy/false/false/-") break;
                    await Task.Delay(TimeSpan.FromMilliseconds(10), token);
                    attempt++;
                } while (TimeProvider.System.GetElapsedTime(recoveryStarted) < TimeSpan.FromSeconds(5));
                Assert.Equal("admitted/sidechat", await Status(connectionString, recovered.Id));
                Assert.Equal("scored/true/true/sidechat", recoveryDecision);
                Assert.Equal(6, requests.Count);
                Assert.Equal(2, legacy.Calls);

                // The legacy shadow row still carries the durable live reason for chatter if its probabilities are unavailable.
                var shadow = factory.Services.GetRequiredService<ChannelAddresseeShadowWorker>();
                await shadow.ScoreBindingAsync(owner.Id, firstContactBinding, token);
                using var chatter = await client.GetAsync($"/api/conversations/{firstContact.Id}/channel-chatter", token);
                chatter.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await chatter.Content.ReadAsStringAsync(token));
                var item = Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray(),
                    candidate => candidate.GetProperty("eventId").GetGuid() == recovered.Id);
                Assert.Equal("admitted", item.GetProperty("state").GetString());
                var score = item.GetProperty("score");
                Assert.StartsWith("model_unavailable:", score.GetProperty("error").GetString(), StringComparison.Ordinal);
                Assert.Equal(JsonValueKind.Null, score.GetProperty("agentProbability").ValueKind);
                Assert.Equal("sidechat", score.GetProperty("decisions").GetProperty("liveReason").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        private sealed class FakeSidechatModel(Func<VoiceSidechatRequest, double> score) : IVoiceSidechatModel
        {
            public double Score(VoiceSidechatRequest request) => score(request);
            public void Dispose() { }
        }

        private static Task<string> Status(string connectionString, Guid id) => ScalarAsync<string>(connectionString,
            "SELECT status || '/' || COALESCE(disposition_detail, '-') FROM channel_inbound_events WHERE id=@id", id);

        private static Task<string> Decision(string connectionString, Guid id) => ScalarAsync<string>(connectionString, """
            SELECT decision || '/' || admits::text || '/' || responded::text || '/' || COALESCE(disposition_detail, '-')
            FROM channel_voice_sidechat_scores WHERE event_id=@id;
            """, id);
    }
}
