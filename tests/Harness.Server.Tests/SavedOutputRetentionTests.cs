using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SavedOutputRetentionTests
{
    private static readonly TimeSpan Old = SavedOutputRetention.Retention + TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Recent = SavedOutputRetention.Retention - TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // One saved file whose directory was made long ago; the file's age decides.
    private static string Save(string root, string path, TimeSpan age)
    {
        var file = Path.Combine(root, path);
        var directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "output");
        File.SetLastWriteTimeUtc(file, (Now - age).UtcDateTime);
        Directory.SetLastWriteTimeUtc(directory, (Now - TimeSpan.FromDays(400)).UtcDateTime);
        return file;
    }

    private static string Job(Guid conversation, Guid job) => ExecJobStore.JobOutputPath(conversation, job, "stdout.log");

    [Fact]
    public void AnOutputGoesAMonthAfterItsLastWriteAndNothingElseDoes()
    {
        var root = Directory.CreateTempSubdirectory("harness-saved-output-").FullName;
        try
        {
            var (conversation, live) = (Guid.NewGuid(), Guid.NewGuid());
            string[] expired =
            [
                Save(root, $".harness/exec-output/{Guid.NewGuid():N}/stdout.log", Old),
                Save(root, $".harness/mcp-output/{Guid.NewGuid():N}/result.json", Old),
                Save(root, Job(conversation, Guid.NewGuid()), Old)
            ];
            string[] kept =
            [
                Save(root, $".harness/exec-output/{Guid.NewGuid():N}/stdout.log", Recent),
                Save(root, $".harness/mcp-output/{Guid.NewGuid():N}/result.json", Recent),
                Save(root, Job(conversation, Guid.NewGuid()), Recent),
                // A service that has been quiet for a year may still write.
                Save(root, Job(conversation, live), TimeSpan.FromDays(365)),
                // Not Harness's names, and other directories beside them.
                Save(root, ".harness/exec-output/notes/stdout.log", Old),
                Save(root, ".harness/exec-jobs/notes/a/stdout.log", Old),
                Save(root, ".harness/exec-output/3F2504E04F8911D39A0C0305E82C3301/stdout.log", Old),
                Save(root, ".harness/exec-output/3f2504e04f8911d39a0c0305e82c3301 /stdout.log", Old),
                Save(root, $".harness/device-output/{Guid.NewGuid():N}/capture.png", Old),
                Save(root, ".harness/plans/plan.md", Old)
            ];
            // One stream was quiet, the other was written to lately.
            var half = Guid.NewGuid();
            kept = [.. kept, Save(root, Job(conversation, half), Recent),
                Save(root, ExecJobStore.JobOutputPath(conversation, half, "stderr.log"), Old)];

            Assert.Equal((3, null), SavedOutputRetention.Sweep(root, new HashSet<Guid> { live }, Now, TestContext.Current.CancellationToken));
            Assert.All(expired, file => Assert.False(Directory.Exists(Path.GetDirectoryName(file))));
            Assert.All(kept, file => Assert.True(File.Exists(file), file));
            Assert.Equal((0, null), SavedOutputRetention.Sweep(root, new HashSet<Guid> { live }, Now, TestContext.Current.CancellationToken));
            Assert.Equal((0, null), SavedOutputRetention.Sweep(Path.Combine(root, "missing"), new HashSet<Guid>(), Now, TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AnEntryThatFailsOrHasAnImpossibleTimeDoesNotKeepTheOthers()
    {
        // tmpfs keeps times past the year 9999, as other filesystems may; ext4 cuts them off.
        var root = Directory.CreateDirectory(Path.Combine(Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath(), $"harness-saved-output-{Guid.NewGuid():N}")).FullName;
        string[] closed = [];
        try
        {
            var conversation = Guid.NewGuid();
            var future = Save(root, $".harness/exec-output/{Guid.NewGuid():N}/stdout.log", Old);
            using (var touch = System.Diagnostics.Process.Start("touch", ["-d", "@300000000000", future])) touch.WaitForExit();
            closed = [Save(root, $".harness/exec-output/{Guid.NewGuid():N}/stdout.log", Old), Save(root, Job(Guid.NewGuid(), Guid.NewGuid()), Old),
                Save(root, Job(conversation, Guid.NewGuid()), Old)];
            closed = [Path.GetDirectoryName(closed[0])!, Path.GetDirectoryName(Path.GetDirectoryName(closed[1]))!, Path.GetDirectoryName(closed[2])!];
            string[] expired = [.. Enumerable.Range(0, 8).SelectMany(_ => new[]
            {
                Save(root, $".harness/exec-output/{Guid.NewGuid():N}/stdout.log", Old),
                Save(root, $".harness/mcp-output/{Guid.NewGuid():N}/result.json", Old),
                Save(root, Job(conversation, Guid.NewGuid()), Old), Save(root, Job(Guid.NewGuid(), Guid.NewGuid()), Old)
            })];
            foreach (var directory in closed) File.SetUnixFileMode(directory, UnixFileMode.None);

            var (removed, failure) = SavedOutputRetention.Sweep(root, new HashSet<Guid>(), Now, TestContext.Current.CancellationToken);
            Assert.Equal(expired.Length, removed);
            Assert.NotNull(failure);
            Assert.All(expired, file => Assert.False(File.Exists(file), file));
            Assert.True(File.Exists(future));
        }
        finally
        {
            foreach (var directory in closed.Where(Directory.Exists)) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LinksAreNotFollowed()
    {
        var root = Directory.CreateTempSubdirectory("harness-saved-output-").FullName;
        try
        {
            var outside = Save(root, $"elsewhere/{Guid.NewGuid():N}/stdout.log", Old);
            var linked = Path.Combine(root, ".harness/exec-output");
            Directory.CreateDirectory(linked);
            Directory.CreateSymbolicLink(Path.Combine(linked, Guid.NewGuid().ToString("N")), Path.GetDirectoryName(outside)!);
            Directory.CreateSymbolicLink(Path.Combine(root, ".harness/mcp-output"), Path.Combine(root, "elsewhere"));
            Assert.Equal((0, null), SavedOutputRetention.Sweep(root, new HashSet<Guid>(), Now, TestContext.Current.CancellationToken));
            Assert.True(File.Exists(outside));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [PostgreSqlFact]
    public async Task EveryAgentAndWorktreeIsSweptExceptRunningJobsAndOfflineShares()
    {
        var token = TestContext.Current.CancellationToken;
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"saved-output-{Guid.NewGuid():N}", "Saved Output");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var root = Directory.CreateTempSubdirectory("harness-saved-output-").FullName;
        var workspaces = TestWorkspaces.Create(root);
        var (broken, agent, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (project, offlineProject, coding, offlineCoding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (running, unsettled, ended, neverStarted, endedLately) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var blocked = Path.Combine(workspaces.OwnerRoot(owner.Id), $"{broken:D}/.harness/exec-output");
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@broken, @owner, 'broken', ''), (@agent, @owner, 'agent', '');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                        SELECT id, @owner, @agent, 'fixture' FROM unnest(ARRAY[@conversation, @coding, @offline_coding]) AS id;
                    INSERT INTO projects (id, owner_user_id, name, default_branch, state)
                        VALUES (@project, @owner, 'Local', 'main', 'creating'), (@offline_project, @owner, 'Share', 'main', 'creating');
                    INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state)
                        VALUES (@coding, @project, @owner, @agent, 'harness/one', repeat('a', 40), 'present'),
                               (@offline_coding, @offline_project, @owner, @agent, 'harness/two', repeat('a', 40), 'present');
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, execution_scope_id, started_at, completed_at)
                        VALUES (@run, @owner, @conversation, 'succeeded',
                            (SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'),
                            clock_timestamp(), clock_timestamp());
                    WITH job AS (SELECT id, ordinality AS n FROM unnest(ARRAY[@running, @unsettled, @ended, @never_started, @ended_lately]) WITH ORDINALITY AS t(id, ordinality)),
                    tool AS (INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                            provider_call_id, command, status, stdout, stderr, exit_code, requested_at, completed_at)
                        SELECT id, @owner, @agent, @conversation, @run, n, n, 'call_' || n, 'true', 'succeeded', '', '', 0,
                            clock_timestamp(), clock_timestamp() FROM job)
                    INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command, status,
                            started_at, completed_at, exit_code, process_settled_at)
                        SELECT id, @owner, @agent, @conversation, @run, id, 'true',
                            CASE n WHEN 1 THEN 'running' WHEN 4 THEN 'cancelled' ELSE 'succeeded' END,
                            CASE WHEN n <> 4 THEN clock_timestamp() - interval '90 days' END,
                            CASE WHEN n = 5 THEN clock_timestamp() WHEN n > 1 THEN clock_timestamp() - interval '31 days' END,
                            CASE WHEN n IN (2, 3, 5) THEN 0 END, CASE WHEN n IN (3, 5) THEN clock_timestamp() END FROM job;
                    """, connection);
                foreach (var (name, value) in new[] { ("owner", owner.Id), ("broken", broken), ("agent", agent), ("conversation", conversation),
                    ("coding", coding), ("offline_coding", offlineCoding), ("project", project), ("offline_project", offlineProject), ("run", run),
                    ("running", running), ("unsettled", unsettled), ("ended", ended), ("never_started", neverStarted), ("ended_lately", endedLately) })
                    seed.Parameters.AddWithValue(name, value);
                await seed.ExecuteNonQueryAsync(token);
            }
            var agentRoot = Path.Combine(workspaces.OwnerRoot(owner.Id), agent.ToString("D"));
            var worktree = Path.Combine(workspaces.OwnerRoot(owner.Id), ExecutionRootLayout.WorktreeRelativePath(project, coding));
            var offline = Path.Combine(workspaces.OwnerRoot(owner.Id), ExecutionRootLayout.WorktreeRelativePath(offlineProject, offlineCoding));
            string[] expired =
            [
                Save(agentRoot, Job(conversation, ended), Old), Save(agentRoot, Job(conversation, neverStarted), Old),
                // Of a conversation that was deleted since.
                Save(agentRoot, Job(Guid.NewGuid(), Guid.NewGuid()), Old),
                Save(worktree, $".harness/exec-output/{Guid.NewGuid():N}/stderr.log", Old)
            ];
            string[] kept =
            [
                Save(agentRoot, Job(conversation, running), Old), Save(agentRoot, Job(conversation, unsettled), Old),
                Save(agentRoot, Job(conversation, endedLately), Old),
                Save(offline, $".harness/exec-output/{Guid.NewGuid():N}/stderr.log", Old)
            ];
            Directory.CreateDirectory(blocked);
            File.SetUnixFileMode(blocked, UnixFileMode.None);
            var roots = new ExecutionRootResolver(workspaces, new CodingStore(configuration), new OneOffline(offlineProject));

            var retention = new SavedOutputRetention(configuration, roots, TimeProvider.System, NullLogger<SavedOutputRetention>.Instance);
            Assert.True(await retention.RunAsync(token) >= expired.Length); // Other tests' accounts share the database.
            Assert.All(expired, file => Assert.False(File.Exists(file), file));
            Assert.All(kept, file => Assert.True(File.Exists(file), file));
        }
        finally
        {
            if (Directory.Exists(blocked)) File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class OneOffline(Guid offline) : IProjectTreeGate
    {
        public Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
            projectId == offline ? throw new ProjectStorageOfflineException(projectId, "The test share is unreachable.") : Task.CompletedTask;
    }
}
