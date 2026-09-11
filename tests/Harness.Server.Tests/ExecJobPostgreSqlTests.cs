using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecJobPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task JobReadsReportNoticeDispositionWithoutAcknowledgingIt()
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
                var status = JsonSerializer.SerializeToElement(await store.GetProviderPayloadAsync(
                    fixture.UserId, fixture.ConversationId, jobId, TestContext.Current.CancellationToken));
                var history = JsonSerializer.SerializeToElement(await store.ListProviderPayloadAsync(
                    fixture.UserId, fixture.ConversationId,
                    new ExecHistoryTool.Arguments(5, null, null, null, false),
                    TestContext.Current.CancellationToken));
                var listedJob = Assert.Single(history.GetProperty("jobs").EnumerateArray());
                foreach (var payload in new[] { status, listedJob })
                {
                    var notice = payload.GetProperty("completion_notice_at_read");
                    Assert.Equal(kind, notice.GetProperty("kind").GetString());
                    if (kind is "not_queued" or "pending")
                    {
                        Assert.Equal(JsonValueKind.Null, notice.GetProperty("at").ValueKind);
                        Assert.Equal(JsonValueKind.Null, notice.GetProperty("run_id").ValueKind);
                    }
                    else
                    {
                        Assert.Equal(fixture.RunId, notice.GetProperty("run_id").GetGuid());
                        Assert.True(notice.GetProperty("at").TryGetDateTimeOffset(out _));
                    }
                }
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).RootPath, true);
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
                using var worker = new ExecJobWorker(configuration, workspace,
                    new ExecJobWakeSignal(), cancellations, ready, broadcaster,
                    new TestExecRuntime(workspace, fileExecution: _ => throwFromRuntime
                        ? Task.FromException<ExecFileResult>(new InvalidOperationException(diagnostic))
                        : Task.FromResult(new ExecFileResult("execution_failed", null, diagnostic, 0, 0))),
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
            Directory.Delete(workspace.RootPath, true);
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
            worker = new ExecJobWorker(configuration, workspace, new ExecJobWakeSignal(),
                cancellations, readiness, broadcaster,
                new TestExecRuntime(workspace, () => ++polls == 1
                    ? Task.FromResult<RuntimeLifecycleSnapshot?>(null)
                    : Task.FromException<RuntimeLifecycleSnapshot?>(failure)),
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
                new OpenAiChatTransport(factory), new OpenAiEmbeddingTransport(factory));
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
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.AgentId);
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
            Assert.True(historyJob.TryGetProperty("error", out _));
            Assert.False(historyJob.TryGetProperty("command", out _));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).RootPath, true);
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
                workspace.EnsureAgentWorkspace(fixture.AgentId), completed.StdoutPath!)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            Directory.Delete(Workspace(fixture).RootPath, true);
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
                workspace.EnsureAgentWorkspace(fixture.AgentId), "release-status-wait");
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
            Directory.Delete(Workspace(fixture).RootPath, true);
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
                workspace.EnsureAgentWorkspace(fixture.AgentId), timedOut.StdoutPath!)));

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
            Directory.Delete(Workspace(fixture).RootPath, true);
        }
    }

    [PostgreSqlFact]
    public async Task CancellationBeforeProcessStartNeverRunsBackgroundCommand()
    {
        var fixture = await CreateFixture();
        try
        {
            var workspace = Workspace(fixture);
            var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.AgentId);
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
            Directory.Delete(Workspace(fixture).RootPath, true);
        }
    }

    [Fact]
    public async Task TailReadsRequireTheExactJobPathInsideTheOwningAgentWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-tail-tests", Guid.NewGuid().ToString("N"));
        var workspace = new WorkspaceSettings(root);
        var owningAgent = workspace.EnsureAgentWorkspace(Guid.NewGuid());
        var otherAgent = workspace.EnsureAgentWorkspace(Guid.NewGuid());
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

    private static async Task<Fixture> CreateFixture()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
        ConversationWakeSignal? conversationWakeSignal = null) => new(
        PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
        workspace, wake, broadcaster, cancellations,
        conversationWakeStore, conversationWakeSignal);

    private static ExecJobWorker Worker(Fixture fixture, WorkspaceSettings workspace,
        ExecJobWakeSignal wake, ExecJobCancellationCoordinator cancellations,
        AssistantDeltaBroadcaster broadcaster,
        ConversationWakeStore? conversationWakeStore = null,
        ConversationWakeSignal? conversationWakeSignal = null)
    {
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        return new ExecJobWorker(
            PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
            workspace, wake, cancellations, readiness, broadcaster,
            new TestExecRuntime(workspace),
            NullLogger<ExecJobWorker>.Instance,
            conversationWakeStore,
            conversationWakeSignal);
    }

    private static WorkspaceSettings Workspace(Fixture fixture)
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-exec-job-tests", fixture.RunId.ToString("N"));
        Directory.CreateDirectory(root);
        return new WorkspaceSettings(root);
    }

    private sealed class TestExecRuntime(
        WorkspaceSettings workspaces,
        Func<Task<RuntimeLifecycleSnapshot?>>? lifecycle = null,
        Func<CancellationToken, Task<ExecFileResult>>? fileExecution = null) : IExecRuntime
    {
        public Task<RuntimeLifecycleSnapshot?> GetLifecycleAsync(CancellationToken cancellationToken) =>
            lifecycle?.Invoke() ?? Task.FromResult<RuntimeLifecycleSnapshot?>(null);

        public Task<ExecTool.ExecResult> ExecuteAsync(
            Guid agentId,
            string command,
            TimeSpan timeout,
            Guid executionId,
            CancellationToken cancellationToken) =>
            ExecTool.ExecuteAsync(
                command,
                workspaces.EnsureAgentWorkspace(agentId),
                timeout,
                cancellationToken,
                executionId);

        public Task<ExecFileResult> ExecuteToFilesAsync(
            Guid agentId,
            string command,
            string stdoutRelativePath,
            string stderrRelativePath,
            TimeSpan? timeout,
            CancellationToken cancellationToken) =>
            fileExecution?.Invoke(cancellationToken) ?? ExecFileExecution.ExecuteAsync(
                command,
                workspaces.EnsureAgentWorkspace(agentId),
                stdoutRelativePath,
                stderrRelativePath,
                timeout,
                cancellationToken,
                useTrustedLauncher: false);

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            Guid agentId, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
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
