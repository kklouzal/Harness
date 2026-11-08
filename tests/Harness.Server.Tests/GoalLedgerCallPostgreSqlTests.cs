using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class GoalLedgerStorePostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDisabledGoalSnapshotCannotRegisterNewPendingWork(bool disabled)
    {
        await using var fixture = await GoalRegistrationFixture.Create();
        var snapshot = fixture.Provider;
        if (disabled)
            await fixture.Sql("UPDATE providers SET enabled=FALSE WHERE id=@provider");
        else
            snapshot = snapshot with { Id = Guid.NewGuid() };
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.Begin(snapshot));
        await fixture.AssertNoAttempt();
        // The failed registration does not consume the original source window.
        await fixture.Sql("UPDATE providers SET enabled=TRUE WHERE id=@provider");
        var accepted = await fixture.Begin(fixture.Provider);
        Assert.True(accepted.HasNewEvents);
        Assert.Equal("Original registration evidence.", accepted.SourceUserContent);
    }

    [PostgreSqlFact]
    public async Task AlreadyObservedReplayDoesNotRequireAnEnabledHistoricalGoalProvider()
    {
        await using var fixture = await GoalRegistrationFixture.Create();
        var source = await fixture.Begin(fixture.Provider);
        await fixture.Store.ApplyAsync(source, fixture.Owner.Id, fixture.Conversation,
            GoalLedgerTestDelta.ForLedger(source, new("Continue", [new("Finish", "active", [])])),
            null, fixture.Token);
        await fixture.Sql("UPDATE providers SET enabled=FALSE WHERE id=@provider");
        var replay = await fixture.Begin(fixture.Provider);
        Assert.False(replay.HasNewEvents);
        Assert.Equal(Guid.Empty, replay.AttemptId);
        await using var connection = new NpgsqlConnection(fixture.BaseConnectionString);
        await connection.OpenAsync(fixture.Token);
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation", connection);
        count.Parameters.AddWithValue("conversation", fixture.Conversation);
        Assert.Equal(1L, await count.ExecuteScalarAsync(fixture.Token));
    }

    [PostgreSqlFact]
    public async Task OwnerLockedGoalProviderDeletionWinsBeforePendingRegistration()
    {
        await using var fixture = await GoalRegistrationFixture.Create();
        await using var ownerConnection = new NpgsqlConnection(fixture.BaseConnectionString);
        await ownerConnection.OpenAsync(fixture.Token);
        await using var transaction = await ownerConnection.BeginTransactionAsync(fixture.Token);
        await using (var gate = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR UPDATE", ownerConnection, transaction))
        {
            gate.Parameters.AddWithValue("owner", fixture.Owner.Id);
            Assert.Equal(fixture.Owner.Id, await gate.ExecuteScalarAsync(fixture.Token));
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var registering = fixture.Store.BeginAsync(fixture.Owner.Id, fixture.Conversation, fixture.Run,
            false, fixture.Provider, deadline.Token);
        try
        {
            await using var watcher = new NpgsqlConnection(fixture.BaseConnectionString);
            await watcher.OpenAsync(deadline.Token);
            while (true)
            {
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                        WHERE application_name=@name AND wait_event_type='Lock');
                    """, watcher);
                waiting.Parameters.AddWithValue("name", fixture.ApplicationName);
                if (await waiting.ExecuteScalarAsync(deadline.Token) is true) break;
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
            }
            await using (var deletion = new NpgsqlCommand(
                "DELETE FROM providers WHERE id=@provider AND owner_user_id IS NULL", ownerConnection, transaction))
            {
                deletion.Parameters.AddWithValue("provider", fixture.Provider.Id);
                Assert.Equal(1, await deletion.ExecuteNonQueryAsync(deadline.Token));
            }
            await transaction.CommitAsync(deadline.Token);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => registering);
            await fixture.AssertNoAttempt();
        }
        finally
        {
            await deadline.CancelAsync();
            try { await registering; }
            catch (ProviderUnavailableException) { }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    private sealed class GoalRegistrationFixture : IAsyncDisposable
    {
        internal required string BaseConnectionString { get; init; }
        internal required string ApplicationName { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required Guid Conversation { get; init; }
        internal required Guid Run { get; init; }
        internal required ProviderConfig Provider { get; init; }
        internal required GoalLedgerStore Store { get; init; }
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal Task<GoalLedgerObservationSource> Begin(ProviderConfig provider) => Store.BeginAsync(
            Owner.Id, Conversation, Run, false, provider, Token);

        internal static async Task<GoalRegistrationFixture> Create()
        {
            var cs = InstanceScope.ConnectionString!;
            var name = "goal-registration-" + Guid.NewGuid().ToString("N");
            var scoped = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = name }.ConnectionString;
            var config = PostgresTestSupport.Configuration(scoped, name, "Goal registration owner");
            var token = TestContext.Current.CancellationToken;
            // Initialized on the instance connection string itself, so the instance is reset and imported for this test
            // (TestDatabase recognizes it by that string; the ApplicationName copy would inherit the previous test's
            // defaults, and the seed below copies the instance Chat default).
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, name, "Goal registration owner"), token);
            try
            {
                var (conversation, run) = await InsertRunningConversationAsync(cs, owner.Id, "Original registration evidence.");
                var providerId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync(token);
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,configuration,display_order)
                        SELECT @provider,NULL,'Independent goal snapshot',p.type,p.base_url,p.model,
                            p.request_timeout_seconds,TRUE,p.configuration,0
                        FROM provider_defaults defaults JOIN providers p ON p.id=defaults.default_chat_provider_id
                        WHERE defaults.owner_user_id IS NULL;
                        """, connection);
                    seed.Parameters.AddWithValue("provider", providerId); seed.Parameters.AddWithValue("owner", owner.Id);
                    await seed.ExecuteNonQueryAsync(token);
                }
                var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config)
                    .GetAsync(owner.Id, providerId, token));
                return new()
                {
                    BaseConnectionString = cs,
                    ApplicationName = name,
                    Owner = owner,
                    Conversation = conversation,
                    Run = run,
                    Provider = provider,
                    Store = new(config)
                };
            }
            catch { await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }

        internal async Task Sql(string sql)
        {
            await using var connection = new NpgsqlConnection(BaseConnectionString);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("provider", Provider.Id);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task AssertNoAttempt()
        {
            await using var connection = new NpgsqlConnection(BaseConnectionString);
            await connection.OpenAsync(Token);
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation;
                """, connection);
            count.Parameters.AddWithValue("conversation", Conversation);
            Assert.Equal(0L, await count.ExecuteScalarAsync(Token));
        }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(BaseConnectionString, Owner.Id));
    }
}
