using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobPostgreSqlTests(ITestOutputHelper output)
{
    [PostgreSqlFact]
    public async Task MissingJobOutputIsUnavailableInProviderAndHttpViewsWithoutRecreatingWorkspace()
    {
        var fixture = await CreateFixture();
        var workspace = Workspace(fixture);
        try
        {
            var job = await InsertJob(fixture, "Synthetic missing-output fixture; never executed");
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var update = new NpgsqlCommand("""
                    UPDATE exec_jobs SET status='interrupted',started_at=clock_timestamp(),
                        completed_at=clock_timestamp(),stdout_bytes=9,stderr_bytes=4,
                        stdout_path=@stdout,stderr_path=@stderr
                    WHERE id=@job;
                    """, connection);
                update.Parameters.AddWithValue("job", job);
                update.Parameters.AddWithValue("stdout", ExecJobStore.JobOutputPath(fixture.ConversationId, job, "stdout.log"));
                update.Parameters.AddWithValue("stderr", ExecJobStore.JobOutputPath(fixture.ConversationId, job, "stderr.log"));
                await update.ExecuteNonQueryAsync();
            }
            var agentPath = Path.Combine(workspace.OwnerRoot(fixture.UserId), fixture.AgentId.ToString("D"));
            Assert.False(Directory.Exists(agentPath));
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var store = Store(fixture, workspace, new ExecJobWakeSignal(), broadcaster, cancellations);
            var payload = JsonSerializer.SerializeToElement(await store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, job, default));
            Assert.False(payload.GetProperty("stdout_tail_available").GetBoolean());
            Assert.False(payload.GetProperty("stderr_tail_available").GetBoolean());
            Assert.Equal(9, payload.GetProperty("stdout_bytes").GetInt64());
            Assert.Equal(4, payload.GetProperty("stderr_bytes").GetInt64());
            Assert.Equal("", payload.GetProperty("stdout_tail").GetString());
            Assert.NotNull(payload.GetProperty("stdout_tail_error").GetString());
            Assert.False(Directory.Exists(agentPath));

            await using var application = new DatabaseApplicationFactory(fixture.ConnectionString,
                new CurrentUser(fixture.UserId, "Output observer"), workspace.ManagedRootPath);
            using var client = application.CreateClient();
            using var response = await client.GetAsync($"/api/conversations/{fixture.ConversationId}/exec-jobs/{job}");
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(body.RootElement.GetProperty("stdoutTailAvailable").GetBoolean());
            Assert.False(body.RootElement.GetProperty("stderrTailAvailable").GetBoolean());
            Assert.NotNull(body.RootElement.GetProperty("stdoutTailError").GetString());
            Assert.Equal(9, body.RootElement.GetProperty("stdoutBytes").GetInt64());
            Assert.Equal("interrupted", body.RootElement.GetProperty("status").GetString());
            Assert.True(body.RootElement.GetProperty("scheduling").GetProperty("leaseHeld").GetBoolean());
            Assert.False(Directory.Exists(agentPath));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            if (Directory.Exists(workspace.ManagedRootPath)) Directory.Delete(workspace.ManagedRootPath, recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task ClaimPlanBoundsWaitingAndUsesIndexedDispatchHistoryWithoutExecutingCommands()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var token = deadline.Token;
        var fixtures = new List<Fixture>();
        const int history = 1000;
        const int queued = 64;
        const int owners = 4;
        var policy = new ExecJobSchedulingPolicy(2, 2, queued, 16);
        try
        {
            for (var i = 0; i < owners; i++) fixtures.Add(await CreateFixture());
            await using var connection = new NpgsqlConnection(fixtures[0].ConnectionString);
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await ExecJobSchedulingPolicy.LockAsync(connection, transaction, token);
            await using (var vacant = new NpgsqlCommand($$"""
                SELECT count(*) FROM exec_jobs WHERE status='queued' OR {{ExecJobSchedulingPolicy.OccupiedSql}};
                """, connection, transaction))
                Assert.Equal(0L, await vacant.ExecuteScalarAsync(token));

            var count = history + queued;
            var selected = Enumerable.Range(0, count).Select(i => fixtures[i % owners]).ToArray();
            await using (var seed = new NpgsqlCommand("""
                WITH source AS (
                    SELECT *, ordinal<=@history AS historical,
                           CASE WHEN ordinal<=@history THEN (ordinal-1)%8>=4 ELSE ordinal-@history<=2 END AS service,
                           '2026-10-01T00:00:00Z'::timestamptz+ordinal*interval '1 millisecond' AS created
                    FROM unnest(@jobs::uuid[],@tools::uuid[],@owners::uuid[],@agents::uuid[],
                                @conversations::uuid[],@runs::uuid[]) WITH ORDINALITY
                         AS synthetic(job,tool,owner,agent,conversation,run,ordinal)
                ), tools AS (
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,command,status,stdout,stderr,exit_code,
                        requested_at,completed_at)
                    SELECT tool,owner,agent,conversation,run,ordinal::int,ordinal::int,
                           'plan_'||ordinal,'synthetic plan fixture; never executed','succeeded','{}','',0,
                           created,created FROM source RETURNING id
                )
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,
                    tool_execution_id,command,timeout_policy,timeout_seconds,status,created_at,
                    started_at,completed_at,exit_code,output_drained,process_settled_at)
                SELECT job,owner,agent,conversation,run,tool,'synthetic plan fixture; never executed',
                       CASE WHEN service THEN 'unlimited' ELSE 'default' END,
                       CASE WHEN service THEN -1 ELSE 3600 END,
                       CASE WHEN historical THEN 'succeeded' ELSE 'queued' END,created,
                       CASE WHEN historical THEN created+interval '1 millisecond' END,
                       CASE WHEN historical THEN created+interval '2 milliseconds' END,
                       CASE WHEN historical THEN 0 END,
                       CASE WHEN historical THEN true END,
                       CASE WHEN historical THEN created+interval '2 milliseconds' END
                FROM source JOIN tools ON tools.id=source.tool;
                ANALYZE exec_jobs;
                """, connection, transaction) { CommandTimeout = 30 })
            {
                seed.Parameters.AddWithValue("history", history);
                seed.Parameters.AddWithValue("jobs", Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray());
                seed.Parameters.AddWithValue("tools", Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray());
                seed.Parameters.AddWithValue("owners", selected.Select(fixture => fixture.UserId).ToArray());
                seed.Parameters.AddWithValue("agents", selected.Select(fixture => fixture.AgentId).ToArray());
                seed.Parameters.AddWithValue("conversations", selected.Select(fixture => fixture.ConversationId).ToArray());
                seed.Parameters.AddWithValue("runs", selected.Select(fixture => fixture.RunId).ToArray());
                await seed.ExecuteNonQueryAsync(token);
            }
            output.WriteLine("postgres={0}; runtime={1}; history={2}; queued={3}; finite_queued={4}; service_queued=2; owners={5}; lanes={6}+{7}; query_sha256={8}; no command execution or speedup claim",
                connection.PostgreSqlVersion, Environment.Version, history, queued, queued - 2, owners,
                policy.FiniteConcurrency, policy.ServiceConcurrency,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ExecJobWorker.ClaimSql))));
            for (var sample = 0; sample < 3; sample++)
            {
                await transaction.SaveAsync("claim_plan_sample", token);
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + ExecJobWorker.ClaimSql,
                    connection, transaction)
                { CommandTimeout = 30 };
                explain.Parameters.AddWithValue("owner", fixtures[0].UserId);
                explain.Parameters.AddWithValue("queue_limit", policy.MaxQueued);
                explain.Parameters.AddWithValue("finite_limit", policy.FiniteConcurrency);
                explain.Parameters.AddWithValue("service_limit", policy.ServiceConcurrency);
                var raw = Assert.IsType<string>(await explain.ExecuteScalarAsync(token));
                using var plan = JsonDocument.Parse(raw);
                var root = plan.RootElement[0];
                output.WriteLine("sample={0}; cache={1}; planning_ms={2}; execution_ms={3}; plan={4}", sample,
                    sample == 0 ? "uncontrolled-after-seeding" : "warm-after-query",
                    root.GetProperty("Planning Time").GetDouble(), root.GetProperty("Execution Time").GetDouble(), raw);
                var nodes = Walk(root.GetProperty("Plan")).ToArray();
                Assert.Equal(1d, root.GetProperty("Plan").GetProperty("Actual Rows").GetDouble());
                var waiting = Assert.Single(nodes, node => node.TryGetProperty("Subplan Name", out var name)
                    && name.GetString() == "CTE waiting");
                Assert.InRange(waiting.GetProperty("Actual Rows").GetDouble(), 1, 2 * policy.MaxQueued);
                var previous = nodes.Where(node => node.TryGetProperty("Alias", out var alias)
                    && alias.GetString() is { } name && name.StartsWith("previous", StringComparison.Ordinal)
                    && node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "exec_jobs").ToArray();
                Assert.NotEmpty(previous);
                Assert.All(previous, node =>
                {
                    Assert.True(node.TryGetProperty("Index Cond", out var condition), "Dispatch history lookup must be owner/conversation-keyed.");
                    Assert.True(condition.GetString()!.Contains("owner_user_id", StringComparison.Ordinal)
                        || condition.GetString()!.Contains("conversation_id", StringComparison.Ordinal));
                    Assert.InRange(node.GetProperty("Actual Rows").GetDouble(), 0, 1);
                });
                await using (var claimed = new NpgsqlCommand("""
                    SELECT count(*) FROM exec_jobs WHERE status='running';
                    """, connection, transaction))
                    Assert.Equal(1L, await claimed.ExecuteScalarAsync(token));
                await transaction.RollbackAsync("claim_plan_sample", token);
            }
            await transaction.RollbackAsync(token);
            await using var persisted = new NpgsqlCommand("SELECT count(*) FROM exec_jobs WHERE owner_user_id=ANY(@owners)", connection);
            persisted.Parameters.AddWithValue("owners", fixtures.Select(fixture => fixture.UserId).ToArray());
            Assert.Equal(0L, await persisted.ExecuteScalarAsync(token));
        }
        finally { await DeleteSchedulingFixtures(fixtures.ToArray()); }

        static IEnumerable<JsonElement> Walk(JsonElement node)
        {
            yield return node;
            if (!node.TryGetProperty("Plans", out var plans)) yield break;
            foreach (var child in plans.EnumerateArray())
                foreach (var descendant in Walk(child)) yield return descendant;
        }
    }

    private static async Task<Guid> RunningJob(Fixture fixture, Guid? lifecycle)
    {
        var job = await InsertJob(fixture, "sleep 1");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status='running', started_at=clock_timestamp(), execution_lifecycle_generation=@lifecycle WHERE id=@job;
            """, connection);
        command.Parameters.AddWithValue("job", job);
        command.Parameters.Add("lifecycle", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)lifecycle ?? DBNull.Value;
        await command.ExecuteNonQueryAsync();
        return job;
    }

    private static async Task<(string Status, bool Settled)> JobRow(Fixture fixture, Guid job) =>
        (await Scalar<string>(fixture.ConnectionString, "SELECT status FROM exec_jobs WHERE id=@id", job),
            await Scalar<bool>(fixture.ConnectionString, "SELECT process_settled_at IS NOT NULL FROM exec_jobs WHERE id=@id", job));

    // AC41, AC42: one generation's proof settles only its owner's rows, and never work a worker here still owns.
    [PostgreSqlFact]
    public async Task AGenerationSettlesOnlyItsOwnersRowsAndLeavesWorkStillOwnedHere()
    {
        var (fixture, foreign) = (await CreateFixture(), await CreateFixture());
        var workspace = Workspace(fixture);
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var recovery = new OwnerGenerationRecovery(new ExecJobRecovery(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wake, broadcaster, cancellations));
            var (old, current) = (Guid.NewGuid(), Guid.NewGuid());
            var orphan = await RunningJob(fixture, old);
            var undispatched = await RunningJob(fixture, null);
            var owned = await RunningJob(fixture, old);
            var other = await RunningJob(foreign, old);
            using var registration = cancellations.Register(owned, token);

            await recovery.OnGenerationReadyAsync(fixture.UserId, current, new TestExecRuntime(workspace), token);
            var settled = await JobRow(fixture, orphan);
            Assert.Equal(("interrupted", true), settled);
            Assert.Contains("execution environment ended", await Scalar<string>(fixture.ConnectionString, "SELECT error FROM exec_jobs WHERE id=@id", orphan), StringComparison.Ordinal);
            // The job this start may be for has no generation yet, and one a worker holds is that worker's to finish.
            Assert.Equal(("running", false), await JobRow(fixture, undispatched));
            Assert.Equal(("running", false), await JobRow(fixture, owned));
            Assert.Equal(("running", false), await JobRow(foreign, other));

            // Proof about one generation says nothing about another.
            await recovery.OnGenerationStoppedAsync(foreign.UserId, current, token);
            Assert.Equal(("running", false), await JobRow(foreign, other));
            await recovery.OnGenerationStoppedAsync(foreign.UserId, old, token);
            Assert.Equal(("interrupted", true), await JobRow(foreign, other));
        }
        finally { await DeleteSchedulingFixtures(fixture, foreign); }
    }

    // AC41, spec 13.5: server start needs no live runtime, and proves nothing about a live generation.
    [PostgreSqlFact]
    public async Task ServerStartSettlesWhatCannotBeLiveAndLeavesTheLiveGeneration()
    {
        var fixture = await CreateFixture();
        var workspace = Workspace(fixture);
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var live = Guid.NewGuid();
            // Nothing here may reach a runtime: a stopped owner has none.
            var owners = new TestOwnerRuntimes { Status = new(OwnerRuntimeStates.Ready, live, null, null, false) };
            using var worker = Worker(fixture, workspace, wake, cancellations, broadcaster, owners: owners);
            var inLive = await RunningJob(fixture, live);
            var inOld = await RunningJob(fixture, Guid.NewGuid());
            var neverDispatched = await RunningJob(fixture, null);
            await worker.ReconcileAtServerStartAsync(token);
            Assert.Equal(("running", false), await JobRow(fixture, inLive));
            Assert.Equal(("interrupted", true), await JobRow(fixture, inOld));
            Assert.Equal(("interrupted", true), await JobRow(fixture, neverDispatched));

            // Stopped is proof that generation ended too.
            owners.Status = new(OwnerRuntimeStates.Stopped, null, null, null, false);
            await worker.ReconcileAtServerStartAsync(token);
            Assert.Equal(("interrupted", true), await JobRow(fixture, inLive));
            Assert.Equal(0, owners.AcquireAttempts);
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    [PostgreSqlFact]
    public async Task CancelledPendingLeaseSurvivesMetadataRecoveryUntilActualFencedProcessJoin()
    {
        var fixture = await CreateFixture();
        var workspace = Workspace(fixture);
        var runtime = new TestExecRuntime(workspace);
        Task<ExecFileResult>? execution = null;
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var store = Store(fixture, workspace, wake, broadcaster, cancellations, execRuntime: runtime);
            var generation = Guid.NewGuid();
            var owners = new TestOwnerRuntimes(runtime) { Status = new(OwnerRuntimeStates.Ready, generation, null, null, false) };
            using var worker = Worker(fixture, workspace, wake, cancellations, broadcaster, owners: owners);
            var job = await InsertJob(fixture, "printf native-ready; while :; do sleep 1; done", "unlimited", -1);
            Assert.Equal(job, (await worker.ClaimAsync())!.Id);
            var fence = runtime.FileExecutionFence;
            var stdout = ExecJobStore.JobOutputPath(fixture.ConversationId, job, "stdout.log");
            var stderr = ExecJobStore.JobOutputPath(fixture.ConversationId, job, "stderr.log");
            await PersistFixtureFence(fixture, job, fence);
            await Scalar<int>(fixture.ConnectionString,
                $"UPDATE exec_jobs SET execution_lifecycle_generation='{generation:D}' WHERE id=@id RETURNING 1", job);
            execution = runtime.ExecuteBackgroundAsync(ExecRootDescriptor.Agent(fixture.UserId, fixture.AgentId), job, fence,
                "printf native-ready; while :; do sleep 1; done", stdout, stderr, null, TestContext.Current.CancellationToken);
            var output = Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), stdout);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                while (!File.Exists(output) || new FileInfo(output).Length == 0)
                    await Task.Delay(20, deadline.Token);
            Assert.False(execution.IsCompleted);
            await store.CancelAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken);
            await Scalar<int>(fixture.ConnectionString,
                "UPDATE exec_jobs SET output_drained=false WHERE id=@id RETURNING 1", job);
            // A server restart proves nothing about a job in the owner's live generation.
            await worker.ReconcileAtServerStartAsync(TestContext.Current.CancellationToken);
            var held = await store.ReadCapacityAsync(fixture.UserId, TestContext.Current.CancellationToken);
            Assert.Equal(1, held.ServiceOccupied);
            Assert.Equal(1, held.ServiceQuarantined);
            Assert.False(await Scalar<bool>(fixture.ConnectionString,
                "SELECT process_settled_at IS NOT NULL FROM exec_jobs WHERE id=@id", job));
            // That generation connecting does: it joins the process, then settles the row on that proof.
            var recovery = new OwnerGenerationRecovery(new ExecJobRecovery(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wake, broadcaster, cancellations));
            await recovery.OnGenerationReadyAsync(fixture.UserId, generation, runtime, TestContext.Current.CancellationToken);
            Assert.True((await execution.WaitAsync(TimeSpan.FromSeconds(10))).ProcessSettlementConfirmed);
            Assert.True(await Scalar<bool>(fixture.ConnectionString,
                "SELECT process_settled_at IS NOT NULL FROM exec_jobs WHERE id=@id", job));
            Assert.Equal("cancelled", await Scalar<string>(fixture.ConnectionString, "SELECT status FROM exec_jobs WHERE id=@id", job));
            Assert.Equal(0, (await store.ReadCapacityAsync(fixture.UserId, TestContext.Current.CancellationToken)).ServiceOccupied);
        }
        finally
        {
            await runtime.RecoverFileExecutionsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(25));
            if (execution is not null) await execution.WaitAsync(TimeSpan.FromSeconds(10));
            await DeleteSchedulingFixtures(fixture);
        }
    }

    [PostgreSqlFact]
    public async Task OwnerScopedSettlementFencesUnregisteredArrivalAndNeverUsesOutputDrainAsProof()
    {
        var fixture = await CreateFixture();
        var foreign = await CreateFixture();
        try
        {
            var runtime = new TestExecRuntime(Workspace(fixture));
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations, execRuntime: runtime);
            using var worker = Worker(fixture, Workspace(fixture), wake, cancellations, broadcaster, runtime: runtime);
            var job = await InsertJob(fixture, "printf no-replay");
            await worker.ClaimAsync();
            await PersistFixtureFence(fixture, job, runtime.FileExecutionFence);
            await store.CancelAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken);
            await Scalar<int>(fixture.ConnectionString, "UPDATE exec_jobs SET output_drained=true WHERE id=@id RETURNING 1", job);
            Assert.Equal(1, (await store.ReadCapacityAsync(fixture.UserId, TestContext.Current.CancellationToken)).FiniteOccupied);
            Assert.False((await store.SettleAsync(foreign.UserId, foreign.ConversationId, job, TestContext.Current.CancellationToken)).Found);
            Assert.Equal(0, runtime.FileState.Retained);
            var settled = await store.SettleAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken);
            Assert.True(settled.Found);
            Assert.True(settled.Confirmed);
            Assert.Equal(1, runtime.FileState.Retained);
            Assert.True((await store.SettleAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken)).Confirmed);
            Assert.Equal(1, runtime.FileState.Retained);
            Assert.Equal(0, (await store.ReadCapacityAsync(fixture.UserId, TestContext.Current.CancellationToken)).FiniteOccupied);
            Assert.True(await Scalar<bool>(fixture.ConnectionString,
                "SELECT process_settled_at IS NOT NULL FROM exec_jobs WHERE id=@id", job));
        }
        finally { await DeleteSchedulingFixtures(fixture, foreign); }
    }

    // Re-implements IExecRuntime so the cancellation below replaces the interface's default.
    private sealed class UnansweredCancellationRuntime : NoopExecRuntimeBase, IExecRuntime
    {
        public override Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken) => Task.FromResult(new ExecLiveWork(0, 0, 0));
        public Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
            Task.FromException<ExecFileControlResult>(new TimeoutException("Execution runtime reply exceeded its operation/transport deadline."));
    }

    // A runtime that does not answer the cancel/join within its deadline is the documented unconfirmed outcome (409 with the
    // lease held), not an unhandled failure of the request.
    [PostgreSqlFact]
    public async Task ASettlementRequestTheRuntimeDoesNotAnswerInTimeStaysUnconfirmed()
    {
        var fixture = await CreateFixture();
        try
        {
            var runtime = new TestExecRuntime(Workspace(fixture));
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations, execRuntime: runtime);
            using var worker = Worker(fixture, Workspace(fixture), wake, cancellations, broadcaster, runtime: runtime);
            var job = await InsertJob(fixture, "printf no-replay");
            await worker.ClaimAsync();
            await PersistFixtureFence(fixture, job, runtime.FileExecutionFence);
            await store.CancelAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken);
            var unanswered = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations, execRuntime: new UnansweredCancellationRuntime());

            var settled = await unanswered.SettleAsync(fixture.UserId, fixture.ConversationId, job, TestContext.Current.CancellationToken);
            Assert.True(settled.Found);
            Assert.False(settled.Confirmed);
            Assert.Contains("unavailable or unconfirmed", settled.Error, StringComparison.Ordinal);
            Assert.False(await Scalar<bool>(fixture.ConnectionString,
                "SELECT process_settled_at IS NOT NULL FROM exec_jobs WHERE id=@id", job));
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    // Only a job that was handed to the environment can have been running when its connection broke.
    [PostgreSqlTheory]
    [InlineData(true, "interrupted", "command completion is unknown")]
    [InlineData(false, "execution_failed", "Kubernetes")]
    public async Task ABrokenConnectionLeavesTheOutcomeUnknownOnlyOnceTheJobWasDispatched(bool dispatched, string status, string error)
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            // A stopping environment closes its connection, which cancels the request on it.
            var runtime = new TestExecRuntime(workspace, connectionFailure: new TaskCanceledException());
            using var worker = Worker(fixture, workspace, wake, cancellations, broadcaster, runtime: runtime,
                owners: new TestOwnerRuntimes(runtime)
                {
                    AcquireFailure = dispatched ? null : new HttpRequestException("The Kubernetes API is unreachable.")
                });
            var job = await InsertJob(fixture, "printf unused");
            await worker.RunAsync((await worker.ClaimAsync())!, TestContext.Current.CancellationToken);

            Assert.Equal(status, (await ReadJob(fixture.ConnectionString, job)).Status);
            Assert.Contains(error, await Scalar<string>(fixture.ConnectionString, "SELECT error FROM exec_jobs WHERE id=@id", job), StringComparison.Ordinal);
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    private static async Task PersistFixtureFence(Fixture fixture, Guid job, ExecFileFence fence)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET execution_runtime_instance_id=@instance,execution_runtime_generation=@generation
            WHERE id=@job AND owner_user_id=@owner AND conversation_id=@conversation;
            """, connection);
        command.Parameters.AddWithValue("instance", fence.RuntimeInstanceId);
        command.Parameters.AddWithValue("generation", fence.Generation);
        command.Parameters.AddWithValue("job", job);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
    [PostgreSqlFact]
    public async Task ConcurrentClaimsReserveIndependentFiniteAndServiceSlotsGlobally()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            using var first = Worker(fixture, Workspace(fixture), wake, cancellations, broadcaster);
            using var second = Worker(fixture, Workspace(fixture), wake, cancellations, broadcaster);
            for (var i = 0; i < 3; i++) await InsertJob(fixture, "printf service", "unlimited", -1);
            for (var i = 0; i < 4; i++) await InsertJob(fixture, "printf finite");
            var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? first : second).ClaimAsync()));
            Assert.Equal(4, claims.Count(claim => claim is not null));
            Assert.Equal(2, claims.Count(claim => claim?.TimeoutSeconds == -1));
            Assert.Equal(2, claims.Count(claim => claim is { TimeoutSeconds: > 0 }));
            Assert.Equal(4L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM exec_jobs WHERE owner_user_id=@id AND status='running'", fixture.UserId));
            Assert.Null(await second.ClaimAsync());
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    [PostgreSqlFact]
    public async Task ConcurrentServiceAdmissionsRejectExhaustionWithoutCreatingJobs()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var policy = new ExecJobSchedulingPolicy(1, 1, 8, 8);
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations, schedulingPolicy: policy);
            var tools = new List<Guid>();
            for (var i = 0; i < 8; i++) tools.Add(await PrepareAdmissionTool(fixture));
            var results = await Task.WhenAll(tools.Select(tool => AdmitForTest(store, fixture, tool, -1)));
            Assert.Single(results, result => result is null);
            Assert.All(results.Where(result => result is not null), result => Assert.Equal("service_capacity", result!.Reason));
            Assert.Equal(1L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM exec_jobs WHERE owner_user_id=@id", fixture.UserId));
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    [PostgreSqlFact]
    public async Task FiniteAdmissionEnforcesGlobalQueueAndOwnerBoundsAtomically()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations,
                schedulingPolicy: new ExecJobSchedulingPolicy(1, 1, 2, 4));
            var tools = new List<Guid>();
            for (var i = 0; i < 8; i++) tools.Add(await PrepareAdmissionTool(fixture));
            var results = await Task.WhenAll(tools.Select(tool => AdmitForTest(store, fixture, tool, 3600)));
            Assert.Equal(2, results.Count(result => result is null));
            Assert.All(results.Where(result => result is not null), result => Assert.Equal("global_queue", result!.Reason));
            store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations,
                schedulingPolicy: new ExecJobSchedulingPolicy(1, 1, 64, 2));
            var rejected = await AdmitForTest(store, fixture, tools[0], 3600);
            Assert.NotNull(rejected);
            Assert.Equal("owner_outstanding", rejected.Reason);
            Assert.Equal(2L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM exec_jobs WHERE owner_user_id=@id", fixture.UserId));
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    [PostgreSqlFact]
    public async Task FairClaimsGiveAnotherOwnerAndConversationTheirTurn()
    {
        var first = await CreateFixture();
        var otherOwner = await CreateFixture();
        var otherConversation = first with { ConversationId = Guid.NewGuid(), RunId = Guid.NewGuid() };
        try
        {
            await using (var connection = new NpgsqlConnection(first.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Fairness');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
                    """, connection);
                command.Parameters.AddWithValue("conversation", otherConversation.ConversationId);
                command.Parameters.AddWithValue("owner", first.UserId);
                command.Parameters.AddWithValue("agent", first.AgentId);
                command.Parameters.AddWithValue("run", otherConversation.RunId);
                await command.ExecuteNonQueryAsync();
            }
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            using var worker = Worker(first, Workspace(first), wake, cancellations, broadcaster,
                schedulingPolicy: new ExecJobSchedulingPolicy(4, 1, 64, 16));
            var firstJob = await InsertJob(first, "printf oldest");
            await InsertJob(first, "printf same-conversation");
            var otherConversationJob = await InsertJob(otherConversation, "printf another-conversation");
            var otherOwnerJob = await InsertJob(otherOwner, "printf another-owner");
            // Owners take turns from either end of the rotation; within the first owner,
            // its other conversation precedes its same-conversation backlog.
            var firstTwo = new[] { (await worker.ClaimAsync())!.Id, (await worker.ClaimAsync())!.Id };
            Assert.Contains(firstJob, firstTwo);
            Assert.Contains(otherOwnerJob, firstTwo);
            Assert.Equal(otherConversationJob, (await worker.ClaimAsync())!.Id);
        }
        finally { await DeleteSchedulingFixtures(first, otherOwner); }
    }

    [PostgreSqlFact]
    public async Task CancellationRetainsLeaseUntilSettlementAndStartedWaitDoesNotClaimServiceReadiness()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var policy = new ExecJobSchedulingPolicy(1, 1, 64, 16);
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations, schedulingPolicy: policy);
            using var worker = Worker(fixture, Workspace(fixture), wake, cancellations, broadcaster, schedulingPolicy: policy);
            var first = await InsertJob(fixture, "printf cancelled-before-runtime");
            var second = await InsertJob(fixture, "printf queued");
            var wait = store.GetProviderPayloadAsync(fixture.UserId, fixture.ConversationId, first,
                TestContext.Current.CancellationToken, TimeSpan.FromSeconds(10), 0, waitForStart: true);
            var claim = (await worker.ClaimAsync())!;
            Assert.Equal(first, claim.Id);
            var payload = JsonSerializer.SerializeToElement(await wait.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("running", payload.GetProperty("status").GetString());
            Assert.False(payload.TryGetProperty("scheduling", out _));
            var terminalWait = store.GetProviderPayloadAsync(fixture.UserId, fixture.ConversationId, first,
                TestContext.Current.CancellationToken, TimeSpan.FromSeconds(10), 0);
            await store.CancelAsync(fixture.UserId, fixture.ConversationId, first, TestContext.Current.CancellationToken);
            Assert.Equal("cancelled", JsonSerializer.SerializeToElement(await terminalWait).GetProperty("status").GetString());
            Assert.Null(await worker.ClaimAsync());
            await worker.RunAsync(claim);
            Assert.Equal(second, (await worker.ClaimAsync())!.Id);
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    private static async Task<Guid> PrepareAdmissionTool(Fixture fixture)
    {
        var job = await InsertJob(fixture, "printf admission-fixture");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM exec_jobs WHERE id=@id RETURNING tool_execution_id", connection);
        command.Parameters.AddWithValue("id", job);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    [PostgreSqlFact]
    public async Task AdmissionFailureIsPersistedAsStructuredToolErrorWithoutAnotherJob()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            using var wake = new ExecJobWakeSignal();
            var store = Store(fixture, Workspace(fixture), wake, broadcaster, cancellations,
                schedulingPolicy: new ExecJobSchedulingPolicy(1, 1, 64, 16));
            // Accepted background work belongs to an earlier completed run;
            // the next claimed run starts its own tool sequence at one.
            var serviceRun = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status)
                        VALUES(@run,@owner,@conversation,'succeeded');
                    """, connection);
                insert.Parameters.AddWithValue("run", serviceRun);
                insert.Parameters.AddWithValue("owner", fixture.UserId);
                insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                await insert.ExecuteNonQueryAsync();
            }
            await InsertJob(fixture with { RunId = serviceRun }, "printf reserved-service", "unlimited", -1);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
            { ProviderConfigurationJson = ThinkingTestConfiguration.Boolean };
            var calls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++calls == 1
                ? Sse(ToolStream("rejected_service", ExecTool.Name,
                    "{\"command\":\"printf rejected-service\",\"background\":true,\"timeout_seconds\":-1}"))
                : Sse(TextStream("Admission rejected; no service was started.")))));
            var factory = new FixedClientFactory(client);
            var adapter = new LlamaCppProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
            await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim,
                adapter.TurnExecutor, adapter, ProviderCapabilities.DeferredToolExecution,
                execJobStore: store, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096));
            var payload = JsonSerializer.Deserialize<JsonElement>(await Scalar<string>(fixture.ConnectionString,
                "SELECT provider_result_content FROM tool_executions WHERE owner_user_id=@id AND status='execution_failed'", fixture.UserId));
            Assert.Equal("background_exec_capacity_exhausted", payload.GetProperty("code").GetString());
            Assert.Equal("service_capacity", payload.GetProperty("reason").GetString());
            Assert.False(payload.TryGetProperty("job_id", out _));
            Assert.Equal(1L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM exec_jobs WHERE owner_user_id=@id", fixture.UserId));
            Assert.Equal(2, calls);
        }
        finally { await DeleteSchedulingFixtures(fixture); }
    }

    private static async Task<ExecJobAdmissionException?> AdmitForTest(ExecJobStore store, Fixture fixture, Guid tool, int timeout)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            var claim = new RunWorker.RunClaim(fixture.RunId, fixture.UserId, fixture.ConversationId,
                Guid.NewGuid(), "Fixture", "llamacpp", new Uri("http://stub/"), "fixture", null, TimeSpan.FromSeconds(30));
            await store.EnqueueAsync(claim, fixture.AgentId, tool, "printf admission-fixture",
                timeout == -1 ? "unlimited" : "override", timeout, false, false, connection, transaction, TestContext.Current.CancellationToken);
            await transaction.CommitAsync();
            return null;
        }
        catch (ExecJobAdmissionException failure)
        {
            await transaction.RollbackAsync();
            return failure;
        }
    }

    private static async Task DeleteSchedulingFixtures(params Fixture[] fixtures)
    {
        foreach (var fixture in fixtures)
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task HistoryTellsWhetherACompletionNoticeIsStillToCome()
    {
        var fixture = await CreateFixture();
        try
        {
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var store = Store(fixture, Workspace(fixture), new ExecJobWakeSignal(), broadcaster, cancellations);
            var jobId = await InsertJob(fixture, "printf notice");
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            foreach (var kind in new[] { "not_queued", "pending", "observed", "turn", "boundary", "steer" })
            {
                if (kind != "not_queued")
                {
                    await using var update = new NpgsqlCommand("""
                        INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,
                            content,wake_at,delivery_kind,delivered_at,delivered_run_id)
                        VALUES(gen_random_uuid(),@owner,@conversation,'exec_job',@job,'Completed',
                            clock_timestamp(),NULLIF(@kind,'pending'),
                            CASE WHEN @kind='pending' THEN NULL ELSE clock_timestamp() END,
                            CASE WHEN @kind='pending' THEN NULL ELSE @run END)
                        ON CONFLICT(kind,source_id) DO UPDATE SET
                            delivery_kind=EXCLUDED.delivery_kind,delivered_at=EXCLUDED.delivered_at,
                            delivered_run_id=EXCLUDED.delivered_run_id;
                        """, connection);
                    update.Parameters.AddWithValue("owner", fixture.UserId);
                    update.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    update.Parameters.AddWithValue("job", jobId);
                    update.Parameters.AddWithValue("run", fixture.RunId);
                    update.Parameters.AddWithValue("kind", kind);
                    await update.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                var history = JsonSerializer.SerializeToElement(await store.ListProviderPayloadAsync(
                    fixture.UserId, fixture.ConversationId,
                    new ExecHistoryTool.Arguments(5, null, null, null, false),
                    TestContext.Current.CancellationToken));
                var listedJob = Assert.Single(history.GetProperty("jobs").EnumerateArray());
                Assert.Equal(kind == "pending" ? "pending" : null,
                    listedJob.TryGetProperty("completion_notice", out var notice) ? notice.GetString() : null);
                // The job has not ended, so nothing has counted its output.
                Assert.False(listedJob.TryGetProperty("stdout_bytes", out _));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task VoiceBindingChangeAfterClaimSettlesJobWithoutDispatching()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = await CreateFixture();
        var workspace = Workspace(fixture);
        using var broadcasts = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        try
        {
            var device = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(token);
            await using (var register = new NpgsqlCommand("""
                INSERT INTO esphome_voice_devices (id, owner_user_id, name, host, port, agent_id, conversation_id,
                    enabled, disabled_tools, active_memory, active_memory_summarize, stop_phrases, encryption_key, revision)
                VALUES (@device, @owner, 'Exec voice fixture', '192.168.213.249', 6053, @agent, @conversation,
                    true, '{}', false, 'agent', '{stop}', decode('00','hex'), @revision);
                UPDATE runs SET esphome_voice_device_id=@device, esphome_voice_revision=@revision WHERE id=@run;
                """, connection))
            {
                register.Parameters.AddWithValue("device", device);
                register.Parameters.AddWithValue("owner", fixture.UserId);
                register.Parameters.AddWithValue("agent", fixture.AgentId);
                register.Parameters.AddWithValue("conversation", fixture.ConversationId);
                register.Parameters.AddWithValue("revision", Guid.NewGuid());
                register.Parameters.AddWithValue("run", fixture.RunId);
                await register.ExecuteNonQueryAsync(token);
            }
            var dispatches = 0;
            using var worker = Worker(fixture, workspace, new ExecJobWakeSignal(), cancellations, broadcasts,
                runtime: new TestExecRuntime(workspace, fileExecution: _ =>
                {
                    Interlocked.Increment(ref dispatches);
                    return Task.FromResult(new ExecFileResult("succeeded", 0, null, 0, 0));
                }));
            var id = await InsertJob(fixture, "Pure test fixture; no command should reach the runtime");
            var claim = await worker.ClaimAsync(token);
            Assert.Equal(id, claim?.Id);
            await using (var revise = new NpgsqlCommand(
                "UPDATE esphome_voice_devices SET revision=@revision WHERE id=@device", connection))
            {
                revise.Parameters.AddWithValue("device", device);
                revise.Parameters.AddWithValue("revision", Guid.NewGuid());
                Assert.Equal(1, await revise.ExecuteNonQueryAsync(token));
            }

            await worker.RunAsync(claim!, token);

            Assert.Equal(0, dispatches);
            Assert.Equal("cancelled", (await ReadJob(fixture.ConnectionString, id)).Status);
            Assert.True(await Scalar<bool>(fixture.ConnectionString, """
                SELECT process_settled_at IS NOT NULL AND execution_runtime_instance_id IS NULL FROM exec_jobs WHERE id=@id
                """, id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(workspace.ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public Task ReturnedDiagnosticCannotPreventTerminalJobPersistence() =>
        CheckDiagnosticPersistenceAsync(throwFromRuntime: false);

    [PostgreSqlFact]
    public Task ThrownDiagnosticCannotPreventTerminalJobPersistence() =>
        CheckDiagnosticPersistenceAsync(throwFromRuntime: true);

    private static async Task CheckDiagnosticPersistenceAsync(bool throwFromRuntime)
    {
        var fixture = await CreateFixture();
        var workspace = Workspace(fixture);
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        try
        {
            foreach (var character in new[] { 0, 0xD800, 0xDC00 })
            {
                var diagnostic = "bad" + (char)character + "message";
                var ready = new DatabaseInitializationReadiness();
                ready.MarkReady();
                var configuration = PostgresTestSupport.Configuration(
                    fixture.ConnectionString, "unused", "unused");
                var wakeStore = new ConversationWakeStore(configuration, new ConversationWakeSignal());
                using var worker = new ExecJobWorker(configuration, workspace.AgentRoots(),
                    new ExecJobWakeSignal(), cancellations, ready, broadcaster,
                    new TestOwnerRuntimes(new TestExecRuntime(workspace, fileExecution: _ => throwFromRuntime
                        ? Task.FromException<ExecFileResult>(new InvalidOperationException(diagnostic))
                        : Task.FromResult(new ExecFileResult("execution_failed", null, diagnostic, 0, 0)))),
                    NullLogger<ExecJobWorker>.Instance, wakeStore);
                var jobId = await InsertJob(fixture, "not executed by the fake runtime");
                var claim = await worker.ClaimAsync(TestContext.Current.CancellationToken);
                Assert.Equal(jobId, claim?.Id);

                await worker.RunAsync(claim!, TestContext.Current.CancellationToken);

                var completed = await ReadJob(fixture.ConnectionString, jobId);
                Assert.Equal("execution_failed", completed.Status);
                Assert.Equal("bad\uFFFDmessage", completed.Error);
                Assert.True(TextBounds.IsPersistable(completed.Error));
                Assert.Equal(1L, await Scalar<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM conversation_wakes WHERE source_id=@id AND kind='exec_job'", jobId));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(workspace.ManagedRootPath, true);
        }
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClaimWhoseCommitLostItsConnectionIsExecutedExactlyIfItTookEffect(bool committed)
    {
        var fixture = await CreateFixture();
        await using var proxy = new DatabaseConnectionProxy(fixture.ConnectionString);
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        var token = TestContext.Current.CancellationToken;
        try
        {
            using var worker = Worker(fixture with { ConnectionString = proxy.ConnectionString }, Workspace(fixture), new ExecJobWakeSignal(),
                cancellations, broadcaster);
            var jobId = await InsertJob(fixture, "true");
            proxy.Lose(committed ? DatabaseConnectionProxy.Loss.CommitReply : DatabaseConnectionProxy.Loss.CommitRequest);

            var claiming = worker.ClaimAsync(token);

            if (!committed)
            {
                await Assert.ThrowsAnyAsync<NpgsqlException>(() => claiming);
                Assert.Equal("queued", (await ReadJob(fixture.ConnectionString, jobId)).Status);
                claiming = worker.ClaimAsync(token);
            }
            Assert.Equal(jobId, (await claiming)?.Id);
            Assert.Equal("running", (await ReadJob(fixture.ConnectionString, jobId)).Status);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    // The worker's failure would stop the server and every active run.
    [PostgreSqlFact]
    public async Task TheWorkerOutlivesADatabaseThatIsAwayWhileItPolls()
    {
        var fixture = await CreateFixture();
        await using var proxy = new DatabaseConnectionProxy(fixture.ConnectionString);
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        var workspace = Workspace(fixture);
        using var worker = Worker(fixture with { ConnectionString = proxy.ConnectionString }, workspace, new ExecJobWakeSignal(),
            cancellations, broadcaster);
        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitForStatus(fixture.ConnectionString, await InsertJob(fixture, "true"), "succeeded");

            proxy.Refusing = true;
            await TestWait.UntilAsync(() => Task.FromResult(proxy.Refused > 1 || worker.ExecuteTask!.IsCompleted));
            Assert.False(worker.ExecuteTask!.IsCompleted);
            var jobId = await InsertJob(fixture, "true");
            proxy.Refusing = false;

            await WaitForStatus(fixture.ConnectionString, jobId, "succeeded");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(workspace.ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task SchedulerFailureCancelsAndJoinsActiveJobsBeforeFaulting()
    {
        var fixture = await CreateFixture();
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        ExecJobWorker? worker = null;
        try
        {
            var workspace = Workspace(fixture);
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            var wakeStore = new ConversationWakeStore(configuration, new ConversationWakeSignal());
            var failure = new InvalidOperationException("Injected lifecycle poll failure.");
            var polls = 0;
            worker = new ExecJobWorker(configuration, workspace.AgentRoots(), new ExecJobWakeSignal(),
                cancellations, readiness, broadcaster,
                new TestOwnerRuntimes(runningOwners: [fixture.UserId], runtime: new TestExecRuntime(workspace, () => ++polls == 1
                    ? Task.FromResult<RuntimeLifecycleSnapshot?>(null)
                    : Task.FromException<RuntimeLifecycleSnapshot?>(failure))),
                NullLogger<ExecJobWorker>.Instance, wakeStore);
            var jobId = await InsertJob(fixture, "while true; do sleep 1; done");

            await worker.StartAsync(CancellationToken.None);
            await WaitForStatus(fixture.ConnectionString, jobId, "running");
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15)));

            Assert.Same(failure, observed);
            Assert.Equal("interrupted", (await ReadJob(fixture.ConnectionString, jobId)).Status);
        }
        finally
        {
            if (worker is not null)
            {
                await worker.StopAsync(CancellationToken.None);
                worker.Dispose();
            }
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task StopAsyncWaitsForActiveJobTerminalPersistence()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var jobId = await InsertJob(fixture, "while true; do sleep 1; done");

            await worker.StartAsync(CancellationToken.None);
            await WaitForStatus(fixture.ConnectionString, jobId, "running");

            await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(
                "SELECT id FROM exec_jobs WHERE id=@id FOR UPDATE", blocker, transaction))
            {
                command.Parameters.AddWithValue("id", jobId);
                await command.ExecuteScalarAsync();
            }
            var stop = worker.StopAsync(CancellationToken.None);
            await Task.Delay(200);
            Assert.False(stop.IsCompleted, "StopAsync returned before active-job terminal persistence completed.");
            await transaction.RollbackAsync();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));

            var completed = await ReadJob(fixture.ConnectionString, jobId);
            Assert.Equal("interrupted", completed.Status);
            Assert.NotNull(completed.StdoutPath);
            Assert.NotNull(completed.StderrPath);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task AJobQueuedWhileAnotherRunsStartsOnItsSignalNotOnThePoll()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            // Only signals and ended jobs move this worker on: its poll is far beyond the test.
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster, pollInterval: TimeSpan.FromHours(1));
            var running = await InsertJob(fixture, "while true; do sleep 1; done");
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitForStatus(fixture.ConnectionString, running, "running");
                // Twice: the wait that outlives an ended job must not take the next job's signal with it.
                for (var job = 0; job < 2; job++)
                {
                    var queued = await InsertJob(fixture, "true");
                    wake.Signal();
                    await WaitForStatus(fixture.ConnectionString, queued, "succeeded");
                }
                await WaitForStatus(fixture.ConnectionString, running, "running");
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecAtomicallyCreatesScopedJobAndStatusReportsExactStreamsAndExit()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            using var conversationWakeSignal = new ConversationWakeSignal();
            var conversationWakeStore = new ConversationWakeStore(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                conversationWakeSignal);
            var store = Store(
                fixture, workspace, wake, broadcaster, cancellations,
                conversationWakeStore, conversationWakeSignal);
            var worker = Worker(
                fixture, workspace, wake, cancellations, broadcaster,
                conversationWakeStore, conversationWakeSignal);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderConfigurationJson = ThinkingTestConfiguration.Boolean };
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                ? Sse(ToolStream("background_1", ExecTool.Name,
                    "{\"command\":\"test -w \\\"$HOME\\\"; printf persistent > \\\"$HOME/background-state\\\"; printf '%s' \\\"$HOME\\\"; printf exact-err >&2; exit 7\",\"background\":true,\"steer_on_complete\":true}"))
                : Sse(TextStream("done")))));

            var factory = new FixedClientFactory(client);
            var adapter = new LlamaCppProviderAdapter(
                CreateProviderContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, ThinkingTestConfiguration.UnavailableMetadata()), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
            await RunWorker.ExecuteClaimedRunAsync(
                fixture.ConnectionString, workspace, claim, adapter.TurnExecutor,
                adapter, ProviderCapabilities.DeferredToolExecution,
                execJobStore: store,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096));

            var job = await ReadOnlyJob(fixture.ConnectionString);
            Assert.Equal(fixture.UserId, job.OwnerId);
            Assert.Equal(fixture.AgentId, job.AgentId);
            Assert.Equal(fixture.ConversationId, job.ConversationId);
            Assert.Equal(fixture.RunId, job.RunId);
            Assert.Equal("queued", job.Status);
            Assert.True(await Scalar<bool>(fixture.ConnectionString,
                "SELECT steer_on_complete FROM exec_jobs WHERE id=@id", job.Id));
            Assert.Equal(1L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM exec_jobs j JOIN tool_executions t ON t.id=j.tool_execution_id WHERE j.id=@id AND t.status='succeeded'", job.Id));

            var claimed = await worker.ClaimAsync();
            Assert.NotNull(claimed);
            await worker.RunAsync(claimed!);

            job = await ReadOnlyJob(fixture.ConnectionString);
            Assert.Equal("failed", job.Status);
            Assert.Equal(7, job.ExitCode);
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
            var expectedHome = Path.Combine(agentWorkspace, ".home");
            Assert.Equal(expectedHome.Length, job.StdoutBytes);
            Assert.Equal(9, job.StderrBytes);
            Assert.Equal($".harness/exec-jobs/{fixture.ConversationId:D}/{job.Id:D}/stdout.log", job.StdoutPath);
            Assert.Equal($".harness/exec-jobs/{fixture.ConversationId:D}/{job.Id:D}/stderr.log", job.StderrPath);
            Assert.Equal(expectedHome, await File.ReadAllTextAsync(Path.Combine(agentWorkspace, job.StdoutPath!)));
            Assert.Equal("exact-err", await File.ReadAllTextAsync(Path.Combine(agentWorkspace, job.StderrPath!)));
            Assert.Equal("persistent", await File.ReadAllTextAsync(Path.Combine(expectedHome, "background-state")));

            var completionWake = await Scalar<string>(fixture.ConnectionString, """
                SELECT content FROM conversation_wakes
                WHERE kind='exec_job' AND source_id=@id AND delivered_at IS NULL;
                """, job.Id);
            Assert.Contains($"Job ID: {job.Id:D}", completionWake, StringComparison.Ordinal);
            Assert.Contains("Status: failed", completionWake, StringComparison.Ordinal);
            Assert.Contains("Captured output:", completionWake, StringComparison.Ordinal);
            Assert.DoesNotContain(expectedHome, completionWake, StringComparison.Ordinal);

            var payload = JsonSerializer.Serialize(await store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, job.Id, CancellationToken.None));
            using var payloadJson = JsonDocument.Parse(payload);
            Assert.Equal("failed", payloadJson.RootElement.GetProperty("status").GetString());
            Assert.Equal(7, payloadJson.RootElement.GetProperty("exit_code").GetInt32());
            Assert.Equal(expectedHome, payloadJson.RootElement.GetProperty("stdout_tail").GetString());
            Assert.Equal("exact-err", payloadJson.RootElement.GetProperty("stderr_tail").GetString());
            Assert.Equal(job.StdoutPath, payloadJson.RootElement.GetProperty("stdout_path").GetString());
            Assert.Equal(job.StderrPath, payloadJson.RootElement.GetProperty("stderr_path").GetString());
            Assert.True(payloadJson.RootElement.GetProperty("steer_on_complete").GetBoolean());

            var boundedRead = await store.GetProviderPayloadReadAsync(
                fixture.UserId, fixture.ConversationId, job.Id, CancellationToken.None,
                tailBytes: 5);
            Assert.True(boundedRead.ObservedTerminal);
            using (var boundedJson = JsonDocument.Parse(
                JsonSerializer.Serialize(boundedRead.Payload)))
            {
                Assert.Equal(".home", boundedJson.RootElement
                    .GetProperty("stdout_tail").GetString());
                Assert.True(boundedJson.RootElement
                    .GetProperty("stdout_truncated").GetBoolean());
                Assert.Equal("t-err", boundedJson.RootElement
                    .GetProperty("stderr_tail").GetString());
            }

            var historyPayload = JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                fixture.UserId,
                fixture.ConversationId,
                new ExecHistoryTool.Arguments(
                    5, DateTimeOffset.UtcNow.AddMinutes(-5), "failed", "background-state", true),
                CancellationToken.None));
            using var historyJson = JsonDocument.Parse(historyPayload);
            var historyJob = Assert.Single(
                historyJson.RootElement.GetProperty("jobs").EnumerateArray().ToArray());
            Assert.Equal(job.Id, historyJob.GetProperty("job_id").GetGuid());
            Assert.Equal(7, historyJob.GetProperty("exit_code").GetInt32());
            Assert.Equal(job.StdoutPath, historyJob.GetProperty("stdout_path").GetString());
            Assert.True(historyJob.GetProperty("steer_on_complete").GetBoolean());
            // The job failed by exit code, so it has no error text, and a null one is not written.
            Assert.False(historyJob.TryGetProperty("error", out _));
            Assert.False(historyJob.TryGetProperty("command", out _));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task UnlimitedBackgroundExecPersistsPolicyAndCompletesNormally()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);

            var jobId = await InsertJob(
                fixture, "printf unlimited", timeoutPolicy: "unlimited", timeoutSeconds: -1);
            var claim = await worker.ClaimAsync();
            Assert.Equal(jobId, claim?.Id);
            Assert.Equal("unlimited", claim?.TimeoutPolicy);
            Assert.Equal(-1, claim?.TimeoutSeconds);
            await worker.RunAsync(claim!);

            var completed = await ReadJob(fixture.ConnectionString, jobId);
            Assert.Equal("succeeded", completed.Status);
            Assert.Equal("unlimited", await File.ReadAllTextAsync(Path.Combine(
                workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), completed.StdoutPath!)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecStatusReportsOutputWhileTheJobIsStillRunning()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var store = Store(fixture, workspace, wake, broadcaster, cancellations);
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var jobId = await InsertJob(fixture, "printf live-output; sleep 30");
            var claim = await worker.ClaimAsync();
            Assert.Equal(jobId, claim?.Id);
            var running = worker.RunAsync(claim!);

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    var read = await store.GetProviderPayloadReadAsync(
                        fixture.UserId, fixture.ConversationId, jobId, timeout.Token);
                    using var document = JsonDocument.Parse(
                        JsonSerializer.Serialize(read.Payload));
                    var root = document.RootElement;
                    if (root.GetProperty("status").GetString() == "running"
                        && root.GetProperty("stdout_tail").GetString() == "live-output")
                    {
                        Assert.False(read.ObservedTerminal);
                        Assert.Equal(11, root.GetProperty("stdout_bytes").GetInt64());
                        Assert.Equal(
                            ExecJobStore.JobOutputPath(
                                fixture.ConversationId, jobId, "stdout.log"),
                            root.GetProperty("stdout_path").GetString());
                        break;
                    }
                    await Task.Delay(20, timeout.Token);
                }
            }
            finally
            {
                cancellations.Cancel(jobId);
                await running.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecStatusWaitReleasesAllWaitersWhenJobCompletes()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var store = Store(fixture, workspace, wake, broadcaster, cancellations);
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var releasePath = Path.Combine(
                workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "release-status-wait");
            var jobId = await InsertJob(
                fixture,
                "while [ ! -f release-status-wait ]; do sleep 0.02; done; printf completed");
            var claim = await worker.ClaimAsync();
            Assert.Equal(jobId, claim?.Id);
            var running = worker.RunAsync(claim!);

            var first = store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None,
                TimeSpan.FromSeconds(5));
            var second = store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None,
                TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            await File.WriteAllTextAsync(releasePath, "release");
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var result in await Task.WhenAll(first, second))
            {
                using var payload = JsonDocument.Parse(JsonSerializer.Serialize(result));
                Assert.Equal("succeeded", payload.RootElement.GetProperty("status").GetString());
                Assert.Equal("completed", payload.RootElement.GetProperty("stdout_tail").GetString());
                Assert.NotEqual(default, payload.RootElement.GetProperty("started_at").GetDateTime());
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecStatusWaitReturnsCurrentStateAtDeadline()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var store = Store(fixture, workspace, wake, broadcaster, cancellations);
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var jobId = await InsertJob(fixture, "sleep 30");
            var claim = await worker.ClaimAsync();
            Assert.Equal(jobId, claim?.Id);
            var running = worker.RunAsync(claim!);

            var result = await store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None,
                TimeSpan.FromMilliseconds(100));
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(result));
            Assert.Equal("running", payload.RootElement.GetProperty("status").GetString());

            var cancellation = await store.CancelAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None);
            Assert.True(cancellation.Cancelled);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecStatusWaitReleasesWhenJobIsCancelled()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var store = Store(fixture, workspace, wake, broadcaster, cancellations);
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var jobId = await InsertJob(fixture, "sleep 30");
            var claim = await worker.ClaimAsync();
            Assert.Equal(jobId, claim?.Id);
            var running = worker.RunAsync(claim!);
            var waiting = store.GetProviderPayloadAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None,
                TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Assert.False(waiting.IsCompleted);

            var cancellation = await store.CancelAsync(
                fixture.UserId, fixture.ConversationId, jobId, CancellationToken.None);
            Assert.True(cancellation.Cancelled);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(await waiting));
            Assert.Equal("cancelled", payload.RootElement.GetProperty("status").GetString());
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task BackgroundExecReportsTimeoutAndCancellationTruthfully()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();
            var worker = Worker(fixture, workspace, wake, cancellations, broadcaster);

            var timeoutJob = await InsertJob(
                fixture, "printf before-timeout; sleep 30", timeoutPolicy: "override", timeoutSeconds: 1);
            var timeoutClaim = await worker.ClaimAsync();
            Assert.Equal(timeoutJob, timeoutClaim?.Id);
            await worker.RunAsync(timeoutClaim!);
            var timedOut = await ReadJob(fixture.ConnectionString, timeoutJob);
            Assert.Equal("timed_out", timedOut.Status);
            Assert.Null(timedOut.ExitCode);
            Assert.Equal(
                "Background command exceeded the configured 1 second timeout.",
                timedOut.Error);
            Assert.Equal("before-timeout", await File.ReadAllTextAsync(Path.Combine(
                workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), timedOut.StdoutPath!)));

            var cancelledJob = await InsertJob(fixture, "printf before-cancel; sleep 30");
            var cancelledClaim = await worker.ClaimAsync();
            Assert.Equal(cancelledJob, cancelledClaim?.Id);
            cancellations.Cancel(cancelledJob);
            await worker.RunAsync(cancelledClaim!);
            var cancelled = await ReadJob(fixture.ConnectionString, cancelledJob);
            Assert.Equal("cancelled", cancelled.Status);
            Assert.Null(cancelled.ExitCode);
            Assert.Contains("cancelled", cancelled.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task CancellationBeforeProcessStartNeverRunsBackgroundCommand()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
            using var broadcaster = new AssistantDeltaBroadcaster();
            using var cancellations = new ExecJobCancellationCoordinator();
            var wake = new ExecJobWakeSignal();

            var cancellationMarker = Path.Combine(agentWorkspace, $"cancel-before-start-{Guid.NewGuid():N}");
            var cancellationJob = await InsertJob(fixture, $"touch -- '{cancellationMarker}'");
            var cancellationWorker = Worker(fixture, workspace, wake, cancellations, broadcaster);
            var cancellationClaim = await cancellationWorker.ClaimAsync();
            Assert.Equal(cancellationJob, cancellationClaim?.Id);
            cancellations.Cancel(cancellationJob);
            await cancellationWorker.RunAsync(cancellationClaim!);

            var cancelled = await ReadJob(fixture.ConnectionString, cancellationJob);
            Assert.Equal("cancelled", cancelled.Status);
            Assert.Equal("Background command was cancelled.", cancelled.Error);
            Assert.False(File.Exists(cancellationMarker));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).ManagedRootPath, true);
        }
    }

    [Fact]
    public async Task TailReadsRequireTheExactJobPathInsideTheOwningAgentWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-tail-tests", Guid.NewGuid().ToString("N"));
        var workspace = TestWorkspaces.Create(root);
        var owningAgent = workspace.EnsureAgentWorkspace(TestWorkspaces.Owner, Guid.NewGuid());
        var otherAgent = workspace.EnsureAgentWorkspace(TestWorkspaces.Owner, Guid.NewGuid());
        var conversationId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var relativePath = ExecJobStore.JobOutputPath(conversationId, jobId, "stdout.log");
        var owningPath = Path.Combine(owningAgent, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(owningPath)!);
        await File.WriteAllTextAsync(owningPath, "owner-output");
        var otherPath = Path.Combine(otherAgent, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        await File.WriteAllTextAsync(otherPath, "other-output");
        var outsidePath = Path.Combine(root, "outside.log");
        await File.WriteAllTextAsync(outsidePath, "outside-output");

        try
        {
            Assert.Equal("owner-output", ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stdout.log").Text);
            Assert.True(ExecJobStore.ReadTail(owningAgent, conversationId, jobId, relativePath, "stdout.log").Available);
            var shortTail = ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stdout.log", 6);
            Assert.Equal(("output", true, 12L),
                (shortTail.Text, shortTail.Truncated, shortTail.Bytes));
            var noTail = ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stdout.log", 0);
            Assert.Equal(("", true, 12L),
                (noTail.Text, noTail.Truncated, noTail.Bytes));
            Assert.Throws<ArgumentOutOfRangeException>(() => ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stdout.log",
                ExecJobStore.TailBytes + 1));
            Assert.Equal("other-output", ExecJobStore.ReadTail(
                otherAgent, conversationId, jobId, relativePath, "stdout.log").Text);
            File.Delete(owningPath);
            var missing = ExecJobStore.ReadTail(owningAgent, conversationId, jobId, relativePath, "stdout.log");
            Assert.False(missing.Available);
            Assert.NotNull(missing.Error);
            Assert.DoesNotContain(owningAgent, missing.Error, StringComparison.Ordinal);
            await File.WriteAllBytesAsync(owningPath, []);
            var empty = ExecJobStore.ReadTail(owningAgent, conversationId, jobId, relativePath, "stdout.log");
            Assert.True(empty.Available);
            Assert.Equal("", empty.Text);
            Assert.Equal(0, empty.Bytes);
            Assert.Null(empty.Error);
            File.Delete(owningPath);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stdout.log").Text);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, $"../{Path.GetFileName(outsidePath)}", "stdout.log").Text);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, Path.GetFullPath(outsidePath), "stdout.log").Text);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, Guid.NewGuid(), jobId, relativePath, "stdout.log").Text);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, Guid.NewGuid(), relativePath, "stdout.log").Text);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, jobId, relativePath, "stderr.log").Text);

            var linkedJobId = Guid.NewGuid();
            var linkedDirectory = Path.Combine(
                owningAgent, ".harness", "exec-jobs", conversationId.ToString("D"), linkedJobId.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(linkedDirectory)!);
            Directory.CreateSymbolicLink(linkedDirectory, Path.GetDirectoryName(outsidePath)!);
            Assert.Equal("", ExecJobStore.ReadTail(
                owningAgent, conversationId, linkedJobId,
                ExecJobStore.JobOutputPath(conversationId, linkedJobId, Path.GetFileName(outsidePath)),
                Path.GetFileName(outsidePath)).Text);
            Assert.ThrowsAny<IOException>(() => ExecJobStore.EnsureJobDirectory(
                owningAgent, conversationId, linkedJobId));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static async Task<Fixture> CreateFixture(string? schemaConnectionString = null)
    {
        var connectionString = schemaConnectionString ?? PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"exec-job-{Guid.NewGuid():N}", "Exec Job User",
            "http://stub/prefix/", "test-model"));
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent, @owner, 'Worker', 'Exact system prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation, @owner, @agent, 'Conversation');
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run, @owner, @conversation, 'queued');
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (@message, @owner, @conversation, @run, 0, 'user', 'Run background command');
            """, connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", user.Id);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("message", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
        return new Fixture(connectionString, user.Id, agentId, conversationId, runId);
    }

    // AC39's other half, spec 13.3: a daemon is live work even with no output, however long a timer has to run. A real process
    // under the real job worker holds the Pod through idle passes; only when it ends does the same pass stop it, the timer still waiting.
    // A schema of its own: another class's coordinator in the shared one would retire this owner's generation on its pass.
    [PostgreSqlFact]
    public async Task AC39_ARunningDaemonKeepsThePodWhileAFutureTimerDoesNot()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var fixture = await CreateFixture(schema.ConnectionString);
        var workspace = Workspace(fixture);
        var runtime = new TestExecRuntime(workspace);
        await using var rig = new OwnerRuntimeCoordinatorPostgreSqlTests.WorkRig(fixture.ConnectionString, runtime);
        await rig.StartAsync();
        var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
        using var wake = new ExecJobWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var cancellations = new ExecJobCancellationCoordinator();
        using var worker = Worker(fixture, workspace, wake, cancellations, broadcaster, owners: rig.Coordinator);
        var store = new ExecJobStore(configuration, workspace.AgentRoots(), wake, broadcaster, cancellations);
        try
        {
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using var timer = new NpgsqlCommand("""
                    INSERT INTO conversation_wakes (id, owner_user_id, conversation_id, kind, source_id, content, wake_at)
                    VALUES (gen_random_uuid(), @owner, @conversation, 'timer', gen_random_uuid(), 'Check back', clock_timestamp() + interval '1 day')
                    """, connection);
                timer.Parameters.AddWithValue("owner", fixture.UserId);
                timer.Parameters.AddWithValue("conversation", fixture.ConversationId);
                await timer.ExecuteNonQueryAsync(token);
            }
            var marker = Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "daemon.pid");
            var job = await InsertJob(fixture, "echo $$ > daemon.pid; while :; do sleep 1; done", "unlimited", -1);
            var claim = await worker.ClaimAsync(token);
            Assert.Equal(job, claim?.Id);
            var running = worker.RunAsync(claim!, CancellationToken.None);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                while (!File.Exists(marker) || new FileInfo(marker).Length == 0) await Task.Delay(50, deadline.Token);
            }
            var pid = int.Parse((await File.ReadAllTextAsync(marker, token)).Trim());
            Assert.Equal(1, rig.Pods.Creates);

            for (var pass = 0; pass < 3; pass++)
            {
                await rig.ReviewAsync();
                Assert.Equal(OwnerRuntimeStates.Ready, await rig.StateAsync(fixture.UserId));
            }
            Assert.Empty(rig.Pods.Deletes);
            Assert.Equal("running", (await ReadJob(fixture.ConnectionString, job)).Status);
            Assert.False(System.Diagnostics.Process.GetProcessById(pid).HasExited);

            await store.CancelAsync(fixture.UserId, fixture.ConversationId, job, token);
            await running.WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.Equal("cancelled", (await ReadJob(fixture.ConnectionString, job)).Status);

            await rig.ReviewAsync();
            Assert.Equal(OwnerRuntimeStates.Draining, await rig.StateAsync(fixture.UserId));
            await rig.ReviewAsync();
            Assert.Equal(OwnerRuntimeStates.Stopped, await rig.StateAsync(fixture.UserId));
            Assert.Equal(1L, await Scalar<long>(fixture.ConnectionString,
                "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND kind='timer' AND delivered_at IS NULL", fixture.ConversationId));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }

    private static async Task<Guid> InsertJob(
        Fixture fixture, string commandText, string timeoutPolicy = "default", int timeoutSeconds = 3600)
    {
        var toolId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var sequence = (int)(await Scalar<long>(fixture.ConnectionString,
            "SELECT count(*) FROM tool_executions WHERE run_id=@id", fixture.RunId) + 1);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH lifecycle_time AS (SELECT clock_timestamp() AS value)
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, command, status, stdout, stderr, exit_code, requested_at, completed_at)
            SELECT @tool, @owner, @agent, @conversation, @run, @sequence, @sequence,
                   @call, @command, 'succeeded', '{}', '', 0, value, value
            FROM lifecycle_time;
            INSERT INTO exec_jobs (
                id, owner_user_id, agent_id, conversation_id, originating_run_id,
                tool_execution_id, command, timeout_policy, timeout_seconds, status)
            VALUES (@job, @owner, @agent, @conversation, @run, @tool, @command,
                    @timeout_policy, @timeout_seconds, 'queued');
            """, connection);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("run", fixture.RunId);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("call", $"job_{sequence}");
        command.Parameters.AddWithValue("command", commandText);
        command.Parameters.AddWithValue("timeout_policy", timeoutPolicy);
        command.Parameters.AddWithValue("timeout_seconds", timeoutSeconds);
        await command.ExecuteNonQueryAsync();
        return jobId;
    }

    private static async Task WaitForStatus(string connectionString, Guid jobId, string status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!timeout.IsCancellationRequested)
        {
            if (await Scalar<string>(connectionString, "SELECT status FROM exec_jobs WHERE id=@id", jobId) == status)
                return;
            await Task.Delay(20, timeout.Token);
        }
        throw new TimeoutException($"Job {jobId} did not reach status {status}.");
    }

    private static ExecJobStore Store(Fixture fixture, WorkspaceSettings workspace,
        ExecJobWakeSignal wake, AssistantDeltaBroadcaster broadcaster,
        ExecJobCancellationCoordinator cancellations,
        ConversationWakeStore? conversationWakeStore = null,
        ConversationWakeSignal? conversationWakeSignal = null,
        ExecJobSchedulingPolicy? schedulingPolicy = null,
        IExecRuntime? execRuntime = null) => new(
        PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
        workspace.AgentRoots(), wake, broadcaster, cancellations,
        conversationWakeStore, conversationWakeSignal, schedulingPolicy, execRuntime is null ? null : new TestOwnerRuntimes(execRuntime));

    private static ExecJobWorker Worker(Fixture fixture, WorkspaceSettings workspace,
        ExecJobWakeSignal wake, ExecJobCancellationCoordinator cancellations,
        AssistantDeltaBroadcaster broadcaster,
        ConversationWakeStore? conversationWakeStore = null,
        ConversationWakeSignal? conversationWakeSignal = null,
        ExecJobSchedulingPolicy? schedulingPolicy = null,
        TestExecRuntime? runtime = null,
        IOwnerRuntimes? owners = null,
        TimeSpan? pollInterval = null)
    {
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        return new ExecJobWorker(
            PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
            workspace.AgentRoots(), wake, cancellations, readiness, broadcaster,
            owners ?? new TestOwnerRuntimes(runtime ?? new TestExecRuntime(workspace)),
            NullLogger<ExecJobWorker>.Instance,
            conversationWakeStore,
            conversationWakeSignal, schedulingPolicy: schedulingPolicy)
        { PollInterval = pollInterval ?? TimeSpan.FromSeconds(2) };
    }

    private static WorkspaceSettings Workspace(Fixture fixture)
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-job-tests", fixture.RunId.ToString("N"));
        Directory.CreateDirectory(root);
        return TestWorkspaces.Create(root);
    }

    private sealed class TestExecRuntime(
        WorkspaceSettings workspaces,
        Func<Task<RuntimeLifecycleSnapshot?>>? lifecycle = null,
        Func<CancellationToken, Task<ExecFileResult>>? fileExecution = null,
        Exception? connectionFailure = null) : IExecRuntime
    {
        private readonly TrackedFileExecutionRegistry _files = new(Guid.NewGuid());
        internal ExecFileRuntimeState FileState => _files.State();
        public ExecFileFence FileExecutionFence => _files.State().Fence;
        public Task<ExecFileControlResult> RecoverFileExecutionsAsync(CancellationToken token) =>
            _files.ResetAsync(FileExecutionFence, token);
        public Task<ExecFileControlResult> CancelFileExecutionAsync(ExecFileFence fence, Guid id, CancellationToken token) =>
            _files.CancelAndJoinAsync(fence, id, token);
        public Task<ExecFileResult> ExecuteBackgroundAsync(ExecRootDescriptor root, Guid id, ExecFileFence fence, string command,
            string stdoutPath, string stderrPath, TimeSpan? timeout, CancellationToken token) =>
            connectionFailure is not null ? Task.FromException<ExecFileResult>(connectionFailure) : _files.DispatchAsync(fence, id, (owner, lifetime) => fileExecution?.Invoke(lifetime)
                ?? ExecFileExecution.ExecuteAsync(command, workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId), stdoutPath, stderrPath,
                    timeout, lifetime, false, owner), CancellationToken.None).WaitAsync(token);
        public Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken) =>
            lifecycle?.Invoke() ?? Task.FromResult<RuntimeLifecycleSnapshot?>(null);

        public Task<ExecTool.ExecResult> ExecuteAsync(
            ExecRootDescriptor root,
            Guid runId,
            string command,
            TimeSpan timeout,
            Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) =>
            ExecTool.ExecuteAsync(
                command,
                workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId),
                timeout,
                cancellationToken,
                executionId);

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ReadInteractiveAsync(
            Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

        public Task CloseInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static async Task<JobState> ReadOnlyJob(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT id FROM exec_jobs", connection);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        Assert.Single(ids);
        return await ReadJob(connectionString, ids[0]);
    }

    private static async Task<JobState> ReadJob(string connectionString, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT id, owner_user_id, agent_id, conversation_id, originating_run_id, status,
                   exit_code, error, stdout_bytes, stderr_bytes, stdout_path, stderr_path
            FROM exec_jobs WHERE id=@id;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new JobState(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
            reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private static async Task<T> Scalar<T>(string connectionString, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static OpenAiCompatibleContextService CreateProviderContextService() => new(
        new StubHttpClientFactory(new StubHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath switch
            {
                "/prefix/props" => Json("{\"default_generation_settings\":{\"n_ctx\":8195},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}"),
                "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"test-model\",\"n_ctx\":8195}]}"),
                "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
                "/prefix/tokenize" => Json("{\"tokens\":[1,2,3]}"),
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
            }))));

    private static HttpResponseMessage Json(string content) =>
        new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage Sse(string content) =>
        new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(content, System.Text.Encoding.UTF8, "text/event-stream")
        };

    private static string ToolStream(string id, string name, string arguments) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments } } } }, finish_reason = (string?)null } }
        }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";

    private static string TextStream(string text) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = "stop" } } })
        + "\n\ndata: [DONE]\n\n";

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed record Fixture(string ConnectionString, Guid UserId, Guid AgentId, Guid ConversationId, Guid RunId);
    private sealed record JobState(
        Guid Id, Guid OwnerId, Guid AgentId, Guid ConversationId, Guid RunId, string Status,
        int? ExitCode, string? Error, long StdoutBytes, long StderrBytes, string? StdoutPath, string? StderrPath);
}
