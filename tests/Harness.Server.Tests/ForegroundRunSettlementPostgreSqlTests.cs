using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ForegroundRunSettlementPostgreSqlCases
    {
        // A turn resumed after a restart starts nothing (no provider call, so no file tool either) until its owner's startup recovery
        // has joined what the interrupted run may have left running; a recovery that never completes fails the run with its reason.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AResumedRunWaitsForItsOwnersStartupRecoveryBeforeAnything(bool recoveryFails)
        {
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            Task? running = null;
            try
            {
                await ConfigureCodexProvider(fixture);
                var calls = 0;
                var executor = new DelegateTurnExecutor((_, _, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult(new HarnessTurnResult("thread", "turn", "Finished", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed));
                });
                var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var runtimes = new TestOwnerRuntimes { StartupRecovered = recovered.Task };
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                running = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor, ownerRuntimes: runtimes,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                Assert.False(running.IsCompleted);
                Assert.Equal(0, Volatile.Read(ref calls));

                if (recoveryFails)
                {
                    recovered.SetException(new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.Quarantined, "not yet confirmed stopped"));
                    var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => running.WaitAsync(TimeSpan.FromSeconds(30), token));
                    Assert.Contains("not yet confirmed stopped", RunWorker.FailureText(refused), StringComparison.Ordinal);
                    Assert.Equal(0, Volatile.Read(ref calls));
                }
                else
                {
                    recovered.SetResult();
                    await running.WaitAsync(TimeSpan.FromSeconds(30), token);
                    Assert.Equal(1, Volatile.Read(ref calls));
                    Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                }
            }
            finally
            {
                if (running is not null) await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None));
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A context capture is deliberately not awaited, so it can still be inserting as the native turn settles. Its
        // foreign keys take key-share on the conversation and then the run; settling must not need the opposite order.
        [PostgreSqlFact]
        public async Task ARunSettlingBesideAnInFlightContextCaptureNeitherWaitsNorDeadlocks()
        {
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            await using var capture = new NpgsqlConnection(fixture.ConnectionString);
            await capture.OpenAsync(token);
            await using var captureTransaction = await capture.BeginTransactionAsync(token);
            Task KeyShare(string table, Guid id)
            {
                var command = new NpgsqlCommand($"SELECT 1 FROM {table} WHERE id=@id FOR KEY SHARE", capture, captureTransaction);
                command.Parameters.AddWithValue("id", id);
                return command.ExecuteScalarAsync(token);
            }
            Task? settling = null;
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, _, _) =>
                {
                    await KeyShare("conversations", fixture.ConversationId);
                    return new HarnessTurnResult("thread", "turn", "Finished", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                settling = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                // The capture still holds the conversation, so a settlement that needs it can only be waiting.
                await settling.WaitAsync(TimeSpan.FromSeconds(30), token);
                await KeyShare("runs", fixture.RunId);
                await captureTransaction.CommitAsync(token);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally
            {
                await capture.CloseAsync();
                // A failure above must report itself, not a deletion racing the run it left settling.
                if (settling is not null) await Task.WhenAny(settling, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None));
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A row that references the run (a context capture, a tool row) takes key-share on it while its insert is in flight. The
        // run's output fences exclude writers of the run row, not those foreign-key checks, so a run never waits for one.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARunSavesItsOutputWhileAnotherTransactionHoldsKeyShareOnItsRow(bool native)
        {
            var fixture = await CreateFixture();
            var token = TestContext.Current.CancellationToken;
            await using var capture = new NpgsqlConnection(fixture.ConnectionString);
            await capture.OpenAsync(token);
            Task? running = null;
            try
            {
                await ConfigureCodexProvider(fixture);
                var calls = 0;
                var executor = new DelegateTurnExecutor(async (_, request, callToken) =>
                {
                    calls++;
                    if (native)
                    {
                        // Completed output is saved while the provider turn is still open.
                        await request.OutputCompletedCallback!([new(false, "Saved beside the capture.")], callToken);
                        return new HarnessTurnResult("thread", "turn", "Saved beside the capture.", null, [],
                            new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                    }
                    // The first deferred turn is accepted with a tool call, the second ends the run.
                    return calls == 1
                        ? new HarnessTurnResult(null, null, null, null, [new("missing", "no_such_tool", "{}")],
                            new HarnessTurnUsage(null, null, null), HarnessFinishReason.ToolCalls)
                        : new HarnessTurnResult(null, null, "Saved beside the capture.", null, [],
                            new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await using var captureTransaction = await capture.BeginTransactionAsync(token);
                await using (var keyShare = new NpgsqlCommand("SELECT 1 FROM runs WHERE id=@id FOR KEY SHARE", capture, captureTransaction))
                {
                    keyShare.Parameters.AddWithValue("id", claim.Id);
                    Assert.Equal(1, await keyShare.ExecuteScalarAsync(token));
                }
                running = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: native
                        ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: native ? null : new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                // The key-share is still held: a fence that conflicts with it could only be waiting here.
                await running.WaitAsync(TimeSpan.FromSeconds(30), token);
                await captureTransaction.CommitAsync(token);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Contains("Saved beside the capture.", state.Messages);
                Assert.Equal(native ? 1 : 2, calls);
            }
            finally
            {
                await capture.CloseAsync();
                if (running is not null) await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None));
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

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
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(failure));
                tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("execution_failed", tool.Status);
                Assert.Equal(1, runtime.CallCount);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // An inline provider that fails after one of its admitted callbacks failed: the provider's
        // failure stays the run's primary outcome, and the callback's own failure is diagnosed
        // instead of being dropped. A provider that reports the callback failure as its cause
        // already carries it, so nothing extra is logged then.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailedInlineProviderKeepsPrimaryAndDiagnosesDistinctCallbackFailure(bool providerWrapsCallbackFailure)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var runtime = new RecordingExecRuntime(Workspace(fixture))
                {
                    ExecutionOverride = _ => throw new ForegroundSettlementException(
                        "Fixture native settlement remains unknown; no command was replayed.")
                };
                var providerFailure = (Exception?)null;
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    try
                    {
                        await request.OrderedToolCallback!(new HarnessToolInvocation(
                            new HarnessToolCall("uncertain-native", ExecTool.Name, "{\"command\":\"true\"}"), []), token);
                    }
                    catch (ForegroundSettlementException callback)
                    {
                        providerFailure = new InvalidOperationException("Fixture provider stream broke after the tool.",
                            providerWrapsCallbackFailure ? callback : null);
                    }
                    throw providerFailure ?? new InvalidOperationException("The fixture callback unexpectedly succeeded.");
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Unexpected remote request.")));
                var logger = new TensorFoldServerStatsTests.RecordingLogger<RunWorker>();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: executor, execRuntime: runtime, logger: logger,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
                Assert.Same(providerFailure, failure);
                Assert.Equal(1, runtime.CallCount);
                var secondary = logger.Entries.Where(entry =>
                    entry.Message.Contains("an admitted tool callback also failed", StringComparison.Ordinal)).ToArray();
                if (providerWrapsCallbackFailure) Assert.Empty(secondary);
                else
                {
                    var entry = Assert.Single(secondary);
                    Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
                    Assert.Contains(claim.Id.ToString(), entry.Message, StringComparison.Ordinal);
                    Assert.Contains("(InvalidOperationException)", entry.Message, StringComparison.Ordinal);
                    Assert.Contains("(ForegroundSettlementException)", entry.Message, StringComparison.Ordinal);
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}

public sealed class RunWorkerSecondaryCallbackFailureTests
{
    [Fact]
    public void ProviderCausesCancellationsAndDuplicatesAreNotSecondary()
    {
        var callback = new ForegroundSettlementException("callback");
        var distinct = new IOException("distinct");
        var wrapped = new InvalidOperationException("provider", new AggregateException(callback));
        var joined = new AggregateException(callback, new TaskCanceledException(), distinct, distinct);

        Assert.Equal(new Exception[] { distinct }, RunWorker.SecondaryCallbackFailures(wrapped, callback, joined));
        Assert.Equal(new Exception[] { callback, distinct },
            RunWorker.SecondaryCallbackFailures(new InvalidOperationException("provider"), callback, joined));
        Assert.Empty(RunWorker.SecondaryCallbackFailures(callback, callback, new AggregateException(callback)));
        Assert.Empty(RunWorker.SecondaryCallbackFailures(new TimeoutException(),
            new OperationCanceledException(), null));
    }
}
