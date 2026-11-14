using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The voice binding's recent activity (GET /api/channel-bindings/{id}/voice/activity): why the bot did or did not answer.
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceActivityViewPostgreSqlCases
    {
        [Theory]
        [InlineData("utterance", "sent_to_agent", "admitted", "turn_admitted", true, "answered", null)]
        [InlineData("utterance", "sent_to_agent", "ignored", "agent_name_not_present", false, "name_not_said", null)]
        [InlineData("utterance", "sent_to_agent", "ignored", "agent_name_not_present|name_mentioned", false, "name_not_said", "name_mentioned")]
        [InlineData("utterance", "sent_to_agent", "ignored", "not_authorized", false, "not_answered", "not_authorized")]
        [InlineData("utterance", "sent_to_agent", "received", null, false, "waiting", null)]
        [InlineData("utterance", "sent_to_agent", null, null, false, "sent", null)]
        [InlineData("utterance", "room_context", null, null, false, "not_allowed", null)]
        [InlineData("utterance", "stop_word", null, null, false, "stop_word", null)]
        [InlineData("utterance", "no_speech", null, null, false, "no_speech", null)]
        [InlineData("utterance", "failed", null, null, false, "transcription_failed", null)]
        [InlineData("utterance", "dropped_admission_full", null, null, false, "dropped", "admission_full")]
        [InlineData("agent_speech", "played", null, null, false, "spoken", null)]
        [InlineData("agent_speech", "stopped", null, null, false, "stopped", null)]
        [InlineData("agent_speech", "skipped_synthesis_failed", null, null, false, "not_spoken", "synthesis_failed")]
        [InlineData("agent_speech", "interrupted_not_media_ready", null, null, false, "interrupted", "not_media_ready")]
        [InlineData("agent_speech", "failed", null, null, false, "speech_failed", null)]
        public void EveryLoggedOutcomeHasAnAnswerToWhyTheBotDidOrDidNotRespond(string kind, string logged, string? status,
            string? disposition, bool hasRun, string outcome, string? reason) =>
            Assert.Equal((outcome, reason), ChannelInsightEndpoints.VoiceOutcome(kind, logged, status, disposition?.Split('|')[0], hasRun,
                disposition?.Split('|') is [_, var detail] ? detail : null));

        [PostgreSqlFact]
        public async Task TheBindingsVoiceActivityListsItsOwnRoomNewestFirstWithoutTextOrIds()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-activity-view-{Guid.NewGuid():N}", "Voice activity view"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                                native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                                disposition, channel_mode)
                            VALUES (gen_random_uuid(), @owner, @account, 'voice:unnamed', 'message', 'group', 'server', 'channel', 'allowed',
                                'Kyle K', 'voice:unnamed', 'what time is it', 'ignored', 'agent_name_not_present', 'voice');
                        INSERT INTO channel_voice_activity (id, owner_user_id, account_id, native_scope_id, native_conversation_id, kind,
                                native_user_id, occurred_at, ended_at, native_message_id, detail)
                            VALUES
                            (gen_random_uuid(), @owner, @account, 'server', 'channel', 'utterance', 'allowed', clock_timestamp() - interval '50 seconds',
                                clock_timestamp() - interval '48 seconds', 'voice:unnamed', '{"outcome":"sent_to_agent","sttMs":420,"characters":15}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'channel', 'utterance', 'stranger-id-123', clock_timestamp() - interval '40 seconds',
                                NULL, 'voice:stranger', '{"outcome":"room_context","sttMs":300}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'channel', 'agent_speech', NULL, clock_timestamp() - interval '30 seconds',
                                NULL, NULL, '{"outcome":"skipped_synthesis_failed","synthesisMs":12,"deadAirWaitMs":0}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'channel', 'agent_speech', NULL, clock_timestamp() - interval '20 seconds',
                                clock_timestamp() - interval '15 seconds', NULL, '{"outcome":"played","synthesisMs":800,"deadAirWaitMs":1400,"chunksPlayed":4,"pauseMaxMs":310,"audiblePauses":1}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'channel', 'bot_attached', NULL, clock_timestamp() - interval '10 seconds',
                                NULL, NULL, '{}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'another-room', 'utterance', 'allowed', clock_timestamp(),
                                NULL, 'voice:elsewhere', '{"outcome":"no_speech"}'),
                            (gen_random_uuid(), @owner, @account, 'server', 'another-room', 'agent_speech', NULL, clock_timestamp(),
                                NULL, NULL, '{"outcome":"played","chunksPlayed":3,"pauseMaxMs":0,"audiblePauses":0}');
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    await seed.ExecuteNonQueryAsync();
                }

                using var response = await client.GetAsync($"/api/channel-bindings/{bindingId}/voice/activity");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var text = await response.Content.ReadAsStringAsync();
                var rows = JsonDocument.Parse(text).RootElement.GetProperty("activity").EnumerateArray().ToArray();
                // Its own room only, newest first, utterances and replies only.
                Assert.Equal(["spoken", "not_spoken", "not_allowed", "name_not_said"], rows.Select(row => row.GetProperty("outcome").GetString()));
                Assert.Equal("synthesis_failed", rows[1].GetProperty("reason").GetString());
                Assert.Equal(1400, rows[0].GetProperty("quietWaitMs").GetInt64());
                Assert.Equal(420, rows[3].GetProperty("transcriptionMs").GetInt64());
                // A reply spoken in parts, and the room's summary of audible pauses (its own room only).
                Assert.Equal(4, rows[0].GetProperty("parts").GetInt64());
                Assert.Equal(310, rows[0].GetProperty("longestPauseMs").GetInt64());
                Assert.Equal(1, rows[0].GetProperty("audiblePauses").GetInt64());
                Assert.Equal(JsonValueKind.Null, rows[3].GetProperty("parts").ValueKind);
                var pauses = JsonDocument.Parse(text).RootElement.GetProperty("pauses");
                Assert.Equal((1, 1, ChannelVoiceOutboxWorker.AudiblePauseMs), (pauses.GetProperty("spokenInParts").GetInt32(),
                    pauses.GetProperty("withAudiblePause").GetInt32(), pauses.GetProperty("audibleMs").GetInt32()));
                // The speaker by visible name, else the owner's label, else nobody: never an ID, never what was said.
                Assert.Equal("Kyle K", rows[3].GetProperty("speaker").GetString());
                Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("speaker").ValueKind);
                Assert.DoesNotContain("stranger-id-123", text, StringComparison.Ordinal);
                Assert.DoesNotContain("what time is it", text, StringComparison.Ordinal);

                using var missing = await client.GetAsync($"/api/channel-bindings/{Guid.NewGuid()}/voice/activity");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
