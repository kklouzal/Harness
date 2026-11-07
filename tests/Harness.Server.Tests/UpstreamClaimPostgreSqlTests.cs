using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Upstream fetch and pull-request claims across two owners, as the serving role (row-level security applies), on a
/// private schema so no other test's due rows take part.
/// </summary>
public sealed class UpstreamClaimPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // One claim pass leases every due row of both owners, each lease names its own row's owner, and a leased row is
    // not claimed again while its lease holds (coding G9).
    [PostgreSqlFact]
    public async Task FetchAndPullRequestClaimsServeEachOwnerUnderItsOwnIdentity()
    {
        var alice = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "upstream-alice", "Alice"), Token);
        var bob = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(schema.ConnectionString, "upstream-bob", "Bob"), Token);
        var projects = new Dictionary<Guid, Guid>();
        var conversations = new Dictionary<Guid, Guid>();
        await using (var connection = new NpgsqlConnection(schema.ConnectionString))
        {
            await connection.OpenAsync(Token);
            foreach (var owner in new[] { alice.Id, alice.Id, bob.Id, bob.Id })
            {
                var project = Guid.NewGuid();
                var agent = Guid.NewGuid();
                var conversation = Guid.NewGuid();
                projects[project] = owner;
                conversations[conversation] = owner;
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Work');
                    INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit)
                        VALUES (@project, @owner, @name, 'main', 'ready', repeat('a', 40));
                    INSERT INTO project_upstreams (project_id, owner_user_id, repository_owner, repository_name, default_branch,
                            branch_prefix, next_fetch_at)
                        VALUES (@project, @owner, 'octo', 'repo', 'main', 'harness/', clock_timestamp() - interval '1 minute');
                    """, connection);
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("owner", owner);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("project", project);
                seed.Parameters.AddWithValue("name", "Project " + project.ToString("N")[..8]);
                await seed.ExecuteNonQueryAsync(Token);
                await SeedPullRequestAsync(connection, conversation, project, owner);
            }
        }
        var store = new UpstreamStore(PostgresTestSupport.Configuration(schema.RuntimeConnectionString, "unused", "unused"));

        var fetches = await store.ClaimFetchesAsync(16, Token);
        Assert.Equal(projects.Keys.Order(), fetches.Select(lease => lease.ProjectId).Order());
        Assert.All(fetches, lease => Assert.Equal(projects[lease.ProjectId], lease.OwnerUserId));
        Assert.Empty(await store.ClaimFetchesAsync(16, Token));

        var pulls = await store.ClaimPullRequestsAsync(16, Token);
        Assert.Equal(conversations.Keys.Order(), pulls.Select(lease => lease.Key).Order());
        Assert.All(pulls, lease => Assert.Equal(conversations[lease.Key], lease.OwnerUserId));
        Assert.All(pulls, lease => Assert.Equal(projects.Single(project => project.Value == lease.OwnerUserId
            && project.Key == lease.ProjectId).Key, lease.ProjectId));
        Assert.Empty(await store.ClaimPullRequestsAsync(16, Token));
    }

    private static async Task SeedPullRequestAsync(NpgsqlConnection connection, Guid conversation, Guid project, Guid owner)
    {
        await using var seed = new NpgsqlCommand("""
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
            SELECT @conversation, @project, @owner, agent_id, 'harness/' || left(@conversation::text, 8), repeat('a', 40), 'present'
            FROM conversations WHERE id=@conversation;
            INSERT INTO project_pull_requests (conversation_id, project_id, owner_user_id, remote_branch, next_poll_at)
            VALUES (@conversation, @project, @owner, 'harness/' || left(@conversation::text, 8), clock_timestamp() - interval '1 minute');
            """, connection);
        seed.Parameters.AddWithValue("conversation", conversation);
        seed.Parameters.AddWithValue("project", project);
        seed.Parameters.AddWithValue("owner", owner);
        await seed.ExecuteNonQueryAsync(Token);
    }
}
