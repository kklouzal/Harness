using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceOutboxWakeConsumerTests
{
    [Fact]
    public async Task BufferedVoiceWakeSurvivesTheEmptyScanToWaitGap()
    {
        using var signal = new ChannelVoiceOutboxWakeSignal();
        signal.Signal();

        Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task VoiceWakeBurstsCoalesceWithoutConsumingTextTransportWake()
    {
        using var voice = new ChannelVoiceOutboxWakeSignal();
        using var text = new ChannelTransportWakeSignal();
        text.Signal();
        for (var index = 0; index < 16; index++) voice.Signal();

        Assert.True(await voice.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.False(await voice.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.True(await text.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task CancelledIdleConsumerSettlesAndDoesNotConsumeTheNextWake()
    {
        using var signal = new ChannelVoiceOutboxWakeSignal();
        using var stopping = new CancellationTokenSource();
        var waiting = signal.WaitAsync(Timeout.InfiniteTimeSpan, stopping.Token);
        Assert.False(waiting.IsCompleted);

        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        signal.Signal();
        Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }
}

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceOutboxWakeConsumerCases
    {
        [PostgreSqlFact]
        public async Task CoalescedVoiceWakeProjectsBothDurableResponsesAndKeepsTheirFifo()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-wake-consumer-{Guid.NewGuid():N}", "Voice wake consumer"));
            DatabaseApplicationFactory? factory = null;
            HttpClient? client = null;
            Exception? primary = null;
            try
            {
                // This factory excludes hosted workers. The test exercises durable
                // projection/claim only; it sends no synthesis or native audio.
                factory = new DatabaseApplicationFactory(connectionString, owner);
                client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id, channelMode: "voice");
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var voice = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
                var text = factory.Services.GetRequiredService<ChannelOutboxStore>();
                var signal = factory.Services.GetRequiredService<ChannelVoiceOutboxWakeSignal>();
                var worker = CreateInboxWorker(factory, inbox);

                await voice.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Null(await voice.ClaimAsync(CancellationToken.None));
                foreach (var (eventId, content) in new[]
                {
                    ("voice-wake-first", "first spoken response"),
                    ("voice-wake-second", "second spoken response")
                })
                {
                    await inbox.ReceiveAsync(account, Envelope(eventId, "allowed", "voice request") with
                    { ChannelMode = "voice" }, CancellationToken.None);
                    var received = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(received, CancellationToken.None);
                    var runId = await ScalarAsync<Guid>(connectionString,
                        "SELECT run_id FROM channel_inbound_events WHERE id=@id", received.Id);
                    await CompleteRunAsync(connectionString, runId, owner.Id, conversation.Id, content);
                    signal.Signal(); // After the successful terminal transaction.
                }

                // A wake is only a coalesced hint. One consumed hint must expose
                // both committed rows; it neither creates audio nor replaces SQL.
                Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                Assert.False(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                await voice.ProjectTerminalRunsAsync(CancellationToken.None);
                await ExecuteAsync(connectionString, """
                    UPDATE channel_voice_outbox
                    SET created_at=CASE content WHEN 'first spoken response'
                        THEN timestamptz '2000-01-01 00:00:00+00'
                        ELSE timestamptz '2000-01-02 00:00:00+00' END
                    WHERE owner_user_id=@id;
                    """, owner.Id);
                var first = Require(await voice.ClaimAsync(CancellationToken.None));
                Assert.Equal("first spoken response", first.Content);
                Assert.Equal(accountId, first.AccountId);
                await voice.CompleteAsync(first, "played", null, CancellationToken.None);
                var second = Require(await voice.ClaimAsync(CancellationToken.None));
                Assert.Equal("second spoken response", second.Content);
                Assert.NotEqual(first.Id, second.Id);
                await voice.CompleteAsync(second, "played", null, CancellationToken.None);
                Assert.Null(await voice.ClaimAsync(CancellationToken.None));
                await text.ProjectResponsesAsync(CancellationToken.None);
                Assert.Null(await text.ClaimAsync(CancellationToken.None));
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                try { client?.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
                var hostRetired = factory is null;
                if (factory is not null)
                {
                    try { await factory.DisposeAsync(); hostRetired = true; }
                    catch (Exception failure) { failures.Add(failure); }
                }
                // An unjoined host cannot lose its owned rows beneath consumers.
                if (hostRetired)
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (failures.Count > 0)
                    throw new AggregateException("Voice wake projection or fixture cleanup failed; unretired host rows remain held.",
                        primary is null ? failures : [primary, .. failures]);
            }
        }
    }
}
