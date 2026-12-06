using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    public sealed partial class VoiceSidechatAdmissionPostgreSqlTests
    {
        [PostgreSqlTheory]
        [InlineData("playing", false, "same", false, "reference_guard")]
        [InlineData("playing", false, "waiting", false, "outside_continuation")]
        [InlineData("playing", false, "wrong_delivery", false, "reference_guard")]
        [InlineData("played", false, "waiting_after_question", false, "question_shortcut")]
        [InlineData("played", false, "waiting_after_statement", false, "scored")]
        [InlineData("played", false, "waiting_after_active", true, "reference_guard")]
        [InlineData("indeterminate", true, "same", false, "outside_continuation")]
        [InlineData("played", true, "same", false, "outside_continuation")]
        [InlineData("played", false, "crowded_history", false, "scored_listen")]
        [InlineData("played", false, "long_question", false, "scored_listen")]
        [InlineData("played", false, "strict_boundaries", false, "question_shortcut")]
        [InlineData("played", false, "same", false, "question_shortcut")]
        [InlineData("played", false, "room", false, "outside_continuation")]
        [InlineData("played", false, "fresh", false, "outside_continuation")]
        [InlineData("playing", false, "fresh", false, "reference_guard")]
        [InlineData("played", false, "fresh", true, "reference_guard")]
        public async Task VoiceDecisionsRequirePlaybackFromTheCurrentRoomAndConversation(
            string status, bool incomplete, string scope, bool settledAfterUtterance, string expected)
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"sidechat-playback-scope-{Guid.NewGuid():N}", "Voice playback scope");
            var owner = await TestDatabase.InitializeAsync(configuration, token);
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                var bindingId = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                await ExecuteAsync(cs, "UPDATE channel_bindings SET sidechat_enabled=true WHERE id=@id", bindingId);
                var requests = new ConcurrentQueue<VoiceSidechatRequest>();
                var continuation = new VoiceSidechatModelSpec(VoiceSidechatPolicy.ModelRevision, VoiceSidechatPolicy.Threshold,
                    () => new FakeSidechatModel(request =>
                    {
                        requests.Enqueue(request);
                        return expected == "scored_listen" ? 0 : VoiceSidechatPolicy.Threshold;
                    }));
                await using var sidechat = new VoiceSidechatAdmission(configuration,
                    new ChannelReplyRoster(new FixedVoicePresence(), configuration), TimeProvider.System,
                    NullLogger<VoiceSidechatAdmission>.Instance, continuation, null);
                await sidechat.WarmupCompletion.WaitAsync(TimeSpan.FromSeconds(5), token);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateReplyInboxWorker(factory, inbox,
                    new ChannelReplyAdmission(configuration, sidechat, NullLogger<ChannelReplyAdmission>.Instance));
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var room = "channel";
                var currentConversation = conversation.Id;
                // Every simulated capture must follow the new route generation, including the opening
                // of a question that runs for more than two minutes before the focal utterance.
                var openingMilliseconds = scope == "long_question" ? -142_000 : -1_000;
                var epoch = DateTime.UtcNow.AddSeconds(30).AddMilliseconds(-openingMilliseconds);

                async Task<ChannelInboundReceipt> SayAsync(string id, string content, int milliseconds, Guid? unstarted = null)
                {
                    var envelope = Envelope(id, "allowed", content) with
                    {
                        Address = new("server", room, null),
                        ChannelMode = "voice",
                        OccurredAt = epoch.AddMilliseconds(milliseconds),
                        VoiceOthersSpeaking = false,
                        VoiceUnstartedOutboxId = unstarted
                    };
                    await inbox.ReceiveAsync(account, envelope, token);
                    if (unstarted.HasValue)
                        await inbox.ReceiveAsync(account, envelope with { VoiceUnstartedOutboxId = Guid.NewGuid() }, token);
                    var receipt = Require(await inbox.ClaimAsync(token));
                    Assert.Equal(unstarted, receipt.VoiceUnstartedOutboxId);
                    await worker.ProcessAsync(receipt, token);
                    return receipt;
                }

                async Task<Guid> FinishAndPlayAsync(Guid eventId, string reply, int milliseconds, string playbackStatus, bool hasError,
                    int settleAfterMilliseconds = 1)
                {
                    var run = await ScalarAsync<Guid>(cs, "SELECT run_id FROM channel_inbound_events WHERE id=@id", eventId);
                    await CompleteRunAsync(cs, run, owner.Id, currentConversation, reply);
                    await using var db = new NpgsqlConnection(cs);
                    await db.OpenAsync(token);
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                            native_scope_id, native_conversation_id, content, status, first_audio_at, completed_at, created_at, updated_at, last_error)
                        SELECT gen_random_uuid(), owner_user_id, account_id, binding_id, id, run_id,
                            native_scope_id, native_conversation_id, @reply, @status, @at,
                            CASE WHEN @status IN ('played', 'indeterminate') THEN @at + @elapsed * interval '1 millisecond' END,
                            @at - interval '1 millisecond', @at + (@elapsed + 1) * interval '1 millisecond',
                            CASE WHEN @error THEN 'Playback was interrupted before all of this was heard.' END
                        FROM channel_inbound_events WHERE id=@event RETURNING id;
                        """, db);
                    insert.Parameters.AddWithValue("event", eventId);
                    insert.Parameters.AddWithValue("reply", reply);
                    insert.Parameters.AddWithValue("status", playbackStatus);
                    insert.Parameters.AddWithValue("at", epoch.AddMilliseconds(milliseconds));
                    insert.Parameters.AddWithValue("error", hasError);
                    insert.Parameters.AddWithValue("elapsed", settleAfterMilliseconds);
                    return Assert.IsType<Guid>(await insert.ExecuteScalarAsync(token));
                }

                const string priorHuman = "Runner, let's plan the other meeting";
                var opening = await SayAsync("opening", priorHuman, openingMilliseconds);
                Assert.Equal("admitted/call", await Status(cs, opening.Id));
                const string priorQuestion = "Should we start now?";
                var precedingText = scope == "waiting_after_statement" ? "We can start soon." : priorQuestion;
                var questionStart = scope switch { "long_question" => -140_000, "crowded_history" or "strict_boundaries" => -300, _ => 2 };
                var elapsed = questionStart < 0 ? 1 - questionStart : settledAfterUtterance ? 4 : 1;
                var delivery = await FinishAndPlayAsync(opening.Id, precedingText, questionStart, status, incomplete, elapsed);
                if (scope is "crowded_history" or "long_question" or "strict_boundaries")
                {
                    // A third person's interjection precedes 16 more turns by the focal speaker. For a long
                    // question it can precede model history entirely. Ties at playback start/focal end stay out.
                    await using var db = new NpgsqlConnection(cs);
                    await db.OpenAsync(token);
                    await using var insert = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id,owner_user_id,account_id,binding_id,conversation_id,event_key,
                            kind,conversation_kind,channel_mode,native_scope_id,native_conversation_id,native_user_id,
                            native_message_id,content,status,disposition,route_generation,connection_generation,occurred_at)
                        SELECT gen_random_uuid(),owner_user_id,account_id,binding_id,conversation_id,'chat-' || n,
                            kind,conversation_kind,channel_mode,native_scope_id,native_conversation_id,
                            CASE WHEN n IN (0,17) THEN 'other' ELSE native_user_id END,'fragment-' || n,'Earlier turn.',
                            'ignored','agent_name_not_present',route_generation,connection_generation,
                            @epoch + CASE WHEN n=0 THEN @interjection WHEN n=17 THEN 5 ELSE -30+n END * interval '1 millisecond'
                        FROM channel_inbound_events CROSS JOIN generate_series(0,17) n WHERE id=@opening
                        """, db);
                    insert.Parameters.AddWithValue("opening", opening.Id);
                    insert.Parameters.AddWithValue("epoch", epoch);
                    insert.Parameters.AddWithValue("interjection", scope switch
                    {
                        "long_question" => -125_000,
                        "strict_boundaries" => questionStart,
                        _ => -50
                    });
                    Assert.Equal(18, await insert.ExecuteNonQueryAsync(token));
                }
                Guid? unstarted = scope switch { "waiting" => delivery, "wrong_delivery" => Guid.NewGuid(), _ => null };
                if (scope.StartsWith("waiting_after_", StringComparison.Ordinal))
                {
                    var next = await SayAsync("waiting-run", "Runner, give me a moment", 3);
                    unstarted = await FinishAndPlayAsync(next.Id, "Still in the quiet wait.", 4, "playing", false);
                }

                if (scope == "room")
                {
                    room = "other-room";
                    await using var ownerDb = await OwnerDb.BeginAsync(cs, owner.Id, token);
                    await using var move = new NpgsqlCommand(
                        "UPDATE channel_bindings SET native_conversation_id=@room WHERE id=@id", ownerDb.Connection, ownerDb.Transaction);
                    move.Parameters.AddWithValue("id", bindingId);
                    move.Parameters.AddWithValue("room", room);
                    Assert.Equal(1, await move.ExecuteNonQueryAsync(token));
                    // Management certifies the new target after looking up its native type and availability.
                    await ChannelNativeAvailability.ResetForBindingMutationAsync(ownerDb.Connection, ownerDb.Transaction,
                        owner.Id, bindingId, nativeTargetChanged: true, requiresFixedThreadProof: false, token);
                    await ownerDb.Transaction.CommitAsync(token);
                }
                else if (scope == "fresh")
                {
                    var revision = await ScalarAsync<long>(cs, "SELECT revision FROM channel_bindings WHERE id=@id", bindingId);
                    var rotation = await factory.Services.GetRequiredService<IChannelConversationControl>()
                        .StartFreshFromManagementAsync(owner.Id, bindingId, revision, "scope-test-rotation", token);
                    Assert.Equal(ChannelConversationRotationStatus.Started, rotation.Status);
                    currentConversation = rotation.Rotation!.ConversationId;
                }

                var answer = await SayAsync("answer", "Yes, please.", 5, unstarted);
                if (scope == "room") Assert.NotEqual(opening.RouteGeneration, answer.RouteGeneration);
                else Assert.Equal(opening.RouteGeneration, answer.RouteGeneration);
                if (expected == "scored")
                {
                    var scene = Assert.Single(requests);
                    Assert.Contains(scene.History, line => line.Text == precedingText);
                    Assert.DoesNotContain(scene.History, line => line.Text == "Still in the quiet wait.");
                }
                else if (expected == "scored_listen") Assert.Single(requests);
                else Assert.Empty(requests);
                if (expected is "question_shortcut" or "scored")
                {
                    Assert.Equal("admitted/model", await Status(cs, answer.Id));
                    Assert.Equal(expected + "/true/true/model", await Decision(cs, answer.Id));
                }
                else
                {
                    Assert.Equal("ignored/none", await Status(cs, answer.Id));
                    var reason = expected == "scored_listen" ? "scored" : expected;
                    Assert.Equal(reason + "/false/false/none", await Decision(cs, answer.Id));
                }

                if (scope is ("room" or "fresh") && expected == "outside_continuation")
                {
                    const string currentHuman = "Runner, explain the new plan";
                    const string currentAnswer = "The new plan starts tomorrow.";
                    var called = await SayAsync("current", currentHuman, 6);
                    Assert.Equal("admitted/call", await Status(cs, called.Id));
                    await FinishAndPlayAsync(called.Id, currentAnswer, 8, "played", false);
                    var followup = await SayAsync("followup", "Can you expand on that?", 12);
                    Assert.Equal("admitted/model", await Status(cs, followup.Id));
                    Assert.Equal(["Yes, please.", currentHuman, currentAnswer], Assert.Single(requests).History.Select(line => line.Text));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
