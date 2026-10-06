using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task DecodedNulInUnsupportedFileKeyReturnsPersistedToolFailureInsteadOfBreakingRun()
    {
        var fixture = await CreateFixture();
        try
        {
            await ConfigureCodexProvider(fixture);
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                var result = await request.OrderedToolCallback!(new HarnessToolInvocation(
                    new HarnessToolCall("invalid-file-key", FileTools.ListName, "{\"untrusted\\u0000key\":true}"), []), token);
                Assert.False(result.Success);
                return new HarnessTurnResult("thread", "turn", "Argument failure acknowledged", null, [],
                    new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed,
                    [new HarnessOutputItem(false, "Argument failure acknowledged")]);
            });
            using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request")));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                providerTurnExecutor: executor,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
            var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            Assert.Equal("malformed_arguments", tool.Status);
            Assert.NotNull(tool.ProviderResultContent);
            Assert.True(TextBounds.IsPersistable(tool.ProviderResultContent!));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncertainForegroundSettlementStopsProviderEvenIfItSwallowsCallbackFailure(bool providerSwallows)
    {
        var fixture = await CreateFixture();
        var providerCalls = 0;
        try
        {
            await ConfigureCodexProvider(fixture);
            var runtime = new RecordingExecRuntime(Workspace(fixture))
            {
                ExecutionOverride = _ => throw new ForegroundSettlementException(
                    "Fixture native settlement remains unknown; no command was replayed.")
            };
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                providerCalls++;
                try
                {
                    await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("uncertain-native", ExecTool.Name, "{\"command\":\"true\"}"), []), token);
                }
                catch (ForegroundSettlementException) when (providerSwallows) { }
                return new HarnessTurnResult("thread", "turn", "Must not be published", null, [],
                    new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed,
                    [new HarnessOutputItem(false, "Must not be published")]);
            });
            using var client = new HttpClient(new StubHandler(_ =>
                throw new InvalidOperationException("Unexpected remote request.")));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var failure = await Assert.ThrowsAsync<ForegroundSettlementException>(() => ExecuteClaimedRunAsync(
                fixture.ConnectionString, null, Workspace(fixture), client, claim,
                providerTurnExecutor: executor, execRuntime: runtime,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
            Assert.Equal(1, providerCalls);
            Assert.Equal(1, runtime.CallCount);
            var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            Assert.Equal("running", tool.Status);
            Assert.Null(tool.ProviderResultContent);
            // The hosted policy finalizes durable records; it must not turn the
            // uncertain callback into a successful tool boundary or retry it.
            await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.Id, RunWorker.FailureText(failure));
            tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            Assert.Equal("execution_failed", tool.Status);
            Assert.Equal(1, runtime.CallCount);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }
}
