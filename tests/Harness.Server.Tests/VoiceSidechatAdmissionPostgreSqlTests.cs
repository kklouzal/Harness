using System.Collections.Concurrent;
using System.Net.Http.Json;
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
    public sealed partial class VoiceSidechatAdmissionPostgreSqlTests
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
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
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
                    UPDATE channel_bindings SET sidechat_enabled=true WHERE agent_id=@id;
                    """, selected.AgentId);
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET sidechat_enabled=true WHERE id=@id", firstContactBinding);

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
                IConfiguration GateConfiguration(bool enableFirstContact)
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Postgres"] = connectionString,
                        ["Channels:Sidechat:LiveTimeoutMilliseconds"] = "2000",
                        ["Channels:Sidechat:FirstContactEnabled"] = enableFirstContact ? "true" : "false",
                    };
                    return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
                }
                var configuration = GateConfiguration(true);
                var disabledConfiguration = GateConfiguration(false);
                var roster = new ChannelReplyRoster(new FixedVoicePresence(), configuration);
                VoiceSidechatAdmission Sidechat(IConfiguration settings) => new(settings, roster, TimeProvider.System,
                    NullLogger<VoiceSidechatAdmission>.Instance, continuationModel, firstContactModel);
                await using var sidechat = Sidechat(configuration);
                await using var sidechatWithoutFirstContact = Sidechat(disabledConfiguration);
                await Task.WhenAll(sidechat.WarmupCompletion, sidechatWithoutFirstContact.WarmupCompletion)
                    .WaitAsync(TimeSpan.FromSeconds(5), token);
                ChannelReplyAdmission Admission(IConfiguration settings, VoiceSidechatAdmission gate) =>
                    new(settings, gate, NullLogger<ChannelReplyAdmission>.Instance);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateReplyInboxWorker(factory, inbox, Admission(configuration, sidechat));
                // The synthetic audio sequence starts after the route generations created above. Give each event
                // its logical timestamp so process speed cannot accidentally exhaust the continuation window.
                var epoch = DateTime.UtcNow;
                async Task<ChannelInboundReceipt> SayAsync(Guid accountId, string id, string text, int milliseconds, bool? overlap,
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
                Assert.Equal("admitted/call", await Status(connectionString, called.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", called.Id));
                Assert.Empty(requests);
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

                // The room roster includes this listener. Ingress kept their name when it declined their turn.
                var selectedContext = new ChannelAccountContext(selectedAccount, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                await inbox.ReceiveAsync(selectedContext, Envelope("roster-name", "quiet", "Previous voice activity") with
                {
                    ChannelMode = "voice",
                    NativeUserDisplayName = "Alex",
                    OccurredAt = epoch.AddMilliseconds(4),
                    VoiceOthersSpeaking = false
                }, token);
                await AssertRefusedAtIngressAsync(connectionString, selectedAccount, "message:roster-name");

                var overlapped = await SayAsync(selectedAccount, "overlap", "Maybe elsewhere.", 5, true);
                Assert.Equal("ignored/none", await Status(connectionString, overlapped.Id));
                Assert.Equal("overlap/false/false/none", await Decision(connectionString, overlapped.Id));
                Assert.Empty(requests);

                const string followup = "What about tomorrow?";
                var followed = await SayAsync(selectedAccount, "follow", followup, 7, false);
                Assert.Equal("admitted/model", await Status(connectionString, followed.Id));
                Assert.Equal("scored/true/true/model", await Decision(connectionString, followed.Id));
                Assert.Equal(VoiceSidechatPolicy.ModelRevision, await ScalarAsync<string>(connectionString,
                    "SELECT model_revision FROM channel_sidechat_scores WHERE event_id=@id", followed.Id));
                Assert.Equal(VoiceSidechatPolicy.Threshold, await ScalarAsync<double>(connectionString,
                    "SELECT score FROM channel_sidechat_scores WHERE event_id=@id", followed.Id));
                var request = Assert.Single(requests);
                Assert.False(request.FirstContact);
                Assert.Equal("Nova", request.Scene.Agent);
                Assert.Equal(followup, request.Scene.Utterance);
                Assert.Equal(["Alex"], request.Scene.OtherPeople);
                var speaker = request.Scene.Speaker;
                Assert.NotEqual("allowed", speaker);
                var history = request.Scene.History;
                Assert.Equal(new[] { "human", "agent", "human" }, history.Select(turn => turn.Role));
                Assert.Equal(playedReply, history[1].Text);
                Assert.Equal(speaker, history[0].Speaker);
                Assert.Equal(speaker, history[2].Speaker);

                var preserved = await SayAsync(unselectedAccount, "unselected", "Anyone here?", 8, false);
                Assert.Equal("ignored/none", await Status(connectionString, preserved.Id));
                Assert.Single(requests);
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", preserved.Id));

                var waiting = await SayAsync(selectedAccount, "waiting", "Is it sunny next week too?", 9, false);
                Assert.Equal("received/model", await Status(connectionString, waiting.Id));
                Assert.Equal(2, requests.Count);
                // An earlier claim can record a model decline while an explicit address admitted the
                // turn. That first audit must not override a later committed Sidechat wake on retry.
                await ExecuteAsync(connectionString, """
                    UPDATE channel_sidechat_scores SET admits=FALSE, score=0.01, disposition_detail=NULL WHERE event_id=@id;
                    UPDATE channel_inbound_events SET available_at=clock_timestamp() WHERE id=@id;
                    """, waiting.Id);
                var followedRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", followed.Id);
                await CompleteRunAsync(connectionString, followedRun, owner.Id, selected.Id, "Sunny tomorrow.");
                var retried = Require(await inbox.ClaimAsync(token));
                Assert.Equal(waiting.Id, retried.Id);
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET sidechat_enabled=false WHERE id=@id", selectedBinding);
                await worker.ProcessAsync(retried, token);
                Assert.Equal("admitted/model", await Status(connectionString, waiting.Id));
                Assert.Equal(2, requests.Count);

                // Give the two prior turns distinct times so the model history follows the spoken order.
                var disabled = await SayAsync(firstContactAccount, "first-contact-disabled", cold, 9, false,
                    CreateReplyInboxWorker(factory, inbox, Admission(disabledConfiguration, sidechatWithoutFirstContact)),
                    firstContactSpeechMilliseconds);
                Assert.Equal("ignored/none", await Status(connectionString, disabled.Id));
                Assert.Equal("outside_continuation/false/false/none", await Decision(connectionString, disabled.Id));
                Assert.Equal(2, requests.Count);

                const string unverifiedText = cold + " Specifically for tomorrow.";
                var unverified = await SayAsync(firstContactAccount, "first-contact-missing-overlap", unverifiedText, 10, null,
                    speechMilliseconds: firstContactSpeechMilliseconds);
                Assert.Equal("ignored/none", await Status(connectionString, unverified.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", unverified.Id));
                Assert.Equal(2, requests.Count);

                var enabled = await SayAsync(firstContactAccount, "first-contact-enabled", cold, 11, false,
                    speechMilliseconds: firstContactSpeechMilliseconds);
                Assert.Equal("admitted/model", await Status(connectionString, enabled.Id));
                Assert.Equal("scored/true/true/model", await Decision(connectionString, enabled.Id));
                Assert.Equal(firstContactRevision, await ScalarAsync<string>(connectionString,
                    "SELECT model_revision FROM channel_sidechat_scores WHERE event_id=@id", enabled.Id));
                Assert.Equal(firstContactThreshold, await ScalarAsync<double>(connectionString,
                    "SELECT score FROM channel_sidechat_scores WHERE event_id=@id", enabled.Id));
                Assert.Equal(3, requests.Count);
                var directRequest = requests.Last();
                Assert.True(directRequest.FirstContact);
                Assert.Equal(cold, directRequest.Scene.Utterance);
                Assert.False(directRequest.Scene.Alone);
                // Missing overlap blocks a live score for that turn, but it remains valid prior human context.
                Assert.Equal([cold, unverifiedText], directRequest.Scene.History.Where(turn => turn.Role == "human").Select(turn => turn.Text));

                var firstContactRun = await ScalarAsync<Guid>(connectionString,
                    "SELECT run_id FROM channel_inbound_events WHERE id=@id", enabled.Id);
                await CompleteRunAsync(connectionString, firstContactRun, owner.Id, firstContact.Id, "The library opens at nine.");

                var noDuration = await SayAsync(firstContactAccount, "first-contact-no-duration", cold, 12, false);
                Assert.Equal("ignored/none", await Status(connectionString, noDuration.Id));
                Assert.Equal("outside_continuation/false/false/none", await Decision(connectionString, noDuration.Id));
                Assert.Equal(3, requests.Count);

                var failed = await SayAsync(firstContactAccount, "first-contact-unavailable", unavailable, 13, false,
                    speechMilliseconds: firstContactSpeechMilliseconds);
                Assert.Equal("ignored/none", await Status(connectionString, failed.Id));
                Assert.Equal("inference_unavailable/false/false/none", await Decision(connectionString, failed.Id));

                try
                {
                    var expired = await SayAsync(firstContactAccount, "first-contact-delayed", delayed, 14, false,
                        speechMilliseconds: firstContactSpeechMilliseconds)
                        .WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.True(nativeStarted.Task.IsCompletedSuccessfully);
                    Assert.False(nativeFinished.Task.IsCompleted);
                    Assert.Equal("ignored/none", await Status(connectionString, expired.Id));
                    Assert.Equal("timeout/false/false/none", await Decision(connectionString, expired.Id));
                }
                finally { releaseNative.Set(); }
                await nativeFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

                var recoveryStarted = TimeProvider.System.GetTimestamp();
                var attempt = 0;
                ChannelInboundReceipt recovered;
                string recoveryDecision;
                do
                {
                    // The fake can signal completion just before the runner releases its native slot.
                    recovered = await SayAsync(firstContactAccount, $"first-contact-recovered-{attempt}", cold, 15 + attempt, false,
                        speechMilliseconds: firstContactSpeechMilliseconds);
                    recoveryDecision = await Decision(connectionString, recovered.Id);
                    if (recoveryDecision != "busy/false/false/none") break;
                    await Task.Delay(TimeSpan.FromMilliseconds(10), token);
                    attempt++;
                } while (TimeProvider.System.GetElapsedTime(recoveryStarted) < TimeSpan.FromSeconds(5));
                Assert.Equal("admitted/model", await Status(connectionString, recovered.Id));
                Assert.Equal("scored/true/true/model", recoveryDecision);
                Assert.Equal(6, requests.Count);

                // Chatter exposes the committed reason and the separately saved model decision.
                using var chatter = await client.GetAsync($"/api/conversations/{firstContact.Id}/channel-chatter", token);
                chatter.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await chatter.Content.ReadAsStringAsync(token));
                var item = Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray(),
                    candidate => candidate.GetProperty("eventId").GetGuid() == recovered.Id);
                Assert.Equal("admitted", item.GetProperty("state").GetString());
                var score = item.GetProperty("score");
                Assert.Equal(firstContactRevision, score.GetProperty("modelRevision").GetString());
                Assert.Equal(firstContactThreshold, score.GetProperty("probability").GetDouble());
                Assert.Equal("model", item.GetProperty("decision").GetProperty("reason").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task TextUsesCausalConversationHistoryAndRequeuesAVerdictAfterRotation()
        {
            var token = TestContext.Current.CancellationToken;
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"text-sidechat-{Guid.NewGuid():N}", "Text Sidechat"), token);
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var original = await PostgresTestSupport.CreateConversation(client);
                using var next = await client.PostAsJsonAsync($"/api/agents/{original.AgentId}/conversations",
                    new { title = "Rotated text conversation" }, token);
                next.EnsureSuccessStatusCode();
                var rotated = (await next.Content.ReadFromJsonAsync<ConversationResponse>(cancellationToken: token))!;
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, original.AgentId, original.Id,
                    requireAgentName: true, multiUser: true);
                await ExecuteAsync(connectionString, "UPDATE agents SET name='Nova' WHERE id=@id", original.AgentId);
                await ExecuteAsync(connectionString, "UPDATE channel_bindings SET sidechat_enabled=true WHERE id=@id", bindingId);

                var seen = new ConcurrentQueue<VoiceSidechatRequest>();
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                const string besideQuestion = "The blue one.";
                var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                    ["Channels:Sidechat:LiveTimeoutMilliseconds"] = "5000",
                }).Build();
                await using var sidechat = new VoiceSidechatAdmission(settings, new ChannelReplyRoster(new FixedVoicePresence(), settings),
                    TimeProvider.System, NullLogger<VoiceSidechatAdmission>.Instance,
                    new(VoiceSidechatPolicy.ModelRevision, VoiceSidechatPolicy.Threshold, () => new FakeSidechatModel(request =>
                    {
                        seen.Enqueue(request);
                        if (!started.TrySetResult())
                            return request.Utterance == besideQuestion ? 0.0 : VoiceSidechatPolicy.Threshold;
                        if (!release.Wait(TimeSpan.FromSeconds(5), token)) throw new IOException("Synthetic scorer was not released.");
                        return VoiceSidechatPolicy.Threshold;
                    })), firstContact: null);
                await sidechat.WarmupCompletion.WaitAsync(TimeSpan.FromSeconds(5), token);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateReplyInboxWorker(factory, inbox,
                    new ChannelReplyAdmission(settings, sidechat, NullLogger<ChannelReplyAdmission>.Instance));
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var at = DateTime.UtcNow;
                const string earlier = "Nova, please start our discussion.";
                await inbox.ReceiveAsync(account, Envelope("text-earlier", "allowed", earlier) with { OccurredAt = at }, token);
                var called = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(called, token);
                Assert.Equal("admitted/call", await Status(connectionString, called.Id));
                Assert.Empty(seen);

                await inbox.ReceiveAsync(account, Envelope("text-model", "allowed", "What do you think about this?") with
                { OccurredAt = at.AddSeconds(1) }, token);
                var target = Require(await inbox.ClaimAsync(token));
                var processing = worker.ProcessAsync(target, token);
                try
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(earlier, Assert.Single(Assert.Single(seen).History).Text);
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync(token);
                    // Replace the destination while leaving the source receipt and route generation intact.
                    await using var command = new NpgsqlCommand("UPDATE channel_bindings SET conversation_id=@new WHERE id=@id", connection);
                    command.Parameters.AddWithValue("new", rotated.Id);
                    command.Parameters.AddWithValue("id", bindingId);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                }
                finally { release.Set(); }
                await processing;
                Assert.Equal("received/-", await Status(connectionString, target.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString, "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", target.Id));

                var retry = Require(await inbox.ClaimAsync(token));
                Assert.Equal(target.Id, retry.Id);
                await worker.ProcessAsync(retry, token);
                Assert.Equal("admitted/model", await Status(connectionString, target.Id));
                Assert.Equal(rotated.Id, await ScalarAsync<Guid>(connectionString, "SELECT conversation_id FROM channel_inbound_events WHERE id=@id", target.Id));
                Assert.Equal("scored/true/true/model", await Decision(connectionString, target.Id));
                Assert.Equal(2, seen.Count);
                Assert.Empty(seen.Last().History);

                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                await mutations.ReceiveAsync(account, new ChannelMessageMutationEnvelope("edit:text-model", "edit", "text-model", "server",
                    "channel", "What do you think about the other option?"), token);
                Assert.Equal("admitted/model", await Status(connectionString, target.Id));
                Assert.Equal("message_edited", await ScalarAsync<string>(connectionString, "SELECT disposition FROM channel_inbound_events WHERE id=@id", target.Id));
                Assert.Equal(0L, await ScalarAsync<long>(connectionString, "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", target.Id));
                Assert.Equal(2, seen.Count);

                var active = await ScalarAsync<Guid>(connectionString, "SELECT run_id FROM channel_inbound_events WHERE id=@id", target.Id);
                await InsertAskUserExecutionAsync(connectionString, active, owner.Id, original.AgentId, rotated.Id);
                await ExecuteAsync(connectionString, """
                    INSERT INTO pending_user_questions (conversation_id, owner_user_id, run_id, tool_execution_id)
                    SELECT conversation_id, owner_user_id, run_id, id FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user';
                    UPDATE runs SET status='succeeded' WHERE id=@id;
                    """, active);
                // An open question lets no message pass that does not address the agent; its answer does.
                await inbox.ReceiveAsync(account, Envelope("text-beside-question", "allowed", besideQuestion) with
                { OccurredAt = at.AddSeconds(2) }, token);
                var beside = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(beside, token);
                Assert.Equal("ignored/none", await Status(connectionString, beside.Id));
                Assert.True(AskUserTool.TryParseArguments(await ScalarAsync<string>(connectionString,
                    "SELECT provider_arguments_json FROM tool_executions WHERE run_id=@id AND provider_tool_name='ask_user'", active), out var asked, out _));
                await PostToChannelAsync(connectionString, target.Id, ChannelQuestions.Present(await ScalarAsync<Guid>(connectionString,
                    "SELECT tool_execution_id FROM pending_user_questions WHERE run_id=@id", active), asked!, 0));
                await inbox.ReceiveAsync(account, Envelope("text-answer", "allowed", "2") with { OccurredAt = at.AddSeconds(3) }, token);
                var answer = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(answer, token);
                Assert.Equal("admitted/native", await Status(connectionString, answer.Id));
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task AReplyIsHeardWhenItsAudioStopsNotWhenItsRunEnds()
        {
            var token = TestContext.Current.CancellationToken;
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-heard-{Guid.NewGuid():N}", "Voice Heard"), token);
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                var binding = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, account, binding, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                await ExecuteAsync(connectionString, """
                    UPDATE agents SET name='Nova' WHERE id=@id;
                    UPDATE channel_bindings SET sidechat_enabled=true WHERE agent_id=@id;
                    """, conversation.AgentId);
                var scored = new ConcurrentQueue<VoiceSidechatRequest>();
                var model = new VoiceSidechatModelSpec(VoiceSidechatPolicy.ModelRevision, VoiceSidechatPolicy.Threshold,
                    () => new FakeSidechatModel(scene => { scored.Enqueue(scene); return VoiceSidechatPolicy.Threshold; }));
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                    ["Channels:Sidechat:LiveTimeoutMilliseconds"] = "2000",
                }).Build();
                var roster = new ChannelReplyRoster(new FixedVoicePresence(), configuration);
                await using var sidechat = new VoiceSidechatAdmission(configuration, roster, TimeProvider.System,
                    NullLogger<VoiceSidechatAdmission>.Instance, model, null);
                await sidechat.WarmupCompletion.WaitAsync(TimeSpan.FromSeconds(5), token);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateReplyInboxWorker(factory, inbox,
                    new ChannelReplyAdmission(configuration, sidechat, NullLogger<ChannelReplyAdmission>.Instance));
                var epoch = DateTime.UtcNow;
                async Task<ChannelInboundReceipt> SayAsync(string id, string text, int milliseconds)
                {
                    await inbox.ReceiveAsync(new ChannelAccountContext(account, owner.Id, CloakChannelAdapter.Type,
                        JsonSerializer.SerializeToElement(new { })), Envelope(id, "allowed", text) with
                        {
                            ChannelMode = "voice",
                            OccurredAt = epoch.AddMilliseconds(milliseconds),
                            VoiceOthersSpeaking = false,
                        }, token);
                    var receipt = Require(await inbox.ClaimAsync(token));
                    await worker.ProcessAsync(receipt, token);
                    return receipt;
                }

                var called = await SayAsync("named", "Nova, play something calm.", 0);
                Assert.Equal("admitted/call", await Status(connectionString, called.Id));
                // The reply's spoken text has been played but its run is still in a tool call: the delivery stays
                // 'playing' with no completed_at.
                const string heard = "Playing something calm now.";
                var delivery = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync(token);
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                            native_scope_id, native_conversation_id, content, status, first_audio_at, heard_content, created_at)
                        SELECT @delivery, owner_user_id, account_id, binding_id, id, run_id,
                            native_scope_id, native_conversation_id, @heard || ' Want it louder?', 'playing',
                            @at + interval '2 milliseconds', @heard, @at + interval '1 millisecond'
                        FROM channel_inbound_events WHERE id=@id;
                        """, connection);
                    command.Parameters.AddWithValue("delivery", delivery);
                    command.Parameters.AddWithValue("id", called.Id);
                    command.Parameters.AddWithValue("heard", heard);
                    command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, epoch);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                }

                // A segment may still be playing: an answer is spoken over the reply.
                var over = await SayAsync("over", "Yes please.", 5);
                Assert.Equal("reference_guard/false/false/none", await Decision(connectionString, over.Id));

                // Its audio stopped (the bridge's time); the run has not ended. The same person following up is scored with
                // what the room heard: the reply's unspoken question neither takes the question shortcut nor enters history.
                await ExecuteAsync(connectionString, $"""
                    UPDATE channel_voice_outbox SET audio_ended_at=TIMESTAMPTZ '{epoch.AddMilliseconds(6):O}' WHERE id=@id
                    """, delivery);
                var followed = await SayAsync("follow", "Something with piano would be nice.", 7);
                Assert.Equal("scored/true/true/model", await Decision(connectionString, followed.Id));
                var scene = Assert.Single(scored);
                Assert.Equal(heard, Assert.Single(scene.History, turn => turn.Role == "agent").Text);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        private sealed class FixedVoicePresence : IChannelVoicePresence
        {
            public IReadOnlySet<string> PresentAt(ChannelVoiceRoom room, DateTime at) => new HashSet<string> { "allowed", "quiet" };
        }

        private static ChannelInboxWorker CreateReplyInboxWorker(DatabaseApplicationFactory factory, ChannelInboxStore inbox,
            ChannelReplyAdmission admission) => new(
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
            chatter: factory.Services.GetRequiredService<ChannelChatterNotifier>(),
            replyAdmission: admission);

        private sealed class FakeSidechatModel(Func<VoiceSidechatRequest, double> score) : IVoiceSidechatModel
        {
            public double Score(VoiceSidechatRequest request) => score(request);
            public void Dispose() { }
        }

        private static Task<string> Status(string connectionString, Guid id) => ScalarAsync<string>(connectionString,
            "SELECT status || '/' || COALESCE(disposition_detail, '-') FROM channel_inbound_events WHERE id=@id", id);

        private static Task<string> Decision(string connectionString, Guid id) => ScalarAsync<string>(connectionString, """
            SELECT decision || '/' || admits::text || '/' || responded::text || '/' || COALESCE(disposition_detail, '-')
            FROM channel_sidechat_scores WHERE event_id=@id;
            """, id);
    }
}
