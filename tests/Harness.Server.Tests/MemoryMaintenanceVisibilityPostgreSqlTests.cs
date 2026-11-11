using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{

    /// <summary>One of MemoryMaintenanceStorePostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MemoryMaintenanceVisibilityPostgreSqlCases
    {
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
