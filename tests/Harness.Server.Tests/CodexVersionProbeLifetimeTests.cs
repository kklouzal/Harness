using System.Diagnostics;
using System.Reflection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexVersionProbeLifetimeTests
{
    [Fact]
    public async Task TimerAndCallerCancellationCoalesceOutsideGateAndConcurrentDisposeJoinsThem()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var probe = new CodexVersionProbe();
        using var caller = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = probe.ProbeAsync(fixture.Executable, caller.Token);
        Task? disposal = null;
        try
        {
            await fixture.WaitStartedAsync(deadline.Token);
            var operation = OwnedOperation(probe)!;
            var gate = operation.GetType().GetField("_cancellationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation)!;
            var callbackFailure = new IOException("owned coalesced callback failure");
            using var callback = OwnedLifetime(probe).Token.Register(() =>
            {
                // A second thread can take the actual owner membership gate
                // while this callback is running: it is not invoked under it.
                if (!Task.Run(() => { lock (gate) entered.TrySetResult(); })
                    .Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Cancellation callback ran under the ownership gate.");
                if (!release.Task.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Owned callback release was not signalled.");
                throw callbackFailure;
            });
            var timer = (ITimer)operation.GetType().GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation)!;
            Assert.True(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
            await entered.Task.WaitAsync(deadline.Token);
            await caller.CancelAsync(); // Parent callback only journals owned async cancellation.
            disposal = probe.DisposeAsync().AsTask();
            await fixture.ReleaseAsync();
            Assert.False(disposal.IsCompleted);
            release.TrySetResult();
            var failure = await Assert.ThrowsAsync<AggregateException>(() => running);
            Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerExceptions[0]);
            Assert.Contains(failure.Flatten().InnerExceptions, item => ReferenceEquals(item, callbackFailure));
            await disposal.WaitAsync(deadline.Token);
            Assert.Null(OwnedOperation(probe));
            fixture.AssertExited();
            await probe.DisposeAsync();
        }
        finally
        {
            release.TrySetResult();
            await fixture.ReleaseAsync();
            try { await running; }
            catch (Exception failure) when (failure is AggregateException or OperationCanceledException or CodexStartupAdmissionException) { }
            if (disposal is not null) await disposal;
            await probe.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancellationCallbackFailureCannotSkipKillAndPreservesPrimaryReaderFailure()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await using var probe = new CodexVersionProbe();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = probe.ProbeAsync(fixture.Executable, deadline.Token);
        await fixture.WaitStartedAsync(deadline.Token);
        var lifetime = OwnedLifetime(probe);
        var callbackFailure = new IOException("owned version-probe callback failed");
        using var callback = lifetime.Token.Register(() => throw callbackFailure);
        await fixture.ReleaseAsync();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => running);
        Assert.IsType<CodexStartupAdmissionException>(failure.InnerExceptions[0]);
        Assert.Contains("exceeded", failure.InnerExceptions[0].Message, StringComparison.Ordinal);
        Assert.Contains(failure.Flatten().InnerExceptions, item => ReferenceEquals(item, callbackFailure));
        fixture.AssertExited();
        Assert.Null(OwnedOperation(probe));
    }

    [Fact]
    public async Task BoundedCleanupRetainsEveryOwnerUntilHeldCallbackActuallySettles()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var probe = new CodexVersionProbe();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = probe.ProbeAsync(fixture.Executable, deadline.Token);
        try
        {
            await fixture.WaitStartedAsync(deadline.Token);
            var operation = OwnedOperation(probe);
            Assert.NotNull(operation);
            var lifetime = OwnedLifetime(probe);
            using var callback = lifetime.Token.Register(() =>
            {
                entered.SetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Owned test callback was not released.");
            });
            await fixture.ReleaseAsync();
            await entered.Task.WaitAsync(deadline.Token);
            var failure = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => running);
            Assert.Contains("remains unconfirmed", failure.Message, StringComparison.Ordinal);
            Assert.Same(operation, OwnedOperation(probe));
            Assert.True(lifetime.Token.IsCancellationRequested);
            fixture.AssertExited(); // Parent exit alone did NOT release the callback/read owner.
            release.SetResult();
        }
        finally
        {
            release.TrySetResult();
            try { await running; }
            catch (CodexStartupAdmissionException) { /* Asserted primary; observe it before fixture cleanup. */ }
            // The known oversized reader failure is observed again as cleanup
            // joins the held owner. No new native launch or mutation is replayed.
            var cleanup = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => probe.DisposeAsync().AsTask());
            Assert.Contains("exceeded", cleanup.Message, StringComparison.Ordinal);
            Assert.Null(OwnedOperation(probe));
            await probe.DisposeAsync();
        }
    }

    private static object? OwnedOperation(CodexVersionProbe probe) =>
        typeof(CodexVersionProbe).GetField("_owned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe);

    private static CancellationTokenSource OwnedLifetime(CodexVersionProbe probe)
    {
        var operation = OwnedOperation(probe) ?? throw new InvalidOperationException("The owned probe must be active.");
        return (CancellationTokenSource)(operation.GetType().GetField("_lifetime",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(operation)
            ?? throw new InvalidOperationException("The owned lifetime must be retained."));
    }

    private sealed class ProbeFixture(string directory, string executable) : IAsyncDisposable
    {
        internal string Executable { get; } = executable;
        internal static async Task<ProbeFixture> CreateAsync()
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("The owned native probe fixture requires the declared Linux target.");
            var directory = Path.Combine(Path.GetTempPath(), "harness-probe-lifetime-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var executable = Path.Combine(directory, "probe");
            await File.WriteAllTextAsync(executable, """
                #!/bin/sh
                printf '%s' "$$" > "$0.pid"
                while [ ! -f "$0.release" ]; do /bin/sleep 0.01; done
                while :; do printf '012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789'; done
                """ + "\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return new(directory, executable);
        }
        internal async Task WaitStartedAsync(CancellationToken token)
        {
            while (!File.Exists(Executable + ".pid")) await Task.Delay(10, token);
        }
        internal Task ReleaseAsync() => File.WriteAllTextAsync(Executable + ".release", "release");
        internal void AssertExited()
        {
            var pid = int.Parse(File.ReadAllText(Executable + ".pid"), System.Globalization.CultureInfo.InvariantCulture);
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return; }
            using (process) Assert.True(process.HasExited);
        }
        public async ValueTask DisposeAsync()
        {
            if (File.Exists(Executable + ".pid"))
            {
                var pid = int.Parse(await File.ReadAllTextAsync(Executable + ".pid"), System.Globalization.CultureInfo.InvariantCulture);
                Process? process = null;
                try { process = Process.GetProcessById(pid); }
                catch (ArgumentException) { }
                if (process is not null)
                    using (process)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(deadline.Token);
                    }
            }
            Directory.Delete(directory, recursive: true);
        }
    }
}
