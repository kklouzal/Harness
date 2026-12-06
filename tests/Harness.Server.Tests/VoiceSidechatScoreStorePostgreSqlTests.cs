using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    public sealed class VoiceSidechatScoreStorePostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AuditKeepsTheFirstResultUntilItsVoiceSourceChanges()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sidechat-store-{Guid.NewGuid():N}", "Sidechat store"), token);
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                await inbox.ReceiveAsync(account, Envelope("sidechat-audit", "allowed", "A follow-up") with
                {
                    ChannelMode = "voice",
                    VoiceOthersSpeaking = false,
                    VoiceSpeechMilliseconds = 10_000,
                    VoiceUnstartedOutboxId = Guid.NewGuid(),
                }, token);
                var receipt = Require(await inbox.ClaimAsync(token));
                var first = new VoiceSidechatResult(true, "scored", 0.9, 42.5);

                async Task<VoiceSidechatResult?> Read(Guid scopedOwner)
                {
                    await using var db = await OwnerDb.ScopeAsync(cs, scopedOwner, token);
                    await using var command = new NpgsqlCommand("""
                        SELECT admits, decision, score, inference_ms, model_revision FROM channel_sidechat_scores WHERE event_id=@id
                        """, db.Connection);
                    command.Parameters.AddWithValue("id", receipt.Id);
                    await using var reader = await command.ExecuteReaderAsync(token);
                    return await reader.ReadAsync(token)
                        ? new(reader.GetBoolean(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDouble(2),
                            reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetString(4)) : null;
                }

                async Task<bool> Record(ChannelInboundReceipt source, VoiceSidechatResult result)
                {
                    await using var db = await OwnerDb.ScopeAsync(cs, owner.Id, token);
                    return await VoiceSidechatScoreStore.RecordAsync(db.Connection, source, result, result.Admits,
                        result.Admits ? ChannelReplyAdmission.ModelReason : null, token);
                }

                Assert.Null(await Read(owner.Id));
                Assert.False(await Record(receipt with { BindingId = Guid.NewGuid() }, first));
                Assert.False(await Record(receipt with { OwnerUserId = Guid.NewGuid() }, first));
                Assert.False(await Record(receipt with { VoiceSpeechMilliseconds = 9_999 }, first));
                Assert.False(await Record(receipt with { VoiceSpeechMilliseconds = null }, first));
                Assert.True(await Record(receipt, first));
                Assert.Equal(first, await Read(owner.Id));
                Assert.Equal(ChannelReplyAdmission.ModelReason, await ScalarAsync<string>(cs,
                    "SELECT disposition_detail FROM channel_sidechat_scores WHERE event_id=@id", receipt.Id));
                Assert.Null(await Read(Guid.NewGuid()));

                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET attempt_count=attempt_count+1 WHERE id=@id", receipt.Id);
                var nextClaim = receipt with { AttemptCount = receipt.AttemptCount + 1 };
                Assert.False(await Record(receipt, first));
                Assert.False(await Record(nextClaim, new(false, "timeout")));
                Assert.Equal(first, await Read(owner.Id));

                Assert.False(await Record(nextClaim with { VoiceUnstartedOutboxId = null }, first));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET voice_unstarted_outbox_id=NULL WHERE id=@id", receipt.Id);
                Assert.Null(await Read(owner.Id));
                Assert.False(await Record(nextClaim, first));
                Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(cs,
                    "UPDATE channel_inbound_events SET voice_unstarted_outbox_id=gen_random_uuid() WHERE id=@id", receipt.Id))).SqlState);
                nextClaim = nextClaim with { VoiceUnstartedOutboxId = null };
                Assert.True(await Record(nextClaim, first));

                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET voice_speech_milliseconds=NULL WHERE id=@id", receipt.Id);
                Assert.Null(await Read(owner.Id));
                Assert.False(await Record(nextClaim, first));
                var withoutSpeechLength = nextClaim with { VoiceSpeechMilliseconds = null };
                Assert.True(await Record(withoutSpeechLength, first));

                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET content='Edited follow-up' WHERE id=@id", receipt.Id);
                Assert.Null(await Read(owner.Id));
                Assert.False(await Record(withoutSpeechLength, first));
                var edited = withoutSpeechLength with { SourceMutationRevision = withoutSpeechLength.SourceMutationRevision + 1 };
                var digestResult = new VoiceSidechatResult(false, "scored", 0.05, 14, ModelRevision: new string('a', 64));
                Assert.True(await Record(edited, digestResult));
                Assert.Equal(digestResult, await Read(owner.Id));
                await ExecuteAsync(cs, "UPDATE channel_inbound_events SET disposition='message_deleted' WHERE id=@id", receipt.Id);
                Assert.False(await Record(edited, first));
                Assert.Equal(0L, await ScalarAsync<long>(cs,
                    "SELECT count(*) FROM channel_sidechat_scores WHERE event_id=@id", receipt.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            }
        }
    }
}
