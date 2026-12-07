using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Which calls of one provider turn may run together (RunWorker.CallConcurrency).</summary>
public sealed class ToolCallConcurrencyTests
{
    private static RunWorker.ToolCallConcurrency Of(string name, object arguments, Guid? defaultNode = null)
    {
        var json = JsonSerializer.Serialize(arguments);
        // A malformed call also classifies (it runs nothing), so prove each case is admitted as written.
        Assert.Null(RunWorker.AdmitToolCall(new("call", name, json), "test", HarnessToolCatalog.KnownTools).Error);
        return RunWorker.ConcurrencyOf(new("call", name, json), HarnessToolCatalog.KnownTools, defaultNode);
    }

    [Fact]
    public void PureReadsRunTogetherOnHarness()
    {
        foreach (var (name, arguments) in new (string, object)[]
        {
            (FileTools.ReadName, new { path = "a.txt" }),
            (FileTools.ListName, new { path = "." }),
            (FileTools.SearchName, new { query = "x" }),
            (WebFetchTool.Name, new { url = "https://example.com/" }),
            (WebSearchTool.Name, new { query = "q" }),
            (MemoryTools.SearchName, new { query = "q" }),
            (MemoryTools.ListName, new { }),
            (CronTools.ListName, new { }),
            (ExecHistoryTool.Name, new { }),
            (ExecStatusTool.Name, new { job_id = Guid.NewGuid() }),
            (LanguageTools.DiagnosticsName, new { path = "a.cs" }),
            (LanguageTools.NavigateName, new { action = "symbols", path = "a.cs" })
        })
            Assert.True(Of(name, arguments) == RunWorker.ToolCallConcurrency.ConcurrentRead, name);
    }

    [Fact]
    public void WritesDevicesAndSharedStateAreSerialBarriers()
    {
        foreach (var (name, arguments) in new (string, object)[]
        {
            (FileTools.EditName, new { path = "a.txt", old_text = "a", new_text = "b" }),
            (FileTools.CreateName, new { path = "b.txt", content = "b" }),
            (ExecTool.Name, new { command = "true" }),
            (ExecTool.Name, new { command = "true", background = true, parallel = true }),
            (MemoryTools.EditName, new { action = "remember", content = "x" }),
            (ContextTools.StatusName, new { }),
            (LanguageTools.DiagnosticsName, new { scope = LanguageTools.ProjectScope }),
            // Waiting for a job is a synchronization point: later reads see what it left behind.
            (ExecStatusTool.Name, new { job_id = Guid.NewGuid(), wait_seconds = 5 }),
            (FileTools.ReadName, new { path = "a.txt", node = "workstation" })
        })
            Assert.True(Of(name, arguments) == RunWorker.ToolCallConcurrency.Exclusive, name);
        // The conversation's default node may be a device, so its file reads stay serial.
        Assert.Equal(RunWorker.ToolCallConcurrency.Exclusive, Of(FileTools.ReadName, new { path = "a.txt" }, Guid.NewGuid()));
        // A read that is not node-capable is unaffected by the default node.
        Assert.Equal(RunWorker.ToolCallConcurrency.ConcurrentRead, Of(WebFetchTool.Name, new { url = "https://example.com/" }, Guid.NewGuid()));
    }

    [Fact]
    public void ParallelExecAndMalformedCallsKeepTheirClasses()
    {
        Assert.Equal(RunWorker.ToolCallConcurrency.ParallelExec, Of(ExecTool.Name, new { command = "true", parallel = true }));
        Assert.Equal(RunWorker.ToolCallConcurrency.ConcurrentRead,
            RunWorker.ConcurrencyOf(new("call", FileTools.ReadName, "{\"path\":1}"), HarnessToolCatalog.KnownTools));
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>Read waves in the Harness-owned loop: overlap, call-order results, serial barriers.</summary>
    public sealed class ParallelReadCases
    {
        [PostgreSqlFact]
        public async Task ConsecutiveReadsOverlapAndReturnResultsInCallOrder()
        {
            var fixture = await CreateFixture();
            await using var server = new WebFetchServiceTests.HttpFixture();
            // Neither page answers until both requests have arrived: a serial group would time out here.
            var arrived = 0;
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<NetworkStream, CancellationToken, Task> Barrier(string body) => async (stream, token) =>
            {
                if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
                await both.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await WebFetchServiceTests.HttpFixture.Ok("text/plain", body)(stream, token);
            };
            server.Route("/first", Barrier("first page"));
            server.Route("/second", Barrier("second page"));
            using var fetch = WebFetchServiceTests.FixtureOnly(server);
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var turns = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    if (++turns == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                        [
                            new("fetch-first", WebFetchTool.Name, JsonSerializer.Serialize(new { url = $"http://docs.test:{server.Port}/first" })),
                            new("fetch-second", WebFetchTool.Name, JsonSerializer.Serialize(new { url = $"http://docs.test:{server.Port}/second" }))
                        ], new(null, null, null), HarnessFinishReason.ToolCalls));
                    var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                    Assert.Equal(new[] { "fetch-first", "fetch-second" }, results.Select(result => result.ToolCallId));
                    Assert.Contains("first page", results[0].Content, StringComparison.Ordinal);
                    Assert.Contains("second page", results[1].Content, StringComparison.Ordinal);
                    return Task.FromResult(new HarnessTurnResult(null, null, "Both read.", null, [], new(null, null, null),
                        HarnessFinishReason.Completed));
                }, providerType: claim.ProviderType);
                await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor, new WebMetrics(),
                    ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                    cancellationToken: TestContext.Current.CancellationToken,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), webFetch: fetch);

                Assert.Equal(2, turns);
                Assert.True(both.Task.IsCompletedSuccessfully);
                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "fetch-first", "fetch-second" }, executions.Select(item => item.ProviderCallId));
                Assert.Equal(new[] { "succeeded", "succeeded" }, executions.Select(item => item.Status));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task AnEditBetweenReadsIsABarrier()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllTextAsync(Path.Combine(workspace, "note.txt"), "before\n", TestContext.Current.CancellationToken);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var turns = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    if (++turns == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                        [
                            new("read-before", FileTools.ReadName, "{\"path\":\"note.txt\"}"),
                            new("edit", FileTools.EditName, "{\"path\":\"note.txt\",\"old_text\":\"before\",\"new_text\":\"after\"}"),
                            new("read-after", FileTools.ReadName, "{\"path\":\"note.txt\"}"),
                            new("list-after", FileTools.ListName, "{\"path\":\".\"}")
                        ], new(null, null, null), HarnessFinishReason.ToolCalls));
                    var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                    Assert.Equal(new[] { "read-before", "edit", "read-after", "list-after" }, results.Select(result => result.ToolCallId));
                    Assert.Contains("before", results[0].Content, StringComparison.Ordinal);
                    Assert.DoesNotContain("after", results[0].Content, StringComparison.Ordinal);
                    Assert.Contains("after", results[2].Content, StringComparison.Ordinal);
                    return Task.FromResult(new HarnessTurnResult(null, null, "Edited.", null, [], new(null, null, null),
                        HarnessFinishReason.Completed));
                }, providerType: claim.ProviderType);
                await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, workspaceSettings, claim, executor, new WebMetrics(),
                    ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                    cancellationToken: TestContext.Current.CancellationToken,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

                Assert.Equal(2, turns);
                Assert.Equal(new[] { "succeeded", "succeeded", "succeeded", "succeeded" },
                    (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId)).Select(item => item.Status));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
