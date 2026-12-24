using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    // A runtime whose browser-ownership catalogue cannot be read: deletion settlement is unavailable.
    private sealed class UnreachableBrowserRuntime : IExecRuntime
    {
        private readonly IExecRuntime inner = new NoopExecRuntime();
        private int ownershipReads;
        internal int OwnershipReads => Volatile.Read(ref ownershipReads);
        public ExecFileFence? FileExecutionFence => inner.FileExecutionFence;

        public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ownershipReads);
            throw new IOException("Fixture browser runtime is unreachable.");
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
            Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) =>
            inner.ExecuteAsync(root, runId, command, timeout, executionId, cancellationToken);

        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId,
            ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) =>
            inner.ExecuteInteractiveAsync(root, runId, arguments, activeSessionLimit, cancellationToken);

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) =>
            inner.ExecutePlaywrightAsync(agentId, runId, conversationId, arguments, cancellationToken);

        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
            int waitSeconds, CancellationToken cancellationToken) =>
            inner.ReadInteractiveAsync(agentId, runId, sessionId, offset, waitSeconds, cancellationToken);

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken cancellationToken) => inner.ListInteractiveSessionsAsync(agentId, runId, cancellationToken);

        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            inner.CloseInteractiveSessionsAsync(agentId, runId, cancellationToken);

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            inner.CloseAllInteractiveSessionsAsync(cancellationToken);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCronDeletionUnavailableCases
    {
        // cron_edit remove deletes the job's conversation through the shared deletion settlement. When
        // that settlement cannot confirm browser cleanup, the tool receipt says so, the job is kept and
        // the run continues with the model's next step.
        [PostgreSqlFact]
        public async Task CronEditRemoveWithUnavailableDeletionSettlementKeepsTheJobAndReportsIt()
        {
            var fixture = await CreateFixture();
            try
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Postgres"] = fixture.ConnectionString
                    })
                    .Build();
                var runtime = new UnreachableBrowserRuntime();
                var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration,
                    new RunExecutionSettlement(), new TestOwnerRuntimes(runtime), new RunWorkerWakeSignal(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
                var registry = new ProviderRegistryStore(configuration);
                using var wakeSignal = new CronJobWakeSignal();
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    providerCalls++;
                    if (providerCalls == 1)
                        return Sse(HttpStatusCode.OK, ToolStream("cron-create", CronTools.EditName,
                            "{\"action\":\"create\",\"prompt\":\"Inspect once.\",\"interval_seconds\":3600}"));
                    if (providerCalls == 2)
                    {
                        var job = Assert.Single((await store.ListAsync(fixture.UserId, fixture.AgentId, default))!);
                        return Sse(HttpStatusCode.OK, ToolStream("cron-remove", CronTools.EditName,
                            JsonSerializer.Serialize(new { action = "remove", job_id = job.Id, expected_revision = job.Revision })));
                    }
                    return Sse(HttpStatusCode.OK, TextStream("done"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    cronJobStore: store, providerRegistry: registry, cronJobWakeSignal: wakeSignal);

                Assert.Equal(3, providerCalls);
                Assert.True(runtime.OwnershipReads > 0);
                Assert.Single((await store.ListAsync(fixture.UserId, fixture.AgentId, default))!);
                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(2, executions.Length);
                Assert.Equal("succeeded", executions[0].Status);
                Assert.Equal("execution_failed", executions[1].Status);
                using var receipt = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.StartsWith("Browser cleanup is unavailable or unconfirmed. The scheduled job was retained;",
                    receipt.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Only a run in a cron job's conversation can change what the cron scheduler or the one-shot retirement worker finds,
        // so only such a run wakes them when it ends (RunClaim.CronConversation).
        [PostgreSqlFact]
        public async Task ClaimMarksOnlyRunsOfACronJobsConversation()
        {
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            try
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = fixture.ConnectionString })
                    .Build();
                var ordinary = (await RunWorker.ClaimAsync(fixture.ConnectionString, token))!;
                Assert.Equal(fixture.RunId, ordinary.Id);
                Assert.False(ordinary.CronConversation);
                await using (var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var finish = new Npgsql.NpgsqlCommand(
                        "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", connection);
                    finish.Parameters.AddWithValue("run", fixture.RunId);
                    await finish.ExecuteNonQueryAsync(token);
                }

                var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(fixture.UserId, token);
                var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration,
                    new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
                var now = DateTime.UtcNow;
                var created = await store.CreateAsync(fixture.UserId, fixture.AgentId,
                    new CronJobInput("Check in.", 60, 60, false, false, provider!, provider!.Model, null), now.AddMinutes(-2), token);
                Assert.Equal(CronMutationStatus.Succeeded, created.Status);
                var queued = await store.ProcessOneAsync(fixture.UserId, now, token);
                Assert.NotNull(queued.QueuedRunId);
                var scheduled = (await RunWorker.ClaimAsync(fixture.ConnectionString, token))!;
                Assert.Equal(queued.QueuedRunId, scheduled.Id);
                Assert.True(scheduled.CronConversation);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
