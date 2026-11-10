using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private static async Task InsertVoiceFifoNoticeAsync(ChannelInboxStore inbox, string connectionString,
        Guid owner, Guid account, Guid binding, string text, DateTime createdAt)
    {
        var context = new ChannelAccountContext(account, owner, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
        var envelope = Envelope($"voice-fifo-{text}", "allowed", "test voice notice") with { ChannelMode = "voice" };
        await inbox.ReceiveAsync(context, envelope, default);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_voice_outbox(id,owner_user_id,account_id,binding_id,source_event_id,
                native_scope_id,native_conversation_id,content,created_at)
            SELECT gen_random_uuid(),@owner,@account,@binding,id,'server','channel',@text,@created
            FROM channel_inbound_events WHERE owner_user_id=@owner AND account_id=@account AND event_key=@key;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("binding", binding);
        command.Parameters.AddWithValue("text", text);
        command.Parameters.AddWithValue("created", createdAt);
        command.Parameters.AddWithValue("key", envelope.EventKey);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceOutboxFifoPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceOutboxDoesNotSkipLockedQueuedHeadWhenAdministrativeDeleteRollsBack()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-fifo-{Guid.NewGuid():N}", "Voice outbox FIFO"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversations = new[]
                {
                    await PostgresTestSupport.CreateConversation(client),
                    await PostgresTestSupport.CreateConversation(client)
                };
                var accounts = new[] { Guid.NewGuid(), Guid.NewGuid() };
                var bindings = new[] { Guid.NewGuid(), Guid.NewGuid() };
                for (var index = 0; index < accounts.Length; index++)
                    await InsertRoutingAsync(connectionString, owner.Id, accounts[index], bindings[index],
                        conversations[index].AgentId, conversations[index].Id, channelMode: "voice");
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
                var epoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (var (account, text, ordinal) in new[] { (0, "a1", 0), (0, "a2", 1), (1, "b1", 2) })
                    await InsertVoiceFifoNoticeAsync(inbox, connectionString, owner.Id, accounts[account],
                        bindings[account], text, epoch.AddSeconds(ordinal));

                Guid headId;
                await using (var blocker = new NpgsqlConnection(connectionString))
                {
                    await blocker.OpenAsync();
                    await using var transaction = await blocker.BeginTransactionAsync();
                    // Administrative deletion can lock an old source-run row through
                    // FK cascade and then roll back. Reproduce that exact row lock.
                    await using (var hold = new NpgsqlCommand("""
                        SELECT id FROM channel_voice_outbox
                        WHERE account_id=@account AND content='a1' FOR UPDATE;
                        """, blocker, transaction))
                    {
                        hold.Parameters.AddWithValue("account", accounts[0]);
                        headId = (Guid)(await hold.ExecuteScalarAsync())!;
                    }
                    var independent = Require(await outbox.ClaimAsync(default));
                    Assert.Equal("b1", independent.Content);
                    Assert.Equal(accounts[1], independent.AccountId);
                    await outbox.CompleteAsync(independent, "played", null, default);
                    Assert.Null(await outbox.ClaimAsync(default));
                    await transaction.RollbackAsync();
                }
                var first = Require(await outbox.ClaimAsync(default));
                Assert.Equal(headId, first.Id);
                Assert.Equal("a1", first.Content);
                await outbox.CompleteAsync(first, "played", null, default);
                var second = Require(await outbox.ClaimAsync(default));
                Assert.Equal("a2", second.Content);
                await outbox.CompleteAsync(second, "played", null, default);
                Assert.Null(await outbox.ClaimAsync(default));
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
                    throw new AggregateException("Voice FIFO test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }

        [PostgreSqlFact]
        public async Task VoiceOutboxLeaseRenewalExtendsOnlyTheDeliveryStillHoldingItsRow()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"voice-lease-{Guid.NewGuid():N}", "Voice outbox lease"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (account, binding) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, account, binding, conversation.AgentId, conversation.Id,
                    channelMode: "voice");
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var outbox = factory.Services.GetRequiredService<ChannelVoiceOutboxStore>();
                await InsertVoiceFifoNoticeAsync(inbox, connectionString, owner.Id, account, binding, "clip reply",
                    new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                var item = Require(await outbox.ClaimAsync(default));
                async Task<double> RemainingMinutesAsync()
                {
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var read = new NpgsqlCommand(
                        "SELECT EXTRACT(EPOCH FROM lease_until-clock_timestamp())/60 FROM channel_voice_outbox WHERE id=@id", connection);
                    read.Parameters.AddWithValue("id", item.Id);
                    return Convert.ToDouble(await read.ExecuteScalarAsync());
                }
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    // A delivery deep into its clips: one minute of its lease left.
                    await connection.OpenAsync();
                    await using var age = new NpgsqlCommand(
                        "UPDATE channel_voice_outbox SET lease_until=clock_timestamp()+interval '1 minute' WHERE id=@id", connection);
                    age.Parameters.AddWithValue("id", item.Id);
                    await age.ExecuteNonQueryAsync();
                }
                Assert.True(await outbox.RenewLeaseAsync(item, default));
                Assert.Equal("30 minutes", ChannelVoiceOutboxStore.LeaseInterval);
                Assert.InRange(await RemainingMinutesAsync(), 29, 30);
                // Another attempt's claim, or a row settled meanwhile, is never renewed.
                Assert.False(await outbox.RenewLeaseAsync(item with { AttemptNumber = item.AttemptNumber + 1 }, default));
                await outbox.CompleteAsync(item, "played", null, default);
                Assert.False(await outbox.RenewLeaseAsync(item, default));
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
                    throw new AggregateException("Voice lease test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }
    }
}
