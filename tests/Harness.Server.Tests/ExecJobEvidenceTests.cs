using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobEvidenceTests
{
    [PostgreSqlFact]
    public async Task SnapshotIsOwnerScopedBoundedAndImmutableWithUnavailableMissingLogs()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            fixture.ConnectionString, $"other-evidence-{Guid.NewGuid():N}", "Other evidence owner"));
        try
        {
            var store = new SkillStore(fixture.ConnectionString);
            await store.SetModeAsync(other.Id, SkillMode.Active, token);
            var job = await fixture.Job("succeeded", true);
            var relative = ExecJobStore.JobOutputPath(fixture.Conversation, job, "stdout.log");
            var path = Path.Combine(fixture.Workspaces.EnsureAgentWorkspace(fixture.Owner, fixture.Agent), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, new string('a', 9000) + "END", token);
            await fixture.Execute("UPDATE exec_jobs SET stdout_path=@path,stdout_bytes=9003 WHERE id=@job", job, relative);
            await fixture.Execute("UPDATE exec_jobs SET stderr_path=@path WHERE id=@job", job,
                ExecJobStore.JobOutputPath(fixture.Conversation, job, "stderr.log"));
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
            Assert.Null(await fixture.Snapshot(job)); // Another owner's mode grants no collection authority.
            await store.SetModeAsync(fixture.Owner, SkillMode.Disabled, token);
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
            Assert.Null(await fixture.Snapshot(job));
            await store.SetModeAsync(fixture.Owner, SkillMode.Shadow, token);
            await fixture.RequestHistory();
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
            var original = Assert.IsType<string>(await fixture.Snapshot(job));
            using (var snapshot = JsonDocument.Parse(original))
            {
                var root = snapshot.RootElement;
                Assert.Equal(job, root.GetProperty("job_id").GetGuid());
                Assert.True(root.GetProperty("output_finalized").GetBoolean());
                var stdout = root.GetProperty("stdout");
                Assert.True(stdout.GetProperty("available").GetBoolean());
                Assert.True(stdout.GetProperty("truncated").GetBoolean());
                Assert.Equal(9003, stdout.GetProperty("bytes").GetInt64());
                Assert.Equal(8192, stdout.GetProperty("tail").GetString()!.Length);
                Assert.EndsWith("END", stdout.GetProperty("tail").GetString());
                Assert.False(root.GetProperty("stderr").GetProperty("available").GetBoolean());
            }
            await File.WriteAllTextAsync(path, "MUTATED", token);
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
            Assert.Equal(original, await fixture.Snapshot(job));
            await fixture.Execute("UPDATE exec_jobs SET learning_evidence=NULL WHERE id=@job", job);
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
            Assert.Null(await fixture.Snapshot(job)); // Retired evidence is not recollected.

        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, other.Id); }
    }

    [PostgreSqlFact]
    public async Task UndrainedCaptureDoesNotInventTerminalOutput()
    {
        foreach (var (status, started, captured) in new[] {
            ("queued", false, false), ("running", true, false), ("cancelled", true, false),
            ("cancelled", false, true), ("interrupted", true, true) })
        {
            await using var fixture = await Fixture.Create();
            var token = TestContext.Current.CancellationToken;
            await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Active, token);
            var job = await fixture.Job(status, started);
            await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, false, token);
            var evidence = await fixture.Snapshot(job);
            if (!captured) { Assert.Null(evidence); continue; }
            using var snapshot = JsonDocument.Parse(Assert.IsType<string>(evidence));
            Assert.Equal(status, snapshot.RootElement.GetProperty("status").GetString());
            Assert.False(snapshot.RootElement.GetProperty("output_finalized").GetBoolean());
            Assert.Equal(JsonValueKind.Null, snapshot.RootElement.GetProperty("stdout").ValueKind);
            Assert.Equal(JsonValueKind.Null, snapshot.RootElement.GetProperty("stderr").ValueKind);
            Assert.Equal(JsonValueKind.Null, snapshot.RootElement.GetProperty("exit_code").ValueKind);
        }
    }

    [PostgreSqlFact]
    public async Task HistoricalCompletionRequiresExplicitHistoryEnrollment()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        var job = await fixture.Job("succeeded", true);
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Shadow, token);
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token);
        Assert.Null(await fixture.Snapshot(job));
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, false, token);
        Assert.Null(await fixture.Snapshot(job));
        await fixture.RequestHistory();
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token);
        using var snapshot = JsonDocument.Parse(Assert.IsType<string>(await fixture.Snapshot(job)));
        Assert.Equal("retained_log_observation", snapshot.RootElement.GetProperty("provenance").GetString());
        Assert.False(snapshot.RootElement.GetProperty("output_finalized").GetBoolean());
    }

    private sealed class CodingBinding(Guid conversation) : ICodingRootSource
    {
        internal Guid Project { get; } = Guid.NewGuid();

        public Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult(conversationId == conversation ? new CodingRootBinding(Project, conversation, CodingMode.Build) : null);

        public Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);
    }

    private sealed class OfflineTrees : IProjectTreeGate
    {
        public Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
            throw new ProjectStorageOfflineException(projectId, "The share did not answer.");
    }

    [PostgreSqlFact]
    public async Task AnUnavailableRootLeavesEvidencePendingAsAnIOFailureNotAWorkerCrash()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Active, token);
        var job = await fixture.Job("execution_failed", true);
        var offline = new ExecutionRootResolver(fixture.Workspaces, new CodingBinding(fixture.Conversation), new OfflineTrees());
        // The worker reports IOException from capture and keeps running; before, the offline
        // share's InvalidOperationException escaped and stopped the background job service.
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            ExecJobEvidence.CaptureAsync(fixture.ConnectionString, offline, fixture.Owner, job, true, token));
        Assert.IsType<ProjectStorageOfflineException>(failure.InnerException);
        await Assert.ThrowsAsync<IOException>(() => ExecJobEvidence.BackfillAsync(fixture.ConnectionString, offline, token));
        Assert.Null(await fixture.Snapshot(job));
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
        Assert.NotNull(await fixture.Snapshot(job)); // Still pending, so captured once the root is available.
    }

    [PostgreSqlFact]
    public async Task RecoveryCapturesOnlyPreexistingStartedCancellationWithoutClaimingDrainedOutput()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Active, token);
        var job = await fixture.Job("cancelled", true);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        await using var startedQuery = new NpgsqlCommand("SELECT started_at FROM exec_jobs WHERE id=@job", connection);
        startedQuery.Parameters.AddWithValue("job", job);
        var startedAt = Assert.IsType<DateTime>(await startedQuery.ExecuteScalarAsync(token));

        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token);
        Assert.Null(await fixture.Snapshot(job));
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token, startedAt);
        Assert.Null(await fixture.Snapshot(job));
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, false, token, startedAt);
        Assert.Null(await fixture.Snapshot(job));

        // PostgreSQL timestamps resolve microseconds. Only strictly older starts
        // belong to the recovered generation; equal timestamps remain ineligible.
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token, startedAt.AddTicks(10));
        using var snapshot = JsonDocument.Parse(Assert.IsType<string>(await fixture.Snapshot(job)));
        var root = snapshot.RootElement;
        Assert.Equal("cancelled", root.GetProperty("status").GetString());
        Assert.False(root.GetProperty("output_finalized").GetBoolean());
        Assert.Equal("retained_log_observation", root.GetProperty("provenance").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("exit_code").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("stdout").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("stderr").ValueKind);
    }

    [PostgreSqlFact]
    public async Task SettledUnknownCancellationCanRecoverSnapshotWithoutInventingOutputFinality()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Active, token);
        var job = await fixture.Job("cancelled", true);
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token);
        Assert.Null(await fixture.Snapshot(job));

        // The worker settled after a lost/cancelled runtime response. This durable
        // marker permits retrying evidence persistence, but proves no output drain.
        await fixture.Execute("UPDATE exec_jobs SET output_drained=false WHERE id=@job", job);
        await ExecJobEvidence.BackfillAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), token);
        var original = Assert.IsType<string>(await fixture.Snapshot(job));
        using (var snapshot = JsonDocument.Parse(original))
        {
            var root = snapshot.RootElement;
            Assert.Equal("cancelled", root.GetProperty("status").GetString());
            Assert.False(root.GetProperty("output_finalized").GetBoolean());
            Assert.Equal("retained_log_observation", root.GetProperty("provenance").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("stdout").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("stderr").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("exit_code").ValueKind);
        }
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
        Assert.Equal(original, await fixture.Snapshot(job));
    }

    [PostgreSqlFact]
    public async Task ReplacedWorkspaceDoesNotBlockMetadataCaptureOrCreateRuntimeFiles()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Shadow, token);
        var job = await fixture.Job("succeeded", true);
        Directory.CreateDirectory(fixture.Workspaces.OwnerRoot(fixture.Owner));
        var replaced = Path.Combine(fixture.Workspaces.OwnerRoot(fixture.Owner), fixture.Agent.ToString("D"));
        await File.WriteAllTextAsync(replaced, "replacement file", token);
        await fixture.Execute("UPDATE exec_jobs SET stdout_path=@path WHERE id=@job", job,
            ExecJobStore.JobOutputPath(fixture.Conversation, job, "stdout.log"));
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, false, token);
        using var snapshot = JsonDocument.Parse(Assert.IsType<string>(await fixture.Snapshot(job)));
        Assert.False(snapshot.RootElement.GetProperty("stdout").GetProperty("available").GetBoolean());
        Assert.Equal("replacement file", await File.ReadAllTextAsync(replaced, token));
        Assert.False(Directory.Exists(Path.Combine(replaced, ".home")));
    }

    [PostgreSqlFact]
    public async Task BinaryLogBytesHaveAnExplicitJsonbSafeTextRepresentation()
    {
        await using var fixture = await Fixture.Create();
        var token = TestContext.Current.CancellationToken;
        await new SkillStore(fixture.ConnectionString).SetModeAsync(fixture.Owner, SkillMode.Shadow, token);
        var job = await fixture.Job("succeeded", true);
        var relative = ExecJobStore.JobOutputPath(fixture.Conversation, job, "stdout.log");
        var full = Path.Combine(fixture.Workspaces.EnsureAgentWorkspace(fixture.Owner, fixture.Agent), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllBytesAsync(full, [65, 0, 255, 66], token);
        await fixture.Execute("UPDATE exec_jobs SET stdout_path=@path,stdout_bytes=4 WHERE id=@job", job, relative);
        await ExecJobEvidence.CaptureAsync(fixture.ConnectionString, fixture.Workspaces.AgentRoots(), fixture.Owner, job, true, token);
        using var snapshot = JsonDocument.Parse(Assert.IsType<string>(await fixture.Snapshot(job)));
        var stdout = snapshot.RootElement.GetProperty("stdout");
        Assert.Equal("utf8_replacement", stdout.GetProperty("text_encoding").GetString());
        Assert.Equal("A\uFFFD\uFFFDB", stdout.GetProperty("tail").GetString());
        Assert.Equal(4, stdout.GetProperty("bytes").GetInt64());
    }

    private sealed class Fixture(string connectionString, Guid owner, Guid agent, Guid conversation, Guid run,
        WorkspaceSettings workspaces) : IAsyncDisposable
    {
        internal string ConnectionString => connectionString;
        internal Guid Owner => owner;
        internal Guid Agent => agent;
        internal Guid Conversation => conversation;
        internal WorkspaceSettings Workspaces => workspaces;

        internal static async Task<Fixture> Create()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
                $"exec-evidence-{Guid.NewGuid():N}", "Exec evidence"));
            var fixture = new Fixture(cs, user.Id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                TestWorkspaces.Create(Path.Combine(Path.GetTempPath(), $"harness-exec-evidence-{Guid.NewGuid():N}")));
            await fixture.Execute("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Evidence','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Evidence');
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                """, Guid.Empty);
            return fixture;
        }

        internal async Task<Guid> Job(string status, bool started)
        {
            var job = Guid.NewGuid();
            await Execute("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,stdout,stderr,exit_code,requested_at,completed_at)
                VALUES(@job,@owner,@agent,@conversation,@run,1,1,'job','printf evidence','succeeded','{}','',0,
                    statement_timestamp(),statement_timestamp());
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,
                    command,status,started_at,completed_at,exit_code)
                VALUES(@job,@owner,@agent,@conversation,@run,@job,'printf evidence',@status,
                    CASE WHEN @started THEN clock_timestamp() END,
                    CASE WHEN @status NOT IN ('queued','running') THEN clock_timestamp() END,
                    CASE WHEN @status='succeeded' THEN 0 END);
                """, job, status: status, started: started);
            return job;
        }

        internal async Task Execute(string sql, Guid job, string path = "", string status = "", bool started = false)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("conversation", conversation); command.Parameters.AddWithValue("run", run);
            command.Parameters.AddWithValue("job", job); command.Parameters.AddWithValue("path", path);
            command.Parameters.AddWithValue("status", status); command.Parameters.AddWithValue("started", started);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        internal async Task RequestHistory()
        {
            var catalog = new SkillStore(connectionString);
            var config = PostgresTestSupport.Configuration(connectionString, "history", "History");
            await new SkillLearningStore(config, catalog).RequestHistoryAsync(owner, agent, TestContext.Current.CancellationToken);
        }

        internal async Task<string?> Snapshot(Guid job)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("SELECT learning_evidence::text FROM exec_jobs WHERE id=@job", connection);
            command.Parameters.AddWithValue("job", job);
            return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) as string;
        }

        public async ValueTask DisposeAsync()
        {
            try { await PostgresTestSupport.DeleteUsers(connectionString, owner); }
            finally { if (Directory.Exists(workspaces.ManagedRootPath)) Directory.Delete(workspaces.ManagedRootPath, true); }
        }
    }
}
