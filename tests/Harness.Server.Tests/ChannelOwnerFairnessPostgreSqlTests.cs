using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OwnerRotationTests
{
    private static readonly Guid[] Owners =
    [
        Guid.Parse("00000000-0000-0000-0000-000000000001"),
        Guid.Parse("00000000-0000-0000-0000-000000000002"),
        Guid.Parse("00000000-0000-0000-0000-000000000003")
    ];

    [Fact]
    public void StartsAfterTheLastServedOwnerAndWrapsAround()
    {
        var rotation = new OwnerRotation();
        Assert.Equal(Owners, rotation.Order(Owners));
        rotation.Served(Owners[0]);
        Assert.Equal([Owners[1], Owners[2], Owners[0]], rotation.Order(Owners));
        rotation.Served(Owners[2]);
        Assert.Equal(Owners, rotation.Order(Owners));
    }

    [Fact]
    public void AnOwnerWhoLeftKeepsTheirPlaceInTheCycle()
    {
        var rotation = new OwnerRotation();
        rotation.Served(Owners[1]);
        Assert.Equal([Owners[2], Owners[0]], rotation.Order([Owners[0], Owners[2]]));
    }
}

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelOwnerFairnessPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task InboxClaimsTakeTurnsBetweenOwnersAndLeaveInactiveOwnersWaiting()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var busy = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"fair-busy-{Guid.NewGuid():N}", "Busy owner"));
            var quiet = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"fair-quiet-{Guid.NewGuid():N}", "Quiet owner"));
            var disabled = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"fair-disabled-{Guid.NewGuid():N}", "Disabled owner"));
            var unconnected = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"fair-unconnected-{Guid.NewGuid():N}", "Owner without a connection"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, busy);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                async Task<ChannelAccountContext> AccountAsync(Guid owner)
                {
                    var id = Guid.NewGuid();
                    await ExecuteAsync(connectionString, """
                        INSERT INTO channel_accounts (id, state_namespace, name, type, configuration, authentication_state, enabled)
                        VALUES (@id, @owner, 'Fairness', 'no-auth-test', '{}'::jsonb, 'not_required', TRUE);
                        """, id, owner);
                    return new(id, owner, "no-auth-test", JsonSerializer.SerializeToElement(new { }));
                }
                async Task ReceiveAsync(ChannelAccountContext account, int count)
                {
                    // Each message has its own address, so FIFO within an address holds none of them back.
                    for (var index = 0; index < count; index++)
                    {
                        await AddTestRouteAsync(connectionString, account.StateNamespace, account.Id, null, $"room-{index}", allowedUser: "user");
                        await inbox.ReceiveAsync(account, new(
                            $"message:{index}", "message", "group", new(null, $"room-{index}", null),
                            "user", null, $"message-{index}", null, "hello", DateTime.UtcNow), default);
                    }
                }
                await ReceiveAsync(await AccountAsync(busy.Id), 3);
                await ReceiveAsync(await AccountAsync(quiet.Id), 1);
                await ReceiveAsync(await AccountAsync(disabled.Id), 1);
                await ExecuteAsync(connectionString, "UPDATE users SET state='disabled' WHERE id=@id", disabled.Id);

                var active = await ChannelOwners.ActiveAsync(connectionString, default);
                Assert.Contains(busy.Id, active);
                Assert.Contains(quiet.Id, active);
                Assert.DoesNotContain(disabled.Id, active);
                Assert.DoesNotContain(unconnected.Id, active);

                // The backlog does not keep the other owner waiting: their one event is claimed first or second.
                var claimed = new List<Guid>();
                for (var attempt = 0; attempt < 16 && claimed.Count < 4; attempt++)
                    if (await inbox.ClaimAsync(default) is { } receipt && receipt.OwnerUserId == busy.Id | receipt.OwnerUserId == quiet.Id)
                        claimed.Add(receipt.OwnerUserId);
                Assert.Equal(4, claimed.Count);
                Assert.Contains(quiet.Id, claimed.Take(2));
                Assert.Equal(3, claimed.Count(owner => owner == busy.Id));
                Assert.Equal(1, await ScalarAsync<int>(connectionString,
                    "SELECT count(*)::integer FROM channel_inbound_events WHERE owner_user_id=@id AND status='received'", disabled.Id));
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                try
                {
                    if (factory is not null) await factory.DisposeAsync();
                    await PostgresTestSupport.DeleteUsers(connectionString, busy.Id, quiet.Id, disabled.Id, unconnected.Id);
                }
                catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
            }
        }
    }
}
