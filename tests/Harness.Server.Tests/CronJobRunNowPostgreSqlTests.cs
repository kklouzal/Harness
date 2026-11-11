using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Run now, the chosen next run, and what the Cron view reads about a job (its conversation, a hold, an admitted one-shot).
public sealed partial class CronJobStorePostgreSqlTests
{
    private static CronJobStore Store(Microsoft.Extensions.Configuration.IConfiguration configuration) => new(configuration,
        new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()),
            new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));

    [PostgreSqlFact]
    public async Task RunNowAdmitsOneOccurrenceBesideTheCadenceAndRefusesWhileOneIsActive()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-run-now-{Guid.NewGuid():N}", "Cron Run Now User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = Store(configuration);
            var now = DateTime.UtcNow;
            var created = (await store.CreateAsync(owner.Id, agentId,
                new CronJobInput("Hourly check.", 3_600, 60, false, false, provider, provider.Model, null), now, token)).Job!;
            Assert.NotEqual(Guid.Empty, created.ConversationId);
            Assert.Null(created.Held);
            Assert.False(created.OneShotAdmitted);
            Assert.DoesNotContain(owner.Id, (await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.Equal(CronMutationStatus.NotFound, await store.RunNowAsync(owner.Id, Guid.NewGuid(), now, token));

            Assert.Equal(CronMutationStatus.Succeeded, await store.RunNowAsync(owner.Id, created.Id, now, token));
            var requested = (await store.GetAsync(owner.Id, created.Id, token))!;
            Assert.True(requested.Pending);
            Assert.Equal(created.NextRunAt, requested.NextRunAt);
            Assert.Equal(created.Revision, requested.Revision);
            // A second request while the first waits changes nothing.
            Assert.Equal(CronMutationStatus.Succeeded, await store.RunNowAsync(owner.Id, created.Id, now.AddSeconds(5), token));
            Assert.Contains(owner.Id, (await store.ReadScheduleAsync(now, TimeSpan.FromSeconds(5), token)).DueOwners);

            var queued = await store.ProcessOneAsync(owner.Id, now, token);
            Assert.NotNull(queued.QueuedRunId);
            var running = (await store.GetAsync(owner.Id, created.Id, token))!;
            Assert.False(running.Pending);
            Assert.Equal(created.NextRunAt, running.NextRunAt);
            Assert.Equal("queued", running.LastRun!.Status);
            Assert.Equal(queued.ConversationId, running.ConversationId);
            Assert.False((await store.ProcessOneAsync(owner.Id, now, token)).Progressed);
            Assert.Equal(CronMutationStatus.Active, await store.RunNowAsync(owner.Id, created.Id, now, token));

            await SetRunTerminal(connectionString, queued.QueuedRunId!.Value);
            Assert.Equal(CronMutationStatus.Succeeded, await store.RunNowAsync(owner.Id, created.Id, now, token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RunNowIsRefusedOnHoldAndForAnAdmittedOneShotAndTheListSaysWhy()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-run-held-{Guid.NewGuid():N}", "Cron Run Held User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        var providerId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        try
        {
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled,
                    display_order, embedding_dimensions, configuration)
                VALUES (@id, NULL, @name, 'llama.cpp', 'https://cron-run-held.invalid/', 'model', 30, TRUE,
                    (SELECT count(*)::integer FROM providers WHERE owner_user_id IS NULL), 8,
                    '{"baseUrl": "https://cron-run-held.invalid/", "embeddingDimensions": 8, "useFor": "both"}'::jsonb)
                """, connection))
            {
                insert.Parameters.AddWithValue("id", providerId);
                insert.Parameters.AddWithValue("name", $"Cron run held {providerId:N}");
                await insert.ExecuteNonQueryAsync(token);
            }
            var provider = (await new ProviderRegistryStore(configuration).GetAsync(owner.Id, providerId, token))!;
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = Store(configuration);
            var now = DateTime.UtcNow;
            var oneShot = (await store.CreateAsync(owner.Id, agentId,
                new CronJobInput("Once.", 3_600, 60, false, true, provider, provider.Model, null), now, token)).Job!;

            await using (var disable = new NpgsqlCommand("UPDATE providers SET enabled=FALSE WHERE id=@id", connection))
            {
                disable.Parameters.AddWithValue("id", providerId);
                await disable.ExecuteNonQueryAsync(token);
            }
            Assert.Equal(CronMutationStatus.Unavailable, await store.RunNowAsync(owner.Id, oneShot.Id, now, token));
            var held = Assert.Single((await store.ListAsync(owner.Id, agentId, token))!);
            Assert.Equal("provider", held.Held);
            Assert.False(held.Pending);

            await using (var enable = new NpgsqlCommand("UPDATE providers SET enabled=TRUE WHERE id=@id", connection))
            {
                enable.Parameters.AddWithValue("id", providerId);
                await enable.ExecuteNonQueryAsync(token);
            }
            Assert.Null((await store.GetAsync(owner.Id, oneShot.Id, token))!.Held);
            Assert.Equal(CronMutationStatus.Succeeded, await store.RunNowAsync(owner.Id, oneShot.Id, now, token));
            var queued = await store.ProcessOneAsync(owner.Id, now, token);
            Assert.NotNull(queued.QueuedRunId);
            await SetRunTerminal(connectionString, queued.QueuedRunId!.Value);
            // Its single occurrence was admitted: nothing more runs, also once that run has ended.
            Assert.True((await store.GetAsync(owner.Id, oneShot.Id, token))!.OneShotAdmitted);
            Assert.Equal(CronMutationStatus.Active, await store.RunNowAsync(owner.Id, oneShot.Id, now, token));
            Assert.False((await store.GetAsync(owner.Id, oneShot.Id, token))!.Pending);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            await using var delete = new NpgsqlCommand("DELETE FROM providers WHERE id=@id", connection);
            delete.Parameters.AddWithValue("id", providerId);
            await delete.ExecuteNonQueryAsync(token);
        }
    }

    [PostgreSqlFact]
    public async Task AChosenNextRunReplacesTheCadenceRuleOnlyWhenGiven()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"cron-next-run-{Guid.NewGuid():N}", "Cron Next Run User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var agentId = Guid.NewGuid();
            await InsertAgent(connectionString, owner.Id, agentId);
            var store = Store(configuration);
            // PostgreSQL keeps microseconds.
            var now = new DateTime(DateTime.UtcNow.Ticks / 10_000 * 10_000, DateTimeKind.Utc);
            var input = new CronJobInput("Daily at nine.", 86_400, 60, false, false, provider, provider.Model, null);
            var chosen = now.AddMinutes(10);
            var created = (await store.CreateAsync(owner.Id, agentId, input with { NextRunAt = chosen }, now, token)).Job!;
            Assert.Equal(chosen, created.NextRunAt);

            // An edit that names no next run keeps it while the cadence is unchanged...
            var edited = (await store.UpdateAsync(owner.Id, created.Id, created.Revision, input with { Prompt = "Daily at nine, revised." }, now, token)).Job!;
            Assert.Equal(chosen, edited.NextRunAt);
            // ...moves it when given...
            var moved = (await store.UpdateAsync(owner.Id, created.Id, edited.Revision, input with { NextRunAt = now.AddHours(3) }, now, token)).Job!;
            Assert.Equal(now.AddHours(3), moved.NextRunAt);
            // ...also together with a cadence change, which alone schedules one cadence from now.
            var both = (await store.UpdateAsync(owner.Id, created.Id, moved.Revision, input with { IntervalSeconds = 3_600, NextRunAt = now.AddHours(5) }, now, token)).Job!;
            Assert.Equal(now.AddHours(5), both.NextRunAt);
            var cadence = (await store.UpdateAsync(owner.Id, created.Id, both.Revision, input with { IntervalSeconds = 7_200 }, now, token)).Job!;
            Assert.Equal(now.AddSeconds(7_200), cadence.NextRunAt);

            // The cadence continues from the chosen time.
            await ForceDue(connectionString, created.Id, now.AddMinutes(-1));
            Assert.NotNull((await store.ProcessOneAsync(owner.Id, now, token)).QueuedRunId);
            Assert.Equal(now.AddMinutes(-1).AddSeconds(7_200), (await store.GetAsync(owner.Id, created.Id, token))!.NextRunAt);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }
}
