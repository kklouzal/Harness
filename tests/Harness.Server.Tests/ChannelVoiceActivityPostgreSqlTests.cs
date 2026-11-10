using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class RecordingBotStateWriter(Guid accountId) : ICloakBotStateWriter
    {
        internal List<(string ScopeId, bool Thinking, int TtlSeconds)> Writes { get; } = [];
        public Task SetBotStateAsync(Guid account, string scopeId, bool thinking, int ttlSeconds, CancellationToken cancellationToken)
        {
            // The busy query is database-wide; only this test's account is observed.
            if (account == accountId) Writes.Add((scopeId, thinking, ttlSeconds));
            return Task.CompletedTask;
        }
    }

    private static async Task SetVoiceOutboxStatusAsync(string connectionString, Guid account, string status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE channel_voice_outbox
            SET status=@status,
                lease_until=CASE WHEN @status='playing' THEN clock_timestamp() + interval '1 minute' END,
                completed_at=CASE WHEN @status='played' THEN clock_timestamp() END
            WHERE account_id=@account;
            """, connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("status", status);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceActivityPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceActivityStateShowsThinkingUntilTheSpokenReplyHasPlayed()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-activity-{Guid.NewGuid():N}", "Voice activity state"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                var binding = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, account, binding,
                    conversation.AgentId, conversation.Id, channelMode: "voice");
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var writer = new RecordingBotStateWriter(account);
                var worker = new ChannelVoiceActivityWorker(factory.Services.GetRequiredService<IConfiguration>(),
                    writer, new ChannelVoiceActivityWakeSignal(), new DatabaseInitializationReadiness(), TimeProvider.System,
                    NullLogger<ChannelVoiceActivityWorker>.Instance);

                await worker.ReconcileOnceAsync(default);
                Assert.Empty(writer.Writes);

                // A reply waiting to be spoken keeps the bot "Thinking…" in its server.
                await InsertVoiceFifoNoticeAsync(inbox, connectionString, owner.Id, account, binding, "reply",
                    DateTime.UtcNow);
                await worker.ReconcileOnceAsync(default);
                Assert.Equal([("server", true, ChannelVoiceActivityWorker.TtlSeconds)], writer.Writes);
                // Within the refresh interval nothing is rewritten.
                await worker.ReconcileOnceAsync(default);
                Assert.Single(writer.Writes);

                await SetVoiceOutboxStatusAsync(connectionString, account, "playing");
                await worker.ReconcileOnceAsync(default);
                Assert.Single(writer.Writes);

                // Once the reply has played, the state is cleared, exactly once.
                await SetVoiceOutboxStatusAsync(connectionString, account, "played");
                await worker.ReconcileOnceAsync(default);
                Assert.Equal(("server", false, ChannelVoiceActivityWorker.TtlSeconds), writer.Writes[^1]);
                Assert.Equal(2, writer.Writes.Count);
                await worker.ReconcileOnceAsync(default);
                Assert.Equal(2, writer.Writes.Count);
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
                    throw new AggregateException("Voice activity test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }
    }
}
