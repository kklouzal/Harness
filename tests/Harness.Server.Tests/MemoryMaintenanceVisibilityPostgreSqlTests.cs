using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryMaintenanceVisibilityPostgreSqlCases
    {
        // What Memory status words for a queued routine (web/src/memoryStatus.ts describeRoutine): put back for a
        // busy or silent provider, a run waits about 30 seconds with no error and no attempt; after a failed attempt
        // it waits with the error and the count kept; the fifth failed attempt in a row ends it.
        [PostgreSqlFact]
        public async Task TheStatusShowsWhyAQueuedRunIsNotRunning()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-status-queued-{Guid.NewGuid():N}", "Maintenance Status Queued"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var store = new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared);
                await store.EnsureDueRunsAsync();
                async Task<(MemoryMaintenanceStore.MaintenanceRunStatus Run, double Wait)> Reported()
                {
                    var run = Assert.Single((await store.GetStatusAsync(owner.Id, agent)).Runs);
                    await using var connection = new NpgsqlConnection(connectionString);
                    await connection.OpenAsync();
                    await using var wait = new NpgsqlCommand("""
                        SELECT EXTRACT(EPOCH FROM available_at-clock_timestamp())::double precision
                        FROM memory_maintenance_runs WHERE owner_user_id=@owner AND agent_id=@agent;
                        UPDATE memory_maintenance_runs SET available_at=clock_timestamp()-interval '1 second'
                        WHERE owner_user_id=@owner AND agent_id=@agent AND status='pending';
                        """, connection);
                    wait.Parameters.AddWithValue("owner", owner.Id);
                    wait.Parameters.AddWithValue("agent", agent);
                    return (run, (double)(await wait.ExecuteScalarAsync())!);
                }

                var claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.Equal("processing", (await Reported()).Run.Status);
                Assert.True(await store.DeferAsync(claimed, BackgroundProviderLoadGate.RecheckDelay));
                var deferred = await Reported();
                Assert.Equal(("consolidate", "pending", 0, (string?)null),
                    (deferred.Run.Kind, deferred.Run.Status, deferred.Run.Attempts, deferred.Run.LastError));
                Assert.InRange(deferred.Wait, 20, 30.5);

                for (var attempt = 1; attempt < MemoryMaintenanceStore.MaxAttempts; attempt++)
                {
                    claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                    Assert.True(await store.FailOrRetryAsync(claimed, "provider_unavailable"));
                    var retrying = await Reported();
                    Assert.Equal(("pending", attempt, "provider_unavailable"),
                        (retrying.Run.Status, retrying.Run.Attempts, retrying.Run.LastError));
                    Assert.InRange(retrying.Wait, attempt * 30 - 10, attempt * 30 + 0.5);
                }
                claimed = Assert.IsType<MemoryMaintenanceStore.MaintenanceRun>(await store.ClaimAsync());
                Assert.True(await store.FailOrRetryAsync(claimed, "provider_unavailable"));
                var failed = (await Reported()).Run;
                Assert.Equal(("failed", MemoryMaintenanceStore.MaxAttempts, "provider_unavailable"),
                    (failed.Status, failed.Attempts, failed.LastError));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        // The Dream status backlog counts only what Dreaming can still read: a rewound message is never
        // dreamed, so it is not backlog, and a transcript whose only undreamed message was rewound is
        // not listed.
        [PostgreSqlFact]
        public async Task DreamStatusBacklogsExcludeRewoundMessages()
        {
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"maintenance-status-rewind-{Guid.NewGuid():N}", "Maintenance Status Rewind"));
            var agent = Guid.NewGuid(); var kept = Guid.NewGuid(); var rewound = Guid.NewGuid();
            try
            {
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'status', '');
                        INSERT INTO conversations (id, owner_user_id, agent_id, title)
                        VALUES (@kept, @owner, @agent, 'kept'), (@rewound, @owner, @agent, 'rewound');
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, transcript_hidden_by)
                        VALUES (gen_random_uuid(), @owner, @kept, 'user', 'visible fact', NULL),
                               (gen_random_uuid(), @owner, @kept, 'user', 'rewound fact', gen_random_uuid()),
                               (gen_random_uuid(), @owner, @rewound, 'user', 'only rewound', gen_random_uuid());
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", agent);
                    seed.Parameters.AddWithValue("kept", kept);
                    seed.Parameters.AddWithValue("rewound", rewound);
                    await seed.ExecuteNonQueryAsync();
                }
                var status = await new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared).GetStatusAsync(owner.Id, agent);
                Assert.Equal(1, status.DreamBacklog);
                var transcript = Assert.Single(status.Transcripts);
                Assert.Equal((kept, 1L), (transcript.ConversationId, transcript.BacklogMessages));
                // The storage page's Dream backlog is the same count across the owner's agents.
                var storage = await new StorageGovernanceStore(connectionString,
                    TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System).GetStatusAsync(owner.Id);
                Assert.Equal(1, storage.DreamBacklog);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
