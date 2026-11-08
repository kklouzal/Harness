using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

[Collection(InstanceScope.Name)]
public sealed class SkillLearningCallPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDisabledSnapshotCannotRegisterOrChargeAnInferenceAttempt(bool disabled)
    {
        await using var fixture = await Fixture.Create();
        if (disabled)
        {
            await using var connection = new NpgsqlConnection(fixture.BaseConnectionString);
            await connection.OpenAsync(fixture.Token);
            await using var disable = new NpgsqlCommand("UPDATE providers SET enabled=FALSE WHERE id=@id", connection);
            disable.Parameters.AddWithValue("id", fixture.Provider);
            await disable.ExecuteNonQueryAsync(fixture.Token);
        }
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => fixture.Store.BeginCallAsync(
            fixture.Job, disabled ? fixture.Provider : Guid.NewGuid(), fixture.Token));
        await fixture.AssertNoDispatch();
    }

    [PostgreSqlFact]
    public async Task OwnerLockedDeletionWinsBeforeRegistrationAndNoProviderWorkIsCharged()
    {
        await using var fixture = await Fixture.Create();
        await using var ownerConnection = new NpgsqlConnection(fixture.BaseConnectionString);
        await ownerConnection.OpenAsync(fixture.Token);
        await using var transaction = await ownerConnection.BeginTransactionAsync(fixture.Token);
        await using (var ownerGate = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR UPDATE", ownerConnection, transaction))
        {
            ownerGate.Parameters.AddWithValue("owner", fixture.Owner.Id);
            Assert.Equal(fixture.Owner.Id, await ownerGate.ExecuteScalarAsync(fixture.Token));
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var registering = fixture.Store.BeginCallAsync(fixture.Job, fixture.Provider, deadline.Token);
        try
        {
            await using var watcher = new NpgsqlConnection(fixture.BaseConnectionString);
            await watcher.OpenAsync(deadline.Token);
            // Prove the actual storage barrier rather than inferring a race
            // from task scheduling or a sleep duration.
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
            await using (var deletion = new NpgsqlCommand("DELETE FROM providers WHERE id=@id AND owner_user_id IS NULL", ownerConnection, transaction))
            {
                deletion.Parameters.AddWithValue("id", fixture.Provider);
                Assert.Equal(1, await deletion.ExecuteNonQueryAsync(deadline.Token));
            }
            await transaction.CommitAsync(deadline.Token);
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => registering);
            await fixture.AssertNoDispatch();
        }
        finally
        {
            await deadline.CancelAsync();
            try { await registering; }
            catch (ProviderUnavailableException) { }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string BaseConnectionString { get; init; }
        internal required string ApplicationName { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required Guid Provider { get; init; }
        internal required SkillLearningStore Store { get; init; }
        internal required SkillLearningJob Job { get; init; }
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal static async Task<Fixture> Create()
        {
            var cs = InstanceScope.ConnectionString!;
            var name = "skill-registration-" + Guid.NewGuid().ToString("N");
            var scoped = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = name }.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(scoped, name, "Skill registration owner");
            var token = TestContext.Current.CancellationToken;
            // On the instance connection string itself, so the instance is reset and imported for this test; the
            // ApplicationName copy would inherit the previous test's defaults, and the seed copies the instance Chat default.
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, name, "Skill registration owner"), token);
            try
            {
                var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var provider = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync(token);
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Registration fixture','');
                        INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Registration');
                        INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                            VALUES(gen_random_uuid(),@owner,@conversation,'user','Owned original evidence for registration.');
                        INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,configuration,display_order)
                        SELECT @provider,NULL,'Old independent snapshot',p.type,p.base_url,p.model,
                            p.request_timeout_seconds,TRUE,p.configuration,0
                        FROM provider_defaults defaults JOIN providers p ON p.id=defaults.default_chat_provider_id
                        WHERE defaults.owner_user_id IS NULL;
                        """, connection);
                    seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("conversation", conversation);
                    seed.Parameters.AddWithValue("owner", owner.Id); seed.Parameters.AddWithValue("provider", provider);
                    await seed.ExecuteNonQueryAsync(token);
                }
                var catalog = new SkillStore(cs); var store = new SkillLearningStore(configuration, catalog);
                await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, token);
                await store.RequestHistoryAsync(owner.Id, agent, token);
                var job = Assert.IsType<SkillLearningJob>(await store.NextAsync(token));
                Assert.Equal(owner.Id, job.Owner);
                return new()
                {
                    BaseConnectionString = cs,
                    ApplicationName = name,
                    Owner = owner,
                    Provider = provider,
                    Store = store,
                    Job = job
                };
            }
            catch { await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }

        internal async Task AssertNoDispatch()
        {
            await using var connection = new NpgsqlConnection(BaseConnectionString);
            await connection.OpenAsync(Token);
            await using var proof = new NpgsqlCommand("""
                SELECT attempts,(SELECT count(*) FROM skill_learning_calls WHERE job_id=@job)
                FROM skill_learning_jobs WHERE id=@job;
                """, connection);
            proof.Parameters.AddWithValue("job", Job.Id);
            await using var reader = await proof.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(0, reader.GetInt32(0)); Assert.Equal(0L, reader.GetInt64(1));
        }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(BaseConnectionString, Owner.Id));
    }
}
