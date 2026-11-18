using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecInteractiveToolTests
{
    [Theory]
    [InlineData("{\"action\":\"start\",\"command\":\"\\uD800\"}")]
    [InlineData("{\"action\":\"start\",\"\\uDC00\":true}")]
    [InlineData("{\"action\":\"\\uD800\"}")]
    public void InvalidUnicodeEscapesReturnArgumentError(string json)
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.NotNull(error);
    }

    [Fact]
    public void ValidUnicodeSurrogatePairIsPreserved()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            "{\"action\":\"start\",\"command\":\"echo \\uD83D\\uDE00\"}",
            out var arguments, out var error));
        Assert.Null(error);
        Assert.Equal("echo 😀", arguments!.Command);
    }

    [Fact]
    public async Task BinaryTerminalPreviewKeepsRawOffsetsAndPersistableBoundedAuditText()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add(
            "import sys; sys.stdout.buffer.write(b'\\x00' * 30000 + b'\\n'); sys.stdout.flush(); " +
            "print('Harness interactive cleanup confirmed all owned descendants stopped.', file=sys.stderr)");
        Assert.True(helper.Start());
        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "binary helper", 24, 80, helper);
        session.Start();
        var chunks = new List<string>();
        long offset = 0;
        while (true)
        {
            var result = await session.ReadAsync(offset, 1, timeout.Token);
            Assert.Equal(offset, result.StartOffset);
            Assert.True(TextBounds.IsPersistable(result.Output));
            Assert.True(Encoding.UTF8.GetByteCount(result.Output) <= ExecInteractiveTool.MaxResultOutputBytes);
            Assert.True(TextBounds.IsPersistable(RunWorker.InteractiveAuditResult(result).Stdout));
            chunks.Add(result.Output);
            offset = result.NextOffset;
            if (result.Status != "running" && !result.HasMore)
            {
                Assert.Equal("succeeded", result.Status);
                Assert.Equal(30001L, result.OutputBytes);
                break;
            }
        }
        Assert.Equal(30001L, offset);
        Assert.Equal(new string('\uFFFD', 30000) + "\n", string.Concat(chunks));
    }

    [Fact]
    public async Task RetiredSessionJoinsModelReadAndAllowsAlreadyResolvedReadersToFinish()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
        Assert.True(helper.Start());
        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        var pendingRead = session.ReadForModelAsync(30, TestContext.Current.CancellationToken);

        await session.DisposeAsync();
        var pendingResult = await pendingRead;
        var finalRead = await session.ReadAsync(0, 0, TestContext.Current.CancellationToken);
        var finalModelRead = await session.ReadForModelAsync(0, TestContext.Current.CancellationToken);
        var finalClose = await session.CloseAndReadForModelAsync(TestContext.Current.CancellationToken);

        Assert.Equal("terminated", pendingResult.Status);
        Assert.Equal("terminated", finalRead.Status);
        Assert.Equal("terminated", finalModelRead.Status);
        Assert.Equal("terminated", finalClose.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedRunRejectsDelayedInteractiveStartWithoutLaunchingAProcess(bool closeThroughForeground)
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var starts = 0;
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            starts++;
            throw new InvalidOperationException("Process factory must not be reached.");
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var fence = scopes.State().Fence;
        var preparations = 0;
        if (closeThroughForeground)
            Assert.Equal(0, await scopes.CloseForegroundScopeAsync(agent, run, default));
        else
            Assert.Equal(0, await manager.CloseRunAsync(agent, run));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ExecuteAsync(
            agent, run, Path.GetTempPath(),
            new ExecInteractiveTool.Arguments("start", "must not run", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, fence, () =>
            {
                preparations++;
                throw new Xunit.Sdk.XunitException("Rejected admission must not prepare a workspace.");
            }));
        Assert.Contains("scope is closed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, starts);
        Assert.Equal(0, preparations);
        Assert.Empty(manager.List(agent, run));
    }

    [Fact]
    public async Task CloseRunJoinsAdmittedWorkspacePreparationBeforeAnyProcessStarts()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var processStarts = 0;
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            Interlocked.Increment(ref processStarts);
            throw new Xunit.Sdk.XunitException("A closed preparation must not start a process.");
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var workspace = Path.Combine(Path.GetTempPath(), "harness-pty-preparation-" + Guid.NewGuid().ToString("N"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var starting = Task.Run(() => manager.ExecuteAsync(agent, run, workspace,
            new ExecInteractiveTool.Arguments("start", "must not run", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, scopes.State().Fence, () =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Preparation fixture was not released.");
                Directory.CreateDirectory(workspace);
                return new PreparedSandboxRoot(ExecRootDescriptor.Agent(TestWorkspaces.Owner, agent), workspace, null, null, null, null);
            }));
        Task<int>? closing = null;
        Exception? primary = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            closing = manager.CloseRunAsync(agent, run);
            Assert.False(closing.IsCompleted, "Scope closure returned while its admitted filesystem preparation was still active.");
            Assert.False(Directory.Exists(workspace));
            release.Set();
            var result = await starting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("execution_failed", result.Status);
            Assert.Contains("workspace was being prepared", result.Error, StringComparison.Ordinal);
            Assert.Equal(0, await closing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, processStarts);
            Assert.True(Directory.Exists(workspace));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            release.Set();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var failures = new List<Exception>();
            try { await starting.WaitAsync(cleanup.Token); }
            catch (Exception failure) { failures.Add(failure); }
            if (closing is not null)
            {
                try { await closing.WaitAsync(cleanup.Token); }
                catch (Exception failure) { failures.Add(failure); }
            }
            // Faulted/cancelled tasks have settled; a timeout has not. Retire
            // fixture paths only after both actual consumers are terminal.
            if (starting.IsCompleted && closing?.IsCompleted != false)
            {
                try { if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true); }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0)
            {
                if (primary is not null) failures.Insert(0, primary);
                throw new AggregateException("Workspace preparation fixture cleanup failed.", failures);
            }
        }
    }

    [Fact]
    public async Task RuntimeRecoveryRejectsDelayedInteractiveStartsFromThePreviousGeneration()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var starts = 0;
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            starts++;
            throw new InvalidOperationException("current-generation fixture admission");
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var oldFence = scopes.State().Fence;
        var recovered = await scopes.ResetAsync(oldFence, TestContext.Current.CancellationToken);
        Assert.True(recovered.SettlementConfirmed);
        var arguments = new ExecInteractiveTool.Arguments(
            "start", "fixture", null, null, null, false, 0, null, null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ExecuteAsync(
            agent, run, Path.GetTempPath(), arguments, 1,
            TestContext.Current.CancellationToken, oldFence));
        Assert.Contains("fence is stale", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, starts);
        var current = await manager.ExecuteAsync(agent, run, Path.GetTempPath(), arguments, 1,
            TestContext.Current.CancellationToken, recovered.Fence);
        Assert.Equal("execution_failed", current.Status);
        Assert.Equal("current-generation fixture admission", current.Error);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task InteractiveClosureUsesTheSharedBoundedScopeFenceAndRemainsIdempotent()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid(), capacity: 1, activeCapacity: 1);
        await using var manager = new InteractiveSessionManager(scopes);
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        Assert.Equal(0, await manager.CloseRunAsync(agent, run));
        Assert.Equal(0, await manager.CloseRunAsync(agent, run));
        Assert.Equal(0, await scopes.CloseForegroundScopeAsync(agent, run, default));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CloseRunAsync(agent, Guid.NewGuid()));
        Assert.Contains("replacement is required", failure.Message, StringComparison.Ordinal);
        Assert.Contains("fences are exhausted", failure.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExhaustedScopeFencingStillJoinsOwnedPtyAndPermanentlyClosesAdmission()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid(), capacity: 1, activeCapacity: 1);
        var starts = 0;
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            starts++;
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
            return info;
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var arguments = new ExecInteractiveTool.Arguments(
            "start", "helper", null, null, null, false, 0, null, null);
        Assert.Equal("running", (await manager.ExecuteAsync(agent, run, Path.GetTempPath(), arguments,
            1, TestContext.Current.CancellationToken, scopes.State().Fence)).Status);
        await scopes.CloseForegroundScopeAsync(agent, Guid.NewGuid(), TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CloseRunAsync(agent, run));
        Assert.Contains("replacement is required", failure.Message, StringComparison.Ordinal);
        Assert.Contains("fences are exhausted", failure.InnerException!.Message, StringComparison.Ordinal);
        Assert.Empty(manager.List(agent, run));
        var recovered = await scopes.ResetAsync(scopes.State().Fence, TestContext.Current.CancellationToken);
        Assert.True(recovered.SettlementConfirmed);
        var rejected = await manager.ExecuteAsync(agent, Guid.NewGuid(), Path.GetTempPath(), arguments,
            1, TestContext.Current.CancellationToken, recovered.Fence);
        Assert.Equal("execution_failed", rejected.Status);
        Assert.Contains("runtime is closing", rejected.Error, StringComparison.Ordinal);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task InteractiveClosurePreservesEveryCleanupFailureAndItsPrimaryFenceFailure()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid(), capacity: 1, activeCapacity: 1);
        var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            // This helper owns no descendants; omitting the trusted marker
            // deliberately leaves Harness cleanup unconfirmed, even after exit.
            info.ArgumentList.Add("import sys; sys.stdin.buffer.read(5)");
            return info;
        });
        var agent = Guid.NewGuid();
        var runs = new[] { Guid.NewGuid(), Guid.NewGuid() };
        Exception? primaryFailure = null;
        try
        {
            foreach (var run in runs)
            {
                var started = await manager.ExecuteAsync(agent, run, Path.GetTempPath(),
                    new ExecInteractiveTool.Arguments("start", "helper", null, null, null, false, 0, null, null),
                    1, TestContext.Current.CancellationToken, scopes.State().Fence);
                Assert.Equal("running", started.Status);
            }
            await scopes.CloseForegroundScopeAsync(agent, Guid.NewGuid(), TestContext.Current.CancellationToken);
            var failure = await Assert.ThrowsAsync<AggregateException>(() => manager.CloseAllAsync());
            Assert.Equal(3, failure.InnerExceptions.Count);
            Assert.Contains("replacement is required", failure.InnerExceptions[0].Message, StringComparison.Ordinal);
            Assert.All(failure.InnerExceptions.Skip(1), cleanup =>
                Assert.Contains("descendants stopped", cleanup.Message, StringComparison.Ordinal));
            foreach (var run in runs) Assert.Single(manager.List(agent, run));
            // A disposal retry retains both independently failed cleanup receipts.
            var retried = await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
            Assert.Equal(3, retried.InnerExceptions.Count);
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            // The public contract deliberately retains these failed wrappers
            // until runtime replacement. End only this fixture's exact owners
            // after their real processes and monitor/expiry tasks have settled;
            // do not weaken quarantine or add a shipping bypass for a test.
            const System.Reflection.BindingFlags fields =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var sessions = (Dictionary<Guid, InteractiveSession>)typeof(InteractiveSessionManager)
                .GetField("_sessions", fields)!.GetValue(manager)!;
            var cleanupFailures = new List<Exception>();
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach (var session in sessions.Values)
            {
                try
                {
                    var helper = (Process)typeof(InteractiveSession).GetField("_process", fields)!.GetValue(session)!;
                    if (!helper.HasExited) helper.Kill(entireProcessTree: true);
                    await helper.WaitForExitAsync(cleanupDeadline.Token);
                    await ((Task)typeof(InteractiveSession).GetField("_monitor", fields)!.GetValue(session)!)
                        .WaitAsync(cleanupDeadline.Token);
                    await ((Task)typeof(InteractiveSession).GetField("_expiry", fields)!.GetValue(session)!)
                        .WaitAsync(cleanupDeadline.Token);
                    if (typeof(InteractiveSession).GetField("_terminationFallback", fields)!.GetValue(session) is Task termination)
                        await termination.WaitAsync(cleanupDeadline.Token);
                    helper.Dispose();
                    ((CancellationTokenSource)typeof(InteractiveSession).GetField("_lifetimeCancellation", fields)!
                        .GetValue(session)!).Dispose();
                }
                catch (Exception cleanupFailure) { cleanupFailures.Add(cleanupFailure); }
            }
            if (cleanupFailures.Count > 0)
            {
                if (primaryFailure is not null) cleanupFailures.Insert(0, primaryFailure);
                throw new AggregateException("Quarantined interactive fixture retirement failed.", cleanupFailures);
            }
        }
    }

    [Fact]
    public async Task DisposedInteractiveManagerRejectsNewStartsWithoutLaunchingAProcess()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var starts = 0;
        var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            starts++;
            throw new InvalidOperationException("Process factory must not be reached.");
        });
        await manager.DisposeAsync();
        var result = await manager.ExecuteAsync(Guid.NewGuid(), Guid.NewGuid(), Path.GetTempPath(),
            new ExecInteractiveTool.Arguments("start", "must not run", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, scopes.State().Fence);
        Assert.Equal("execution_failed", result.Status);
        Assert.Contains("runtime is closing", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingManagerJoinsAndRetiresAnInFlightSessionStart(bool closeAll)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            entered.TrySetResult();
            release.Task.WaitAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
            return info;
        });
        var start = Task.Run(() => manager.ExecuteAsync(
            agentId, runId, Path.GetTempPath(),
            new ExecInteractiveTool.Arguments("start", "helper", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, scopes.State().Fence));
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var close = closeAll ? manager.CloseAllAsync() : manager.CloseRunAsync(agentId, runId);
        try
        {
            Assert.False(close.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        var result = await start.WaitAsync(TestContext.Current.CancellationToken);
        await close.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("execution_failed", result.Status);
        Assert.Contains("closed", result.Error, StringComparison.Ordinal);
        Assert.Empty(manager.List(agentId, runId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrustedCleanupConfirmationIsRequiredEvenForOrdinaryExit125(bool confirmed)
    {
        using var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import sys; sys.stderr.write('x' * 2000 + '\\n' + sys.argv[1] + '\\n'); sys.exit(125)");
        helper.StartInfo.ArgumentList.Add(confirmed ? InteractiveSession.CleanupConfirmedMarker : "prefix " + InteractiveSession.CleanupConfirmedMarker);
        Assert.True(helper.Start());
        var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        await helper.WaitForExitAsync(TestContext.Current.CancellationToken);
        if (!confirmed)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
            Assert.Contains("descendants", failure.Message, StringComparison.Ordinal);
        }
        else
        {
            await session.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelperExitWithoutCleanupAcknowledgmentRetainsFailure(bool killed)
    {
        using var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add(killed ? "import os,signal; os.kill(os.getpid(),signal.SIGKILL)" : "pass");
        Assert.True(helper.Start());
        var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        await helper.WaitForExitAsync(TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask()));
    }

    [Theory]
    [InlineData(0, "succeeded")]
    [InlineData(125, "failed")]
    public async Task CleanupAcknowledgmentDoesNotBecomeACommandDiagnostic(int exitCode, string expectedStatus)
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import sys; print(sys.argv[1], file=sys.stderr); sys.exit(int(sys.argv[2]))");
        helper.StartInfo.ArgumentList.Add(InteractiveSession.CleanupConfirmedMarker);
        helper.StartInfo.ArgumentList.Add(exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(helper.Start());
        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        var result = await session.ReadForModelAsync(5, TestContext.Current.CancellationToken);
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task MonitoringFailureRemainsARepeatedCleanupFailure()
    {
        using var helper = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                // Deliberately invalidate one required reader to fail monitoring.
                RedirectStandardOutput = false,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
        Assert.True(helper.Start());
        var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        try
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => session.DisposeAsync().AsTask());
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => session.DisposeAsync().AsTask()));
        }
        finally
        {
            if (!helper.HasExited) helper.Kill(entireProcessTree: true);
            await helper.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task RecoveryCloseJoinsCleanupAlreadyStartedByAnotherCaller()
    {
        var directory = Directory.CreateTempSubdirectory("harness-close-");
        var releasePath = Path.Combine(directory.FullName, "release");
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import os,sys,time; sys.stdin.buffer.read(5); " +
                "exec('while not os.path.exists(sys.argv[1]): time.sleep(0.01)'); " +
                "print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
            info.ArgumentList.Add(releasePath);
            return info;
        });
        try
        {
            var started = await manager.ExecuteAsync(agent, run, directory.FullName,
                new ExecInteractiveTool.Arguments("start", "helper", null, null, null, false, 0, null, null),
                1, TestContext.Current.CancellationToken, scopes.State().Fence);
            Assert.Equal("running", started.Status);
            var originalClose = manager.CloseRunAsync(agent, run);
            var recoveryClose = manager.CloseAllAsync();
            try
            {
                Assert.False(originalClose.IsCompleted);
                Assert.False(recoveryClose.IsCompleted);
                Assert.Single(manager.List(agent, run));
            }
            finally
            {
                await File.WriteAllTextAsync(releasePath, "release", TestContext.Current.CancellationToken);
            }
            var closedCounts = await Task.WhenAll(originalClose, recoveryClose)
                .WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal([1, 1], closedCounts);
            Assert.Empty(manager.List(agent, run));
        }
        finally
        {
            // Release the helper even if an assertion before close failed.
            await File.WriteAllTextAsync(releasePath, "release");
            await manager.CloseAllAsync();
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RepeatedCallsKeepSessionAliveButAnotherRunCannotAdoptIt()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) =>
        {
            var info = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("-u");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import sys; sys.stdin.buffer.read(5); print(\"Harness interactive cleanup confirmed all owned descendants stopped.\", file=sys.stderr)");
            return info;
        });
        var agent = Guid.NewGuid();
        var run = Guid.NewGuid();
        var started = await manager.ExecuteAsync(agent, run, Path.GetTempPath(),
            new ExecInteractiveTool.Arguments("start", "helper", null, null, null, false, 0, null, null),
            1, TestContext.Current.CancellationToken, scopes.State().Fence);
        Assert.Equal("running", started.Status);
        Assert.NotNull(started.SessionId);
        var poll = new ExecInteractiveTool.Arguments("interact", null, started.SessionId,
            null, null, false, 0, null, null);
        Assert.Equal("running", (await manager.ExecuteAsync(agent, run, Path.GetTempPath(),
            poll, null, TestContext.Current.CancellationToken)).Status);
        Assert.Equal("execution_failed", (await manager.ExecuteAsync(agent, Guid.NewGuid(),
            Path.GetTempPath(), poll, null, TestContext.Current.CancellationToken)).Status);
        Assert.Equal("running", (await manager.ExecuteAsync(agent, run, Path.GetTempPath(),
            poll, null, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(1, await manager.CloseRunAsync(agent, run));
        Assert.Empty(manager.List(agent, run));
    }

    [Fact]
    public void DefinitionAdvertisesOneStrictActionBasedToolWithBoundedResources()
    {
        var schema = ExecInteractiveTool.ToolDefinition.InputSchema;
        Assert.Contains("start: command, no session_id", ExecInteractiveTool.ToolDefinition.Description,
            StringComparison.Ordinal);
        Assert.Contains("interact/close: ID returned by start", schema.GetProperty("properties")
            .GetProperty("session_id").GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["action"], schema.GetProperty("required")
            .EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(
            ["start", "interact", "close"],
            schema.GetProperty("properties").GetProperty("action").GetProperty("enum")
                .EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(ExecInteractiveTool.MaximumWaitSeconds,
            schema.GetProperty("properties").GetProperty("wait_seconds")
                .GetProperty("maximum").GetInt32());
        Assert.Equal(ExecInteractiveTool.DefaultWaitSeconds,
            schema.GetProperty("properties").GetProperty("wait_seconds")
                .GetProperty("default").GetInt32());
        Assert.False(schema.GetProperty("properties").TryGetProperty("offset", out _));
        Assert.Equal(ExecInteractiveTool.MaxInputBytes,
            schema.GetProperty("properties").GetProperty("input")
                .GetProperty("maxLength").GetInt32());
        Assert.Equal(0, schema.GetProperty("properties").GetProperty("input")
            .GetProperty("minLength").GetInt32());
        Assert.Equal(ExecInteractiveTool.MaxInputHexCharacters,
            schema.GetProperty("properties").GetProperty("input_hex")
                .GetProperty("maxLength").GetInt32());
        Assert.Equal(ExecInteractiveTool.KeyNames, schema.GetProperty("properties").GetProperty("keys")
            .GetProperty("items").GetProperty("enum").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Contains("no added LF", schema.GetProperty("properties")
            .GetProperty("keys").GetProperty("description").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("Adds LF", schema.GetProperty("properties")
            .GetProperty("input").GetProperty("description").GetString(),
            StringComparison.Ordinal);
        Assert.False(schema.GetProperty("properties").GetProperty("raw")
            .GetProperty("default").GetBoolean());
        Assert.Contains("TERM=xterm-256color", schema.GetProperty("properties")
            .GetProperty("command").GetProperty("description").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("exec is for one-shot commands", ExecInteractiveTool.ToolDefinition.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StartRequiresOnlyCommandAndAppliesSmallDefaults()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"start","command":"python3"}""",
            out var arguments,
            out var error));

        Assert.Null(error);
        Assert.Equal("start", arguments!.Action);
        Assert.Equal("python3", arguments.Command);
        Assert.Null(arguments.InputHex);
        Assert.False(arguments.Raw);
        Assert.Equal(ExecInteractiveTool.DefaultWaitSeconds, arguments.WaitSeconds);
        Assert.Equal(40, ExecInteractiveTool.DefaultRows);
        Assert.Equal(120, ExecInteractiveTool.DefaultColumns);
        Assert.Null(arguments.SessionId);
        Assert.Null(arguments.Rows);
        Assert.Null(arguments.Columns);
    }

    [Fact]
    public void InteractSupportsSessionInputWaitAndIndependentResizeDimensions()
    {
        var sessionId = Guid.NewGuid();
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = "next\n",
            wait_seconds = 30,
            rows = 40
        }), out var arguments, out var error));

        Assert.Null(error);
        Assert.Equal(sessionId, arguments!.SessionId);
        Assert.Equal("next\n", arguments.Input);
        Assert.Null(arguments.InputHex);
        Assert.False(arguments.Raw);
        Assert.Equal(30, arguments.WaitSeconds);
        Assert.Equal(40, arguments.Rows);
        Assert.Null(arguments.Columns);
    }

    [Fact]
    public void InteractDefaultsToLineInputAndAcceptsExplicitRawInput()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"pwd"}""",
            out var line, out var error), error);
        Assert.False(line!.Raw);
        Assert.Equal("pwd", line.Input);

        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"pwd","raw":true}""",
            out var raw, out error), error);
        Assert.True(raw!.Raw);
        Assert.Equal("pwd", raw.Input);

        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"\u0003","raw":true}""",
            out var control, out error), error);
        Assert.Equal("\u0003", control!.Input);

        Assert.False(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","raw":true}""", out _, out error));
        Assert.Contains("requires nonempty 'input'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractAcceptsExactHexBytesWithoutAmbiguousStringEscaping()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input_hex":"00030Dff"}""",
            out var bytes, out var error), error);
        Assert.Equal("00030Dff", bytes!.InputHex);
        Assert.Null(bytes.Input);
        Assert.False(bytes.Raw);

        foreach (var json in new[]
                 {
                     """{"action":"interact","input_hex":""}""",
                     """{"action":"interact","input_hex":"0"}""",
                     """{"action":"interact","input_hex":"0g"}""",
                     """{"action":"interact","input":"x","input_hex":"78"}""",
                     """{"action":"interact","input_hex":"78","raw":false}"""
                 })
        {
            Assert.False(ExecInteractiveTool.TryParseArguments(json, out _, out error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void KeysFollowInputAsExactBytesWithoutAnAddedLineFeed()
    {
        Assert.Equal(ExecInteractiveTool.KeyNames.Order(), ExecInteractiveTool.KeyBytes.Keys.Order());
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","keys":["ctrl-c"]}""", out var interrupt, out var error), error);
        Assert.Equal("03", interrupt!.InputHex);
        Assert.Null(interrupt.Input);

        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"git chec","keys":["tab"]}""", out var completion, out error), error);
        Assert.Equal(Convert.ToHexString("git chec"u8.ToArray()) + "09", completion!.InputHex);
        Assert.Null(completion.Input);
        Assert.False(completion.Raw);

        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"","keys":["up","enter","escape","down","left","right","ctrl-d"]}""",
            out var sequence, out error), error);
        Assert.Equal("1B5B410D1B1B5B421B5B441B5B4304", sequence!.InputHex);

        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"pwd","keys":[]}""", out var none, out error), error);
        Assert.Equal("pwd", none!.Input);
        Assert.Null(none.InputHex);

        foreach (var json in new[]
                 {
                     """{"action":"interact","keys":["Ctrl-C"]}""",
                     """{"action":"interact","keys":"ctrl-c"}""",
                     """{"action":"interact","keys":[3]}""",
                     """{"action":"interact","keys":["tab"],"input_hex":"09"}""",
                     """{"action":"start","command":"bash","keys":["enter"]}""",
                     """{"action":"close","keys":["ctrl-c"]}"""
                 })
        {
            Assert.False(ExecInteractiveTool.TryParseArguments(json, out _, out error), json);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        // The bound covers the text and the key bytes together: text that fits with its line feed overflows with a
        // three-byte key, and fits with a one-byte key.
        string WithKey(string key) => JsonSerializer.Serialize(new
        {
            action = "interact",
            input = new string('x', ExecInteractiveTool.MaxInputBytes - 1),
            keys = new[] { key }
        });
        Assert.False(ExecInteractiveTool.TryParseArguments(WithKey("up"), out _, out error));
        Assert.Contains("'input' and 'keys' must contain at most", error, StringComparison.Ordinal);
        Assert.True(ExecInteractiveTool.TryParseArguments(WithKey("enter"), out var full, out error), error);
        Assert.Equal(ExecInteractiveTool.MaxInputHexCharacters, full!.InputHex!.Length);
    }

    [Fact]
    public void CloseHasOneUnambiguousMinimalShape()
    {
        var sessionId = Guid.NewGuid();
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "close",
            session_id = sessionId
        }), out var arguments, out var error));
        Assert.Null(error);
        Assert.Equal("close", arguments!.Action);

        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "close",
            session_id = sessionId,
            wait_seconds = 1
        }), out _, out error));
        Assert.Contains("does not accept", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("interact")]
    [InlineData("close")]
    public void FollowupActionsMayOmitSessionForUnambiguousRuntimeResolution(string action)
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            JsonSerializer.Serialize(new { action }), out var arguments, out var error));

        Assert.Null(error);
        Assert.Equal(action, arguments!.Action);
        Assert.Null(arguments.SessionId);
    }

    [Fact]
    public void EmptyInteractInputIsPassivePollingWhileOtherActionsStillRejectIt()
    {
        Assert.True(ExecInteractiveTool.TryParseArguments(
            """{"action":"interact","input":"","wait_seconds":0}""",
            out var arguments,
            out var error));
        Assert.Null(error);
        Assert.Null(arguments!.Input);

        Assert.False(ExecInteractiveTool.TryParseArguments(
            """{"action":"start","command":"bash","input":""}""",
            out _, out _));
        Assert.False(ExecInteractiveTool.TryParseArguments(
            """{"action":"close","input":""}""",
            out _, out _));
    }

    [Fact]
    public async Task InputInteractionSubmitsLineAndCoalescesEchoAndImmediateResponse()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("""
            import sys, time
            while True:
                header = sys.stdin.buffer.read(5)
                if not header:
                    break
                size = int.from_bytes(header[1:5], "big")
                payload = sys.stdin.buffer.read(size)
                if header[0] == 1:
                    sys.stdout.buffer.write(payload)
                    sys.stdout.buffer.flush()
                    time.sleep(0.1)
                    sys.stdout.buffer.write(b"command-output\nprompt$ ")
                    sys.stdout.buffer.flush()
                elif header[0] == 3:
                    break
            print("Harness interactive cleanup confirmed all owned descendants stopped.", file=sys.stderr)
            """);
        Assert.True(helper.Start());

        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        var result = await session.InteractAsync(new ExecInteractiveTool.Arguments(
            "interact", null, session.SessionId, "echo ping", null, false, 2, null, null),
            TestContext.Current.CancellationToken);

        Assert.Contains("echo ping", result.Output, StringComparison.Ordinal);
        Assert.Contains("command-output\nprompt$ ", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RawInputIsForwardedWithoutInventingALineEnding()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("""
            import sys
            header = sys.stdin.buffer.read(5)
            size = int.from_bytes(header[1:5], "big")
            payload = sys.stdin.buffer.read(size)
            sys.stdout.buffer.write(payload.hex().encode())
            sys.stdout.buffer.flush()
            print("Harness interactive cleanup confirmed all owned descendants stopped.", file=sys.stderr)
            """);
        Assert.True(helper.Start());

        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        var result = await session.InteractAsync(new ExecInteractiveTool.Arguments(
            "interact", null, session.SessionId, "pwd", null, true, 2, null, null),
            TestContext.Current.CancellationToken);

        Assert.Equal("707764", result.Output);
        Assert.Equal("succeeded", result.Status);
    }

    [Fact]
    public async Task HexInputIsForwardedAsExactBytes()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("""
            import sys
            header = sys.stdin.buffer.read(5)
            size = int.from_bytes(header[1:5], "big")
            payload = sys.stdin.buffer.read(size)
            sys.stdout.buffer.write(payload.hex().encode())
            sys.stdout.buffer.flush()
            print("Harness interactive cleanup confirmed all owned descendants stopped.", file=sys.stderr)
            """);
        Assert.True(helper.Start());

        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = session.SessionId,
            input_hex = "00030Dff",
            wait_seconds = 2
        }), out var arguments, out var error), error);
        var result = await session.InteractAsync(arguments!,
            TestContext.Current.CancellationToken);

        Assert.Equal("00030dff", result.Output);
        Assert.Equal("succeeded", result.Status);
    }

    [Fact]
    public async Task AdmittedFrameWriteCannotBeTruncatedByCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await using var destination = new CancelDuringWriteStream(cancellation);
        var payload = Encoding.UTF8.GetBytes("second-frame-must-stay-aligned");

        await InteractiveSession.WriteFrameAsync(destination, 1, payload);

        Assert.True(cancellation.IsCancellationRequested);
        var frame = destination.ToArray();
        Assert.Equal(5 + payload.Length, frame.Length);
        Assert.Equal(1, frame[0]);
        Assert.Equal(payload.Length,
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
        Assert.Equal(payload, frame[5..]);
        Assert.True(destination.Flushed);
        Assert.All(destination.ObservedTokens, token => Assert.False(token.CanBeCanceled));
    }

    [Fact]
    public async Task FailedAdmittedFrameWriteRetiresTheProtocolHelper()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import time; time.sleep(30)");
        Assert.True(helper.Start());

        var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        helper.StandardInput.Close();

        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => session.InteractAsync(
            new ExecInteractiveTool.Arguments(
                "interact", null, session.SessionId, "input", null, true,
                0, null, null),
            TestContext.Current.CancellationToken));
        await helper.WaitForExitAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(helper.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        helper.Dispose();
    }

    [Fact]
    public async Task AdmittedFrameCancellationRetiresStreamAndObservesPendingWrite()
    {
        await using var destination = new BlockingWriteStream();
        using var cancellation = new CancellationTokenSource();
        var write = InteractiveSession.WriteFrameAsync(
            destination,
            1,
            Encoding.UTF8.GetBytes("blocked"),
            cancellation.Token,
            TimeSpan.FromSeconds(30),
            destination.Abort);

        await destination.WriteStarted.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => write);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.True(destination.Aborted);
        Assert.True(destination.PendingWriteObservedAbort);
        Assert.All(destination.ObservedTokens, token => Assert.False(token.CanBeCanceled));
    }

    [Fact]
    public async Task AdmittedFrameTimeoutIsDistinctAndRetiresStream()
    {
        await using var destination = new BlockingWriteStream();
        using var laterCancellation = new CancellationTokenSource();

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            InteractiveSession.WriteFrameAsync(
                destination,
                1,
                Encoding.UTF8.GetBytes("blocked"),
                laterCancellation.Token,
                TimeSpan.FromMilliseconds(50),
                () =>
                {
                    destination.Abort();
                    laterCancellation.Cancel();
                }));

        Assert.Equal("Interactive control-frame write timed out.", exception.Message);
        Assert.True(laterCancellation.IsCancellationRequested);
        Assert.True(destination.Aborted);
        Assert.True(destination.PendingWriteObservedAbort);
    }

    [Fact]
    public async Task TerminationFallbackRunsWhileGracefulFrameIsBlocked()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("import time; time.sleep(30)");
        Assert.True(helper.Start());

        await using var destination = new BlockingWriteStream();
        var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper,
            destination,
            frameWriteTimeout: TimeSpan.FromSeconds(30),
            terminationGracePeriod: TimeSpan.FromMilliseconds(50));
        session.Start();

        var close = session.CloseAndReadForModelAsync(TestContext.Current.CancellationToken);
        await destination.WriteStarted.WaitAsync(TestContext.Current.CancellationToken);
        var result = await close.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("terminated", result.Status);
        Assert.True(destination.Aborted);
        Assert.True(destination.PendingWriteObservedAbort);
        Assert.True(helper.HasExited);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        Assert.Contains("descendants", failure.Message, StringComparison.Ordinal);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask()));
        helper.Dispose();
    }

    [Fact]
    public async Task ConcurrentTerminalReaderReceivesOutputDrainedAfterTerminationRequest()
    {
        var helper = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python3",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            },
            EnableRaisingEvents = true
        };
        helper.StartInfo.ArgumentList.Add("-u");
        helper.StartInfo.ArgumentList.Add("-c");
        helper.StartInfo.ArgumentList.Add("""
            import sys, time
            while True:
                header = sys.stdin.buffer.read(5)
                if not header:
                    break
                size = int.from_bytes(header[1:5], "big")
                sys.stdin.buffer.read(size)
                if header[0] == 3:
                    time.sleep(0.2)
                    sys.stdout.buffer.write(b"late-")
                    sys.stdout.buffer.flush()
                    time.sleep(0.1)
                    sys.stdout.buffer.write(b"tail")
                    sys.stdout.buffer.flush()
                    break
            print("Harness interactive cleanup confirmed all owned descendants stopped.", file=sys.stderr)
            """);
        Assert.True(helper.Start());

        await using var session = new InteractiveSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "helper", 24, 80, helper);
        session.Start();
        var read = session.ReadAsync(0, 30, TestContext.Current.CancellationToken);
        Assert.False(read.IsCompleted);

        var close = session.CloseAndReadForModelAsync(TestContext.Current.CancellationToken);
        var chunks = new List<InteractiveResult>
        {
            await read.WaitAsync(TimeSpan.FromSeconds(5))
        };
        var offset = chunks[0].NextOffset;
        while (chunks[^1].Status == "running" || chunks[^1].HasMore)
        {
            var next = await session.ReadAsync(
                offset, 30, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(offset, next.StartOffset);
            Assert.True(next.NextOffset >= offset);
            chunks.Add(next);
            offset = next.NextOffset;
        }
        var closed = await close.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("late-tail", string.Concat(chunks.Select(chunk => chunk.Output)));
        Assert.Equal("terminated", chunks[^1].Status);
        Assert.Equal("terminated", closed.Status);
        Assert.Equal(9, offset);
    }

    [Fact]
    public void RuntimeValidationRequiresAnInteractiveStartFence()
    {
        var agent = Guid.NewGuid();
        var request = new InteractiveRuntimeRequest(
            "start", agent, Guid.NewGuid(), "fixture", null, null, null, null,
            null, 0, null, null, 1, Root: ExecRootDescriptor.Agent(TestWorkspaces.Owner, agent));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(request));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(
            request with { FileFence = new(Guid.Empty, 0) }));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(
            request with { FileFence = new(Guid.NewGuid(), -1) }));
        Assert.Equal("start", ExecRuntimeHost.ValidateInteractive(
            request with { FileFence = new(Guid.NewGuid(), 1) })!.Action);
    }

    [Fact]
    public void RuntimeValidationReturnsNormalizedArgumentsInsteadOfRawInput()
    {
        var arguments = ExecRuntimeHost.ValidateInteractive(new InteractiveRuntimeRequest(
            "interact",
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            Guid.NewGuid(),
            "",
            null,
            null,
            null,
            0,
            null,
            null,
            null));

        Assert.NotNull(arguments);
        Assert.Null(arguments.Input);
        Assert.Null(arguments.InputHex);
        Assert.False(arguments.Raw);
        Assert.Equal(0, arguments.WaitSeconds);
    }

    [Fact]
    public void RuntimeValidationPreservesExactHexInput()
    {
        var arguments = ExecRuntimeHost.ValidateInteractive(new InteractiveRuntimeRequest(
            "interact",
            Guid.NewGuid(),
            Guid.NewGuid(),
            null,
            Guid.NewGuid(),
            null,
            "1b5B41",
            null,
            null,
            1,
            null,
            null,
            null));

        Assert.NotNull(arguments);
        Assert.Equal("1b5B41", arguments.InputHex);
        Assert.Null(arguments.Input);
        Assert.False(arguments.Raw);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not-json")]
    [InlineData("{\"action\":\"unknown\"}")]
    [InlineData("{\"action\":\"start\"}")]
    [InlineData("{\"action\":\"start\",\"command\":\"  \"}")]
    [InlineData("{\"action\":\"start\",\"command\":\"python3\",\"offset\":0}")]
    [InlineData("{\"action\":\"start\",\"command\":\"python3\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\"}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"offset\":0}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"wait_seconds\":31}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"rows\":0}")]
    [InlineData("{\"action\":\"interact\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\",\"extra\":true}")]
    [InlineData("{\"action\":\"interact\",\"action\":\"close\",\"session_id\":\"90de9d46-3dc5-4505-a941-8be970152b27\"}")]
    public void MalformedAndContradictoryArgumentsFailClosed(string json)
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void InputAndCommandEnforceActualTransportBounds()
    {
        var sessionId = Guid.NewGuid();
        var boundaryInput = new string('x', ExecInteractiveTool.MaxInputBytes);
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = boundaryInput
        }), out _, out _));
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = boundaryInput,
            raw = true
        }), out _, out _));
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = boundaryInput + "x"
        }), out _, out _));
        var boundaryHex = new string('a', ExecInteractiveTool.MaxInputHexCharacters);
        Assert.True(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input_hex = boundaryHex
        }), out _, out _));
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input_hex = boundaryHex + "00"
        }), out _, out _));

        var multibyte = new string('€', ExecInteractiveTool.MaxInputBytes / 3 + 1);
        Assert.True(Encoding.UTF8.GetByteCount(multibyte) > ExecInteractiveTool.MaxInputBytes);
        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "interact",
            session_id = sessionId,
            input = multibyte
        }), out _, out _));

        Assert.False(ExecInteractiveTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            action = "start",
            command = new string('x', ExecTool.MaxCommandLength + 1)
        }), out _, out _));
    }

    [Fact]
    public void ProviderPayloadKeepsSessionIdentityButHidesTransportCursors()
    {
        var sessionId = Guid.NewGuid();
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(
            ExecInteractiveTool.ToProviderPayload(new InteractiveResult(
                sessionId, "running", null, "next", 4, 8, 12, true,
                24, 80, DateTime.UtcNow, null, null))));

        Assert.Equal(sessionId, payload.RootElement.GetProperty("session_id").GetGuid());
        Assert.True(payload.RootElement.GetProperty("has_more").GetBoolean());
        Assert.False(payload.RootElement.TryGetProperty("start_offset", out _));
        Assert.False(payload.RootElement.TryGetProperty("next_offset", out _));
    }

    [Theory]
    [InlineData("running", null, null, "succeeded", null, null)]
    [InlineData("succeeded", 0, null, "succeeded", 0, null)]
    [InlineData("terminated", null, null, "succeeded", null, null)]
    [InlineData("terminated", 143, null, "succeeded", 143, null)]
    [InlineData("failed", 7, null, "failed", 7, null)]
    [InlineData("timed_out", null, "expired", "timed_out", null, "expired")]
    [InlineData("output_limit_exceeded", null, "too much", "execution_failed", null, "too much")]
    [InlineData("execution_failed", null, null, "execution_failed", null, "Interactive execution failed.")]
    [InlineData("invalid", null, null, "execution_failed", null, "Interactive execution returned an invalid terminal state.")]
    public void InteractiveLifecycleMapsTruthfullyToDurableToolAudit(
        string sessionStatus,
        int? sessionExitCode,
        string? sessionError,
        string expectedStatus,
        int? expectedExitCode,
        string? expectedError)
    {
        var result = RunWorker.InteractiveAuditResult(new InteractiveResult(
            Guid.NewGuid(), sessionStatus, sessionExitCode, "output", 0, 6, 6, false,
            24, 80, DateTime.UtcNow, null, sessionError));

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(expectedError, result.Error);
        Assert.Equal("output", result.Stdout);
        Assert.Empty(result.Stderr);
    }

    private sealed class CancelDuringWriteStream(CancellationTokenSource cancellation)
        : MemoryStream
    {
        internal List<CancellationToken> ObservedTokens { get; } = [];
        internal bool Flushed { get; private set; }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObservedTokens.Add(cancellationToken);
            var firstLength = buffer.Length / 2;
            await base.WriteAsync(buffer[..firstLength], cancellationToken);
            cancellation.Cancel();
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            await base.WriteAsync(buffer[firstLength..], cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ObservedTokens.Add(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Flushed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingWriteStream : Stream
    {
        private readonly TaskCompletionSource _writeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aborted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task WriteStarted => _writeStarted.Task;
        internal bool Aborted { get; private set; }
        internal bool PendingWriteObservedAbort { get; private set; }
        internal List<CancellationToken> ObservedTokens { get; } = [];

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal void Abort() => Dispose();

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObservedTokens.Add(cancellationToken);
            _writeStarted.TrySetResult();
            return new ValueTask(WaitForAbortAsync());
        }

        private async Task WaitForAbortAsync()
        {
            await _aborted.Task;
            PendingWriteObservedAbort = true;
            throw new IOException("The test stream was aborted.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Aborted = true;
                _aborted.TrySetResult();
            }
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
