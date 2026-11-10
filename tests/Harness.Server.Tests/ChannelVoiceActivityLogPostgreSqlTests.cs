using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceActivityLogPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceActivityLogRecordsATimelineAndKeepsThirtyDays()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-log-{Guid.NewGuid():N}", "Voice activity log"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, account, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, channelMode: "voice");
                var log = factory.Services.GetRequiredService<ChannelVoiceActivityLog>();
                var spokeAt = new DateTime(2026, 10, 29, 3, 0, 0, DateTimeKind.Utc);
                await log.RecordAsync(new(owner.Id, account, "utterance", spokeAt, "server", "channel", "allowed",
                    spokeAt.AddSeconds(2), "voice:one", Detail: new { outcome = "sent_to_agent", sttMs = 48, characters = 21 }),
                    CancellationToken.None);
                var outbox = Guid.NewGuid();
                await log.RecordAsync(new(owner.Id, account, "agent_speech", spokeAt.AddSeconds(5), "server", "channel",
                    EndedAt: spokeAt.AddSeconds(9), OutboxId: outbox,
                    Detail: new { outcome = "played", deadAirWaitMs = 900, deadAirOutcome = "waited" }), CancellationToken.None);
                // An unknown kind breaks the table's check: it is logged, never thrown into voice.
                await log.RecordAsync(new(owner.Id, account, "unknown_kind", spokeAt), CancellationToken.None);

                Assert.Equal("utterance:allowed:2.000000:sent_to_agent|agent_speech::4.000000:waited", await ScalarAsync<string>(connectionString, """
                    SELECT string_agg(kind || ':' || COALESCE(native_user_id, '') || ':'
                        || COALESCE(extract(epoch FROM ended_at - occurred_at)::text, '') || ':'
                        || CASE WHEN kind='utterance' THEN detail->>'outcome' ELSE detail->>'deadAirOutcome' END, '|' ORDER BY occurred_at)
                    FROM channel_voice_activity WHERE account_id=@id
                    """, account));

                // Rows past the retention are pruned; recent ones stay.
                await ExecuteAsync(connectionString,
                    "UPDATE channel_voice_activity SET created_at=clock_timestamp() - interval '31 days' WHERE account_id=@id AND kind='utterance'",
                    account);
                while (await log.PruneAsync(CancellationToken.None) > 0) { }
                Assert.Equal("agent_speech", await ScalarAsync<string>(connectionString,
                    "SELECT string_agg(kind, ',') FROM channel_voice_activity WHERE account_id=@id", account));

                // Private to their owner, under row-level security; a deleted owner takes them along (below).
                await using (var other = await OwnerDb.ScopeAsync(connectionString, Guid.NewGuid(), CancellationToken.None))
                await using (var read = new NpgsqlCommand("SELECT count(*) FROM channel_voice_activity WHERE account_id=@id", other.Connection))
                {
                    read.Parameters.AddWithValue("id", account);
                    Assert.Equal(0L, await read.ExecuteScalarAsync());
                }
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
                    throw new AggregateException("Voice activity log test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }
    }
}
