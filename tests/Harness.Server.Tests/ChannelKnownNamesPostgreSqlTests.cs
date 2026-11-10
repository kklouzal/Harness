using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelKnownNamesPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ANamelessVoiceSpeakerIsNamedFromTheirLatestStoredMessage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"known-names-{Guid.NewGuid():N}", "Known names"));
            DatabaseApplicationFactory? factory = null;
            Exception? primary = null;
            try
            {
                factory = new(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, account, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var names = factory.Services.GetRequiredService<ChannelKnownNames>();
                var context = new ChannelAccountContext(account, owner.Id, CloakChannelAdapter.Type,
                    JsonSerializer.SerializeToElement(new { }));

                Assert.Equal((null, null), await names.ReadAsync(owner.Id, account, "server", "kyle", CancellationToken.None));

                // Another server's nickname, then this server's: this server wins, and the latest one there.
                await AddTestRouteAsync(connectionString, owner.Id, account, "other-server", "channel", allowedUser: "kyle");
                await inbox.ReceiveAsync(context, Envelope("elsewhere", "kyle", "hi") with
                {
                    Address = new("other-server", "channel", null),
                    NativeUserDisplayName = "Kyle Elsewhere",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("old", "kyle", "hi") with
                {
                    NativeUserDisplayName = "Old Kyle",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("new", "kyle", "hi") with
                {
                    NativeUserDisplayName = "Kyle",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                await inbox.ReceiveAsync(context, Envelope("nameless", "kyle", "hi") with { NativeUserDisplayName = null },
                    CancellationToken.None);

                // A fresh reader (the earlier miss is cached for a while by design).
                var fresh = new ChannelKnownNames(factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                    TimeProvider.System);
                Assert.Equal(("Kyle", "schwi"), await fresh.ReadAsync(owner.Id, account, "server", "kyle", CancellationToken.None));
                Assert.Equal(("Kyle Elsewhere", "schwi"),
                    await fresh.ReadAsync(owner.Id, account, "other-server", "kyle", CancellationToken.None));
                Assert.Equal((null, null), await fresh.ReadAsync(owner.Id, account, "server", "nobody", CancellationToken.None));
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
                    throw new AggregateException("Known names test and owned cleanup failed.",
                        primary is null ? failures : new[] { primary }.Concat(failures));
            }
        }
    }
}
